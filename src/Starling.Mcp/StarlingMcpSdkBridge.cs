using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Starling.Mcp;

public static class StarlingMcpSdkBridge
{
    private const string BrowserResultSchemaJson = """
        {
          "type": "object",
          "properties": {
            "ok": { "type": "boolean" },
            "url": { "type": ["string", "null"] },
            "title": { "type": ["string", "null"] },
            "canGoBack": { "type": "boolean" },
            "canGoForward": { "type": "boolean" },
            "isBusy": { "type": "boolean" },
            "error": { "type": ["string", "null"] },
            "detail": true
          },
          "required": ["ok", "canGoBack", "canGoForward", "isBusy"]
        }
        """;

    private const string ObjectSchemaJson = """
        {
          "type": "object",
          "additionalProperties": true
        }
        """;

    private static readonly JsonElement EmptyObjectInputSchema = ParseSchema(
        """{"type":"object","additionalProperties":false}""");

    /// <summary>Sets the tool, resource and prompt handlers of <paramref name="options"/> from the groups.
    /// A capability with no group stays off. <paramref name="toolCalled"/> runs after each tool call.</summary>
    public static void AddStarlingHandlers(
        this McpServerOptions options,
        IReadOnlyList<IMcpToolGroup> toolGroups,
        IReadOnlyList<IMcpResourceProvider> resourceProviders,
        IReadOnlyList<IMcpPromptProvider> promptProviders,
        McpToolCalled toolCalled)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(toolGroups);
        ArgumentNullException.ThrowIfNull(resourceProviders);
        ArgumentNullException.ThrowIfNull(promptProviders);
        ArgumentNullException.ThrowIfNull(toolCalled);

        var handlers = options.Handlers;
        handlers.ListToolsHandler = (_, _) =>
            new ValueTask<ListToolsResult>(new ListToolsResult
            {
                Tools = BuildTools(toolGroups),
            });
        handlers.CallToolHandler = async (context, ct) =>
            await CallToolAsync(toolGroups, RequireParams(context.Params), toolCalled, ct).ConfigureAwait(false);

        if (resourceProviders.Count > 0)
        {
            handlers.ListResourcesHandler = (_, _) =>
                new ValueTask<ListResourcesResult>(new ListResourcesResult
                {
                    Resources = BuildResources(resourceProviders),
                });
            handlers.ReadResourceHandler = async (context, ct) =>
                await ReadResourceAsync(resourceProviders, RequireParams(context.Params), ct).ConfigureAwait(false);
        }

