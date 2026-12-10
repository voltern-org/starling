// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Starling.Common;
using Starling.Css.Properties;
using Starling.Engine;
using Starling.Paint;

namespace Starling.Mcp.Browser;

/// <summary>
/// Model Context Protocol tools that drive one <see cref="PageSession"/>. The session serializes its own
/// calls, so a tool call and the host's frame loop may run at the same time.
/// </summary>
/// <remarks>
/// On the wall clock the session runs the page's tasks, timers, loads and page-started navigations by itself, so
/// the tools see a live page with no frame loop. Animation frame callbacks run only when the host calls
/// <see cref="PageSession.AdvanceAsync"/>.
/// </remarks>
public sealed class BrowserTools : IMcpToolGroup
{
    private const int MaxEntries = 500;
    private const int MaxMatches = 100;
    private const int MaxHtmlChars = 100_000;
    private static readonly TimeSpan WaitPoll = TimeSpan.FromMilliseconds(50);

    private readonly PageSession _page;

    public BrowserTools(PageSession page)
    {
        ArgumentNullException.ThrowIfNull(page);
        _page = page;
    }

    public string GetToolDescriptorsJson() => ToolDescriptorsJson;

    /// <summary>The tools by what they do, for a host's interface. Each tool is in one group.</summary>
    public static IReadOnlyList<BrowserToolGroup> Groups { get; } =
    [
        new("Navigate", ["browser_navigate", "browser_back", "browser_forward", "browser_refresh"]),
        new("Read", [
            "browser_screenshot",
            "browser_inspect",
            "browser_console",
            "browser_network",
            "browser_query",
            "browser_computed_style",
        ]),
        new("Input", [
            "browser_click",
            "browser_click_selector",
            "browser_move",
            "browser_scroll",
            "browser_scroll_to",
            "browser_press_key",
            "browser_type",
            "browser_focus",
        ]),
        new("Other", ["browser_wait", "browser_clipboard"]),
    ];

    private static readonly FrozenSet<string> s_names = Groups.SelectMany(group => group.Tools).ToFrozenSet(StringComparer.Ordinal);

    public bool HasTool(string name) => s_names.Contains(name);

    public async Task<McpToolResult> InvokeAsync(string name, JsonElement arguments, CancellationToken ct)
        => await DispatchAsync(name, arguments, ct).ConfigureAwait(false) with { Summary = Summarize(name, arguments) };

    // Typed text, keys, clipboard text and wait values stay out: the host shows the summary, and keys or text
    // typed one call at a time can spell a password.
    private static string? Summarize(string name, JsonElement arguments) => name switch
    {
        "browser_navigate" => Text(arguments, "url"),
        "browser_click_selector" or "browser_focus" or "browser_query" or "browser_computed_style"
            => Text(arguments, "selector"),
        "browser_click" or "browser_move" or "browser_scroll_to"
            => Number(arguments, "x") is { } x && Number(arguments, "y") is { } y ? string.Create(CultureInfo.InvariantCulture, $"{x:0.#}, {y:0.#}") : null,
        "browser_type" => Text(arguments, "text") is { } text ? Characters(text) : null,
        "browser_clipboard" => Text(arguments, "action") switch
        {
            "read" => "read",
            "write" => Text(arguments, "text") is { } text ? "write " + Characters(text) : "write",
            _ => null,
        },
        "browser_wait" => Text(arguments, "state") is "load" or "selector" or "text" or "url" ? Text(arguments, "state") : null,
        _ => null,
    };

    private static string Characters(string text)
    {
        var count = new StringInfo(text).LengthInTextElements;
        return count == 1 ? "1 character" : $"{count} characters";
    }

    private static string? Text(JsonElement arguments, string property)
        => arguments.ValueKind == JsonValueKind.Object
           && arguments.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static double? Number(JsonElement arguments, string property)
        => arguments.ValueKind == JsonValueKind.Object
           && arguments.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : null;