        if (promptProviders.Count > 0)
        {
            handlers.ListPromptsHandler = (_, _) =>
                new ValueTask<ListPromptsResult>(new ListPromptsResult
                {
                    Prompts = BuildPrompts(promptProviders),
                });
            handlers.GetPromptHandler = async (context, ct) =>
                await GetPromptAsync(promptProviders, RequireParams(context.Params), ct).ConfigureAwait(false);
        }
    }

    private static T RequireParams<T>(T? value)
        where T : class
        => value ?? throw new McpProtocolException("The request has no params.", McpErrorCode.InvalidParams);

    private static IList<Tool> BuildTools(IEnumerable<IMcpToolGroup> groups)
    {
        var tools = new List<Tool>();
        foreach (var group in groups)
        {
            using var doc = JsonDocument.Parse(group.GetToolDescriptorsJson());
            foreach (var descriptor in doc.RootElement.EnumerateArray())
            {
                tools.Add(ToTool(descriptor));
            }
        }

        return tools;
    }

    private static Tool ToTool(JsonElement descriptor)
    {
        var name = RequiredString(descriptor, "name");
        var title = ReadString(descriptor, "title") ?? HumanizeToolName(name);
        return new Tool
        {
            Name = name,
            Title = title,
            Description = ReadString(descriptor, "description"),
            InputSchema = descriptor.TryGetProperty("inputSchema", out var input)
                ? input.Clone()
                : EmptyObjectInputSchema.Clone(),
            OutputSchema = descriptor.TryGetProperty("outputSchema", out var output)
                ? output.Clone()
                : DefaultOutputSchema(name),
            Annotations = descriptor.TryGetProperty("annotations", out var annotations)
                ? ParseAnnotations(annotations, title)
                : DefaultToolAnnotations(name, title),
        };
    }

    private static async ValueTask<CallToolResult> CallToolAsync(
        IReadOnlyList<IMcpToolGroup> groups,
        CallToolRequestParams @params,
        McpToolCalled toolCalled,
        CancellationToken ct)
    {
        var arguments = ToArgumentsElement(@params.Arguments);
        var start = Stopwatch.GetTimestamp();
        foreach (var group in groups)
        {
            if (!group.HasTool(@params.Name))
            {
                continue;
            }

            try
            {
                var result = await group.InvokeAsync(@params.Name, arguments, ct).ConfigureAwait(false);
                toolCalled(@params.Name, result.Summary, result.IsError, Stopwatch.GetElapsedTime(start));
                return ToCallToolResult(result);
            }
            catch (ArgumentException ex)
            {
                toolCalled(@params.Name, null, true, Stopwatch.GetElapsedTime(start));
                return ToolErrorResult(ex.Message);
            }
            catch (Exception ex)
            {
                toolCalled(@params.Name, null, true, Stopwatch.GetElapsedTime(start));
                return ToolErrorResult($"Tool '{@params.Name}' failed: {ex.Message}");
            }
        }

        toolCalled(@params.Name, null, true, TimeSpan.Zero);
        return ToolErrorResult($"Unknown tool: {@params.Name}");
    }

    private static CallToolResult ToCallToolResult(McpToolResult result)
    {
        var text = result.StructuredContent.ToJsonString();
        List<ContentBlock> content = [new TextContentBlock { Text = text }];
        if (result.Image is { } image)
        {
            content.Add(new ImageContentBlock
            {
                // The SDK takes the base64 text as UTF-8 bytes.
                Data = System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(image.Data.Span)),
                MimeType = image.MimeType,
            });
        }

        return new CallToolResult
        {
            Content = content,
            StructuredContent = ParseSchema(text),
            IsError = result.IsError,
        };
    }

    private static CallToolResult ToolErrorResult(string message) => new()
    {
        Content =
        [
            new TextContentBlock { Text = message },
        ],
        IsError = true,
    };

    private static IList<Resource> BuildResources(IEnumerable<IMcpResourceProvider> providers)
    {
        var resources = new List<Resource>();
        foreach (var provider in providers)
        {
            using var doc = JsonDocument.Parse(provider.GetResourceDescriptorsJson());
            foreach (var descriptor in doc.RootElement.EnumerateArray())
            {
                var name = RequiredString(descriptor, "name");
                resources.Add(new Resource
                {
                    Uri = RequiredString(descriptor, "uri"),
                    Name = name,
                    Title = ReadString(descriptor, "title") ?? name,
                    Description = ReadString(descriptor, "description"),
                    MimeType = ReadString(descriptor, "mimeType"),
                    Annotations = new Annotations
                    {
                        Audience = [Role.Assistant],
                        Priority = 0.7f,
                    },
                });
            }
        }

        return resources;
    }

    private static async ValueTask<ReadResourceResult> ReadResourceAsync(
        IReadOnlyList<IMcpResourceProvider> providers,
        ReadResourceRequestParams @params,
        CancellationToken ct)
    {
        foreach (var provider in providers)
        {
            if (!provider.HasResource(@params.Uri))
            {
                continue;
            }

            var content = await provider.ReadAsync(@params.Uri, ct).ConfigureAwait(false);
            return new ReadResourceResult
            {
                Contents =
                [
                    new TextResourceContents
                    {
                        Uri = @params.Uri,
                        MimeType = content.MimeType,
                        Text = content.Text,
                    },
                ],
            };
        }

        throw new McpProtocolException(
            $"Unknown resource: {@params.Uri}",
            McpErrorCode.ResourceNotFound);
    }

    private static IList<Prompt> BuildPrompts(IEnumerable<IMcpPromptProvider> providers)
    {
        var prompts = new List<Prompt>();
        foreach (var provider in providers)
        {
            using var doc = JsonDocument.Parse(provider.GetPromptDescriptorsJson());
            foreach (var descriptor in doc.RootElement.EnumerateArray())
            {
                var name = RequiredString(descriptor, "name");
                prompts.Add(new Prompt
                {
                    Name = name,
                    Title = ReadString(descriptor, "title") ?? HumanizeToolName(name),
                    Description = ReadString(descriptor, "description"),
                });
            }
        }

        return prompts;
    }

    private static async ValueTask<GetPromptResult> GetPromptAsync(
        IReadOnlyList<IMcpPromptProvider> providers,
        GetPromptRequestParams @params,
        CancellationToken ct)
    {
        var arguments = ToPromptArgumentsElement(@params.Arguments);
        foreach (var provider in providers)
        {
            if (!provider.HasPrompt(@params.Name))
            {
                continue;
            }

            var result = await provider.GetAsync(@params.Name, arguments, ct).ConfigureAwait(false);
            return new GetPromptResult
            {
                Description = result.Description,
                Messages =
                [
                    new PromptMessage
                    {
                        Role = Role.User,
                        Content = new TextContentBlock { Text = result.Text },
                    },
                ],
            };
        }

        throw new McpProtocolException(
            $"Unknown prompt: {@params.Name}",
            McpErrorCode.InvalidParams);
    }

    private static JsonElement ToArgumentsElement(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return default;
        }

        var obj = new JsonObject();
        foreach (var (key, value) in arguments)
        {
            obj[key] = JsonNode.Parse(value.GetRawText());
        }

        using var doc = JsonDocument.Parse(obj.ToJsonString());
        return doc.RootElement.Clone();
    }

    private static JsonElement ToPromptArgumentsElement(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return default;
        }

        var obj = new JsonObject();
        foreach (var (key, value) in arguments)
        {
            obj[key] = JsonNode.Parse(value.GetRawText());
        }

        using var doc = JsonDocument.Parse(obj.ToJsonString());
        return doc.RootElement.Clone();
    }

    private static ToolAnnotations DefaultToolAnnotations(string name, string title)
    {
        var readOnly = IsReadOnlyTool(name);
        return new ToolAnnotations
        {
            Title = title,
            ReadOnlyHint = readOnly,
            DestructiveHint = false,
            IdempotentHint = readOnly,
            OpenWorldHint = name is "browser_navigate" or "browser_refresh" ||
                            name.StartsWith("browser_telemetry_", StringComparison.Ordinal) ||
                            name.StartsWith("lag_", StringComparison.Ordinal),
        };
    }

    private static ToolAnnotations ParseAnnotations(JsonElement annotations, string title)
    {
        var parsed = DefaultToolAnnotations(string.Empty, title);
        if (annotations.TryGetProperty("readOnlyHint", out var readOnly) &&
            readOnly.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            parsed.ReadOnlyHint = readOnly.GetBoolean();
        }

        if (annotations.TryGetProperty("destructiveHint", out var destructive) &&
            destructive.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            parsed.DestructiveHint = destructive.GetBoolean();
        }

        if (annotations.TryGetProperty("idempotentHint", out var idempotent) &&
            idempotent.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            parsed.IdempotentHint = idempotent.GetBoolean();
        }

        if (annotations.TryGetProperty("openWorldHint", out var openWorld) &&
            openWorld.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            parsed.OpenWorldHint = openWorld.GetBoolean();
        }

        return parsed;
    }

    private static bool IsReadOnlyTool(string name)
        => name is "browser_inspect"
            or "browser_console"
            or "browser_network"
            or "browser_query"
            or "browser_computed_style"
            or "browser_screenshot"
            or "browser_telemetry_traces"
            or "browser_telemetry_logs"
            or "browser_telemetry_metrics"
            or "browser_telemetry_describe"
           || name.StartsWith("lag_", StringComparison.Ordinal);

    private static JsonElement? DefaultOutputSchema(string name)
    {
        if (name.StartsWith("browser_", StringComparison.Ordinal) &&
            !name.StartsWith("browser_telemetry_", StringComparison.Ordinal))
        {
            return ParseSchema(BrowserResultSchemaJson);
        }

        if (name.StartsWith("browser_telemetry_", StringComparison.Ordinal) ||
            name.StartsWith("lag_", StringComparison.Ordinal))
        {
            return ParseSchema(ObjectSchemaJson);
        }

        return null;
    }

    private static JsonElement ParseSchema(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static string RequiredString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : throw new InvalidOperationException($"MCP descriptor is missing string property '{property}'.");

    private static string? ReadString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string HumanizeToolName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Starling Tool";
        }

        var text = name.Replace('_', ' ').Replace('-', ' ').Replace('.', ' ');
        return char.ToUpperInvariant(text[0]) + text[1..];
    }
}

/// <summary>Reports a finished tool call. <paramref name="summary"/> is the tool group's
/// <see cref="McpToolResult.Summary"/>; it is null when the call failed before the tool ran.</summary>
public delegate void McpToolCalled(string tool, string? summary, bool failed, TimeSpan duration);