    private async Task<McpToolResult> DispatchAsync(string name, JsonElement arguments, CancellationToken ct)
    {
        try
        {
            return name switch
            {
                "browser_navigate" => await NavigateAsync(
                    McpArgumentReader.RequireString(arguments, "url"), ct).ConfigureAwait(false),
                "browser_back" => await LoadAsync(_page.BackAsync(ct), ct).ConfigureAwait(false),
                "browser_forward" => await LoadAsync(_page.ForwardAsync(ct), ct).ConfigureAwait(false),
                "browser_refresh" => await LoadAsync(_page.ReloadAsync(ct), ct).ConfigureAwait(false),
                "browser_screenshot" => await ScreenshotAsync(ct).ConfigureAwait(false),
                "browser_inspect" => await InspectAsync(
                    McpArgumentReader.ReadBool(arguments, "includeHtml"), ct).ConfigureAwait(false),
                "browser_console" => await ConsoleAsync(
                    McpArgumentReader.ReadOptionalString(arguments, "minLevel"),
                    Limit(arguments, 100, MaxEntries),
                    ct).ConfigureAwait(false),
                "browser_network" => await NetworkAsync(Limit(arguments, 100, MaxEntries), ct).ConfigureAwait(false),
                "browser_click" => Outcome(await _page.ClickAsync(
                    McpArgumentReader.RequireDouble(arguments, "x"),
                    McpArgumentReader.RequireDouble(arguments, "y"),
                    ct).ConfigureAwait(false)),
                "browser_click_selector" => Outcome(await _page.ClickAsync(
                    McpArgumentReader.RequireString(arguments, "selector"), ct).ConfigureAwait(false)),
                "browser_move" => Success(await _page.MoveAsync(
                    McpArgumentReader.RequireDouble(arguments, "x"),
                    McpArgumentReader.RequireDouble(arguments, "y"),
                    ct).ConfigureAwait(false)),
                "browser_scroll" => await ScrollAsync(arguments, ct).ConfigureAwait(false),
                "browser_scroll_to" => Scrolled(await _page.ScrollToAsync(
                    McpArgumentReader.RequireDouble(arguments, "x"),
                    McpArgumentReader.RequireDouble(arguments, "y"),
                    ct).ConfigureAwait(false)),
                "browser_press_key" => Success(await _page.PressKeyAsync(
                    McpArgumentReader.RequireString(arguments, "key"),
                    McpArgumentReader.ReadBool(arguments, "shift"),
                    McpArgumentReader.ReadBool(arguments, "ctrl"),
                    McpArgumentReader.ReadBool(arguments, "alt"),
                    McpArgumentReader.ReadBool(arguments, "meta"),
                    ct).ConfigureAwait(false)),
                "browser_type" => await TypeAsync(
                    McpArgumentReader.RequireString(arguments, "text"),
                    McpArgumentReader.ReadBool(arguments, "submit"),
                    ct).ConfigureAwait(false),
                "browser_focus" => Success(await _page.FocusAsync(
                    McpArgumentReader.RequireString(arguments, "selector"), ct).ConfigureAwait(false)),
                "browser_wait" => await WaitAsync(
                    McpArgumentReader.RequireString(arguments, "state"),
                    McpArgumentReader.ReadOptionalString(arguments, "value"),
                    McpArgumentReader.ReadIntOr(arguments, "timeoutMs", 5000),
                    ct).ConfigureAwait(false),
                "browser_query" => await QueryAsync(
                    McpArgumentReader.RequireString(arguments, "selector"),
                    McpArgumentReader.ReadBool(arguments, "includeText"),
                    McpArgumentReader.ReadBool(arguments, "includeHtml"),
                    Limit(arguments, 20, MaxMatches),
                    ct).ConfigureAwait(false),
                "browser_computed_style" => await ComputedStyleAsync(
                    McpArgumentReader.RequireString(arguments, "selector"),
                    McpArgumentReader.RequireString(arguments, "property"),
                    ct).ConfigureAwait(false),
                "browser_clipboard" => await ClipboardAsync(
                    McpArgumentReader.RequireString(arguments, "action"),
                    McpArgumentReader.ReadOptionalString(arguments, "text"),
                    ct).ConfigureAwait(false),
                _ => throw new ArgumentException($"Unknown browser tool: {name}", nameof(name)),
            };
        }
        catch (InvalidOperationException ex)
        {
            // No page is loaded, no element matches, or no text control has focus.
            return await FailureAsync(ex.Message, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The host stopped the load with PageSession.Stop. The request itself is still live.
            return await FailureAsync("The host stopped the load.", ct).ConfigureAwait(false);
        }
    }

    // A load returns at the page's first frame. The rest runs here, so the caller gets the loaded page
    // whether or not a host loop is advancing it.
    // An agent loads only web content. A javascript: URL would run its script in the page, and a file: URL would
    // show a local file. The engine parses the URL the same way, so the checked URL is the one that loads.
    private async Task<McpToolResult> NavigateAsync(string url, CancellationToken ct)
    {
        if (Starling.Url.UrlParser.Parse(url) is not { IsOk: true } parsed)
        {
            return await FailureAsync($"'{url}' is not an absolute URL.", ct).ConfigureAwait(false);
        }

        var target = parsed.Value;
        if (!(target.IsHttp || target.IsHttps || target.IsData || IsAboutBlank(target)))
        {
            return await FailureAsync(
                $"browser_navigate loads only http:, https: and data: URLs and about:blank, not a {target.Scheme}: URL.",
                ct).ConfigureAwait(false);
        }

        return await LoadAsync(_page.NavigateAsync(target.ToString(), ct), ct).ConfigureAwait(false);
    }

    // HTML "matches about:blank": the about scheme, the path blank and no authority.
    private static bool IsAboutBlank(Starling.Url.Url url) =>
        url.Scheme.Equals("about", StringComparison.OrdinalIgnoreCase) && url.Path == "blank" && url.Host is null
        && string.IsNullOrEmpty(url.Username) && string.IsNullOrEmpty(url.Password);

    private async Task<McpToolResult> LoadAsync(Task<Result<PageState, RenderError>> load, CancellationToken ct)
    {
        var result = await load.ConfigureAwait(false);
        if (result.IsErr)
        {
            return await FailureAsync(result.Error.Message, ct).ConfigureAwait(false);
        }

        var state = await _page.WhenLoadedAsync(ct).ConfigureAwait(false);
        return Success(state, new JsonObject
        {
            ["httpStatus"] = state.HttpStatus,
            ["navigation"] = state.Navigation switch
            {
                NavigationResult.Displayed => "displayed",
                NavigationResult.NoContent => "noContent",
                NavigationResult.Download => "download",
                _ => null,
            },
        });
    }

    private async Task<McpToolResult> ScreenshotAsync(CancellationToken ct)
    {
        using var frame = await _page.CaptureAsync(ct).ConfigureAwait(false);
        var state = await _page.GetStateAsync(ct).ConfigureAwait(false);
        var detail = new JsonObject
        {
            ["pixelWidth"] = frame.Width,
            ["pixelHeight"] = frame.Height,
            ["cssWidth"] = state.Viewport.Width,
            ["cssHeight"] = state.Viewport.Height,
            ["pixelsPerCssPixel"] = (double)frame.Width / state.Viewport.Width,
        };
        return Success(state, detail) with { Image = new McpToolImage(frame.ToPng(), "image/png") };
    }

    private async Task<McpToolResult> InspectAsync(bool includeHtml, CancellationToken ct)
    {
        var state = await _page.GetStateAsync(ct).ConfigureAwait(false);
        var console = await _page.GetConsoleAsync(ct).ConfigureAwait(false);
        var problems = new JsonArray();
        foreach (var entry in console)
        {
            if (entry.Level >= LogLevel.Warning)
            {
                problems.Add((JsonNode)ConsoleEntry(entry));
            }
        }

        var detail = new JsonObject
        {
            ["httpStatus"] = state.HttpStatus,
            ["viewport"] = new JsonObject { ["width"] = state.Viewport.Width, ["height"] = state.Viewport.Height },
            ["scrollX"] = state.ScrollX,
            ["scrollY"] = state.ScrollY,
            ["consoleProblems"] = problems,
        };
        if (includeHtml)
        {
            var root = await _page.QueryWithoutPasswordValuesAsync(":root", ct).ConfigureAwait(false);
            if (root.Count > 0)
            {
                var html = root[0].Html;
                detail["html"] = html.Length > MaxHtmlChars ? html[..MaxHtmlChars] : html;
                detail["htmlTruncated"] = html.Length > MaxHtmlChars;
            }
        }

        return Success(state, detail);
    }

    private async Task<McpToolResult> ConsoleAsync(string? minLevel, int limit, CancellationToken ct)
    {
        var floor = LogLevel.Trace;
        if (minLevel is not null && !Enum.TryParse(minLevel, ignoreCase: true, out floor))
        {
            throw new ArgumentException($"Unknown log level: {minLevel}", nameof(minLevel));
        }

        var console = await _page.GetConsoleAsync(ct).ConfigureAwait(false);
        var entries = new JsonArray();
        foreach (var entry in console.Where(e => e.Level >= floor).TakeLast(limit))
        {
            entries.Add((JsonNode)ConsoleEntry(entry));
        }

        return Success(await _page.GetStateAsync(ct).ConfigureAwait(false), entries);
    }

    private async Task<McpToolResult> NetworkAsync(int limit, CancellationToken ct)
    {
        var network = await _page.GetNetworkAsync(ct).ConfigureAwait(false);
        var entries = new JsonArray();
        foreach (var entry in network.TakeLast(limit))
        {
            entries.Add((JsonNode)new JsonObject
            {
                ["url"] = entry.Url,
                ["method"] = entry.Method,
                ["status"] = entry.StatusCode,
                ["durationMs"] = entry.Duration.TotalMilliseconds,
                ["error"] = entry.Error,
            });
        }

        return Success(await _page.GetStateAsync(ct).ConfigureAwait(false), entries);
    }

    private async Task<McpToolResult> ScrollAsync(JsonElement arguments, CancellationToken ct)
    {
        var viewport = (await _page.GetStateAsync(ct).ConfigureAwait(false)).Viewport;
        var state = await _page.ScrollAsync(
            McpArgumentReader.ReadOptionalDouble(arguments, "x") ?? viewport.Width / 2.0,
            McpArgumentReader.ReadOptionalDouble(arguments, "y") ?? viewport.Height / 2.0,
            McpArgumentReader.RequireDouble(arguments, "deltaX"),
            McpArgumentReader.RequireDouble(arguments, "deltaY"),
            ct).ConfigureAwait(false);
        return Scrolled(state);
    }

    private async Task<McpToolResult> TypeAsync(string text, bool submit, CancellationToken ct)
    {
        var state = await _page.TypeTextAsync(text, ct).ConfigureAwait(false);
        if (submit)
        {
            state = await _page.PressKeyAsync("Enter", ct: ct).ConfigureAwait(false);
        }

        return Success(state);
    }

    private async Task<McpToolResult> WaitAsync(string state, string? value, int timeoutMs, CancellationToken ct)
    {
        if (state == "load")
        {
            return Success(await _page.WhenLoadedAsync(ct).ConfigureAwait(false));
        }

        if (state is not ("selector" or "text" or "url"))
        {
            throw new ArgumentException($"Unknown wait state: {state}", nameof(state));
        }

        if (string.IsNullOrEmpty(value))
        {
            throw new ArgumentException($"A {state} wait needs a value.", nameof(value));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(timeoutMs, 0)));
        try
        {
            while (!await ReachedAsync(state, value, timeout.Token).ConfigureAwait(false))
            {
                await Task.Delay(WaitPoll, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return await FailureAsync($"Timed out after {timeoutMs} ms waiting for {state} '{value}'.", ct)
                .ConfigureAwait(false);
        }

        return Success(await _page.GetStateAsync(ct).ConfigureAwait(false));
    }

    private async Task<bool> ReachedAsync(string state, string value, CancellationToken ct)
    {
        switch (state)
        {
            case "selector":
                return (await _page.QueryWithoutPasswordValuesAsync(value, ct).ConfigureAwait(false)).Count > 0;
            case "text":
                var root = await _page.QueryWithoutPasswordValuesAsync(":root", ct).ConfigureAwait(false);
                return root.Count > 0 && root[0].Text.Contains(value, StringComparison.Ordinal);
            default:
                var url = (await _page.GetStateAsync(ct).ConfigureAwait(false)).Url;
                return url is not null && url.Contains(value, StringComparison.Ordinal);
        }
    }

    private async Task<McpToolResult> QueryAsync(
        string selector,
        bool includeText,
        bool includeHtml,
        int limit,
        CancellationToken ct)
    {
        var elements = await _page.QueryWithoutPasswordValuesAsync(selector, ct).ConfigureAwait(false);
        var matches = new JsonArray();
        foreach (var element in elements.Take(limit))
        {
            var match = new JsonObject
            {
                ["tagName"] = element.TagName,
                ["id"] = element.Id,
                ["value"] = element.Value,
            };
            if (includeText)
            {
                match["text"] = element.Text;
            }

            if (includeHtml)
            {
                match["html"] = element.Html;
            }

            matches.Add((JsonNode)match);
        }

        return Success(
            await _page.GetStateAsync(ct).ConfigureAwait(false),
            new JsonObject { ["count"] = elements.Count, ["matches"] = matches });
    }

    private async Task<McpToolResult> ComputedStyleAsync(string selector, string property, CancellationToken ct)
    {
        if (!PropertyRegistry.TryGetPropertyId(property, out var id))
        {
            throw new ArgumentException($"Unknown CSS property: {property}", nameof(property));
        }

        var value = await _page.GetComputedStyleAsync(selector, id, ct).ConfigureAwait(false);
        return Success(
            await _page.GetStateAsync(ct).ConfigureAwait(false),
            new JsonObject { ["property"] = property, ["value"] = value });
    }

    private async Task<McpToolResult> ClipboardAsync(string action, string? text, CancellationToken ct)
    {
        switch (action)
        {
            case "read":
                break;
            case "write":
                _page.Clipboard.WriteText(text ?? throw new ArgumentException("A write needs text.", nameof(text)));
                break;
            default:
                throw new ArgumentException($"Unknown clipboard action: {action}", nameof(action));
        }

        return Success(
            await _page.GetStateAsync(ct).ConfigureAwait(false),
            new JsonObject { ["text"] = _page.Clipboard.ReadText() });
    }

    private static int Limit(JsonElement arguments, int fallback, int max)
        => Math.Clamp(McpArgumentReader.ReadIntOr(arguments, "limit", fallback), 1, max);

    private static JsonObject ConsoleEntry(PageConsoleEntry entry) => new()
    {
        ["timestamp"] = entry.Timestamp.ToString("O"),
        ["level"] = entry.Level.ToString(),
        ["message"] = entry.Message,
    };

    private static McpToolResult Outcome(Result<PageState, RenderError> result)
        => result.IsOk
            ? Success(result.Value)
            : new McpToolResult(ResultObject(ok: false, state: null, result.Error.Message, detail: null), IsError: true);

    private static McpToolResult Scrolled(PageState state)
        => Success(state, new JsonObject { ["scrollX"] = state.ScrollX, ["scrollY"] = state.ScrollY });

    private static McpToolResult Success(PageState state, JsonNode? detail = null)
        => new(ResultObject(ok: true, state, error: null, detail));

    private async Task<McpToolResult> FailureAsync(string error, CancellationToken ct)
    {
        var state = await _page.GetStateAsync(ct).ConfigureAwait(false);
        return new McpToolResult(ResultObject(ok: false, state, error, detail: null), IsError: true);
    }

    private static JsonObject ResultObject(bool ok, PageState? state, string? error, JsonNode? detail) => new()
    {
        ["ok"] = ok,
        ["url"] = state?.Url,
        ["title"] = state?.Title,
        ["canGoBack"] = state?.CanGoBack ?? false,
        ["canGoForward"] = state?.CanGoForward ?? false,
        ["isBusy"] = state?.Loading ?? false,
        ["error"] = error,
        ["detail"] = detail,
    };

    // The catalogue is static. It stays a JSON literal because the server parses a fresh tree for each
    // tools/list request, and a JsonNode cannot have two parents.
    private const string ToolDescriptorsJson = """
        [
          {
            "name": "browser_navigate",
            "description": "Load an http, https or data URL, or about:blank, in the page and wait for its load event. `detail` holds the HTTP status.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "url": { "type": "string", "description": "The absolute http, https or data URL to load, or about:blank, for example https://example.com." }
              },
              "required": ["url"]
            }
          },
          {
            "name": "browser_back",
            "description": "Go back one entry in the page's history and wait for the load.",
            "inputSchema": { "type": "object", "properties": {} }
          },
          {
            "name": "browser_forward",
            "description": "Go forward one entry in the page's history and wait for the load.",
            "inputSchema": { "type": "object", "properties": {} }
          },
          {
            "name": "browser_refresh",
            "description": "Reload the current page and wait for the load.",
            "inputSchema": { "type": "object", "properties": {} }
          },
          {
            "name": "browser_screenshot",
            "description": "Return the viewport as a PNG image. `detail` holds the image size in pixels, the viewport size in CSS pixels and `pixelsPerCssPixel`. Click and move coordinates are CSS pixels: divide an image coordinate by `pixelsPerCssPixel`.",
            "inputSchema": { "type": "object", "properties": {} }
          },
          {
            "name": "browser_inspect",
            "description": "Report the page's URL, title, HTTP status, viewport, scroll offset, and console warnings and errors in `detail`.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "includeHtml": { "type": "boolean", "description": "Include the document's serialized HTML, cut at 100,000 characters. Password fields have no value attribute." }
              }
            }
          },
          {
            "name": "browser_console",
            "description": "Return the page's recent console messages and script errors in `detail`, oldest first.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "minLevel": { "type": "string", "description": "Lowest level to return: Trace, Debug, Information, Warning, Error or Critical. Defaults to Trace." },
                "limit": { "type": "integer", "description": "Most entries to return. Defaults to 100, at most 500." }
              }
            }
          },
          {
            "name": "browser_network",
            "description": "Return the page's recent HTTP requests in `detail`, oldest first: URL, method, status, duration and error.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "limit": { "type": "integer", "description": "Most entries to return. Defaults to 100, at most 500." }
              }
            }
          },
          {
            "name": "browser_click",
            "description": "Click the primary mouse button at a viewport point, in CSS pixels from the viewport's top-left corner. A text field takes focus, and a link, button or checkbox is activated.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "x": { "type": "number", "description": "X in CSS pixels from the viewport's left edge." },
                "y": { "type": "number", "description": "Y in CSS pixels from the viewport's top edge." }
              },
              "required": ["x", "y"]
            }
          },
          {
            "name": "browser_click_selector",
            "description": "Scroll the first element that matches a CSS selector into view and click the centre of its visible part. Returns an error when another element covers that point or the element has no visible box.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "selector": { "type": "string", "description": "A CSS selector." }
              },
              "required": ["selector"]
            }
          },
          {
            "name": "browser_move",
            "description": "Move the mouse to a viewport point in CSS pixels. Hover styles apply and the page gets pointer and mouse move events.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "x": { "type": "number", "description": "X in CSS pixels from the viewport's left edge." },
                "y": { "type": "number", "description": "Y in CSS pixels from the viewport's top edge." }
              },
              "required": ["x", "y"]
            }
          },
          {
            "name": "browser_scroll",
            "description": "Turn the mouse wheel at a viewport point. The delta scrolls the innermost scroll container under the point, then the page. `detail` holds the page's new scroll offset.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "deltaX": { "type": "number", "description": "Horizontal delta in CSS pixels. Positive scrolls right." },
                "deltaY": { "type": "number", "description": "Vertical delta in CSS pixels. Positive scrolls down." },
                "x": { "type": "number", "description": "X of the wheel point in CSS pixels. Defaults to the viewport centre." },
                "y": { "type": "number", "description": "Y of the wheel point in CSS pixels. Defaults to the viewport centre." }
              },
              "required": ["deltaX", "deltaY"]
            }
          },
          {
            "name": "browser_scroll_to",
            "description": "Scroll the page to an absolute document offset in CSS pixels.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "x": { "type": "number", "description": "Horizontal document offset." },
                "y": { "type": "number", "description": "Vertical document offset." }
              },
              "required": ["x", "y"]
            }
          },
          {
            "name": "browser_press_key",
            "description": "Press and release one key, such as a, Tab, Enter, Escape, Backspace, ArrowLeft or PageDown, with the given modifiers held. Control or Meta with c, x or v copies, cuts or pastes through the page session's clipboard.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "key": { "type": "string", "description": "A UI Events key value." },
                "shift": { "type": "boolean", "description": "Hold Shift." },
                "ctrl": { "type": "boolean", "description": "Hold Control." },
                "alt": { "type": "boolean", "description": "Hold Alt." },
                "meta": { "type": "boolean", "description": "Hold Command or Meta." }
              },
              "required": ["key"]
            }
          },
          {
            "name": "browser_type",
            "description": "Type text into the focused text control, one key press per character. Focus one first with browser_click or browser_focus.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "text": { "type": "string", "description": "The text to type." },
                "submit": { "type": "boolean", "description": "Press Enter after the text." }
              },
              "required": ["text"]
            }
          },
          {
            "name": "browser_focus",
            "description": "Focus the first element that matches a CSS selector.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "selector": { "type": "string", "description": "A CSS selector." }
              },
              "required": ["selector"]
            }
          },
          {
            "name": "browser_wait",
            "description": "Wait for the page: `load` runs the rest of the current load, `selector` waits for a matching element, `text` for text in the document, and `url` for the page URL to contain a string. The host's frame loop runs the page's timers during the wait.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "state": { "type": "string", "enum": ["load", "selector", "text", "url"] },
                "value": { "type": "string", "description": "The selector, text or URL part. Required unless state is load." },
                "timeoutMs": { "type": "integer", "description": "Longest wait in milliseconds. Defaults to 5000." }
              },
              "required": ["state"]
            }
          },
          {
            "name": "browser_query",
            "description": "Return the elements that match a CSS selector, in tree order: tag name, id and form control value, in `detail`. A password field's value is null, and its HTML has no value attribute.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "selector": { "type": "string", "description": "A CSS selector." },
                "includeText": { "type": "boolean", "description": "Include each element's text content." },
                "includeHtml": { "type": "boolean", "description": "Include each element's serialized HTML." },
                "limit": { "type": "integer", "description": "Most matches to return. Defaults to 20, at most 100." }
              },
              "required": ["selector"]
            }
          },
          {
            "name": "browser_computed_style",
            "description": "Return the computed value of one CSS property on the first element that matches a selector.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "selector": { "type": "string", "description": "A CSS selector." },
                "property": { "type": "string", "description": "A CSS property name, such as color or font-size." }
              },
              "required": ["selector", "property"]
            }
          },
          {
            "name": "browser_clipboard",
            "description": "Read or write the plain text on the page session's clipboard. It is in memory and is not the operating system clipboard. `detail` holds the text after the call.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "action": { "type": "string", "enum": ["read", "write"] },
                "text": { "type": "string", "description": "The text to write." }
              },
              "required": ["action"]
            }
          }
        ]
        """;
}

/// <summary>Browser tools that do one kind of thing, such as navigation.</summary>
/// <param name="Name">The group's name, such as <c>Navigate</c>.</param>
/// <param name="Tools">The tool names, such as <c>browser_navigate</c>.</param>
public sealed record BrowserToolGroup(string Name, IReadOnlyList<string> Tools);
