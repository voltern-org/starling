using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Engine;
using Starling.Headless.Browse;
using Starling.Headless.Browse.Terminal;
using Starling.Html.Tokenizer;
using Starling.Mcp;
using Starling.Telemetry.Mcp;
using Starling.Net;
using Starling.Paint;
using Starling.Telemetry;

namespace Starling.Headless;

/// <summary>
/// CLI for static rendering, the terminal browser and engine inspection.
/// Exits with 0 on success, 1 on failure, 2 on a usage error and 130 when canceled.
/// </summary>
internal static class Program
{
    internal const int ExitUsage = 2;
    internal const int ExitCanceled = 130;

    private static ILoggerFactory s_loggerFactory = NullLoggerFactory.Instance;

    // Response files are off, so an argument such as "@page.html" stays a path.
    private static readonly ParserConfiguration s_parserConfiguration = new() { ResponseFileTokenReplacer = null };

    public static async Task<int> Main(string[] args)
    {
        // A shell asks for completions on every Tab press, so the answer must not start telemetry or wait on MCP.
        if (args is [var first, ..] && first.StartsWith("[suggest", StringComparison.Ordinal))
        {
            return await InvokeAsync(args);
        }

        // Wire OpenTelemetry before we do anything observable. When launched by
        // Aspire, OTEL_EXPORTER_OTLP_ENDPOINT is set and traces/metrics/logs
        // flow to the dashboard. Direct runs keep console diagnostics only
        // unless trace output or MCP telemetry is enabled.
        //
        // When STARLING_HEADLESS_MCP_URL is set we also build the in-memory
        // ring-buffer sinks so the MCP server can hand
        // spans/logs/metrics back to driving agents.
        // If STARLING_TELEMETRY_DAEMON is set, route the OpenTelemetry Protocol
        // exporter to the standalone daemon.
        OtelBootstrap.ConfigureDaemonExportFromEnv();

        var mcpUrl = ResolveMcpUrl();
        var withInMemorySinks = mcpUrl is not null;
        using var telemetry = OtelBootstrap.Initialize("starling-headless", withInMemorySinks);
        // The logger factory from Initialize already writes to stderr (console
        // provider) and, when OTEL_EXPORTER_OTLP_ENDPOINT is set, exports log
        // records over the OpenTelemetry Protocol. STARLING_DIAG_TRACE=1 lowers
        // the console floor to Trace so paint span timings appear on stderr;
        // default stays Info to keep normal CLI runs quiet.
        s_loggerFactory = telemetry.LoggerFactory;

        var mcp = mcpUrl is not null && telemetry.TelemetryStream is not null && ResolveMcpToken() is { } mcpToken
            ? StartMcpServer(mcpUrl, mcpToken, telemetry.TelemetryStream)
            : null;
        try
        {
            var exitCode = await InvokeAsync(args);

            // With the MCP enabled, hold the process open
            // after the subcommand finishes so a driving agent can inspect
            // post-mortem telemetry. Exits on Ctrl+C with the subcommand's
            // return code preserved.
            if (mcp is not null)
            {
                WaitForShutdownSignal(mcp.Endpoint);
            }

            return exitCode;
        }
        finally
        {
            if (mcp is not null)
            {
                mcp.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
    }

    internal static ParseResult Parse(string[] args) => BuildRootCommand().Parse(args, s_parserConfiguration);

    /// <summary>
    /// Parses <paramref name="args"/> and runs the command. Help and the version go to
    /// <paramref name="output"/>; usage errors go to <paramref name="error"/> with exit code 2.
    /// Both default to the process console.
    /// </summary>
    internal static async Task<int> InvokeAsync(string[] args, TextWriter? output = null, TextWriter? error = null)
    {
        error ??= Console.Error;
        var parseResult = Parse(args);

        // Help would go to stdout, where a script reads it as the result, so a usage error names only the command.
        if (parseResult.Action is ParseErrorAction)
        {
            foreach (var parseError in parseResult.Errors)
            {
                await error.WriteLineAsync($"error: {parseError.Message}");
            }

            await error.WriteLineAsync($"Run '{CommandPath(parseResult.CommandResult)} --help' for usage.");
            return ExitUsage;
        }

        return await parseResult.InvokeAsync(new InvocationConfiguration { Output = output ?? Console.Out, Error = error });
    }

    private static string CommandPath(CommandResult command) =>
        command.Parent is CommandResult parent ? $"{CommandPath(parent)} {command.Command.Name}" : "starling";

    internal static RootCommand BuildRootCommand()
    {
        var root = new RootCommand("Renders web pages with the Starling web engine.")
        {
            RenderCommand(),
            BrowseCommand(),
            TokenizeCommand(),
            CompletionCommand(),
        };

        // A bare `starling` shows help, not a missing-command error.
        root.SetAction(parseResult => new HelpAction().Invoke(parseResult));
        return root;
    }

    private static Argument<string> UrlOrFileArgument() => new("url-or-file") { Description = "URL or local file path." };

    private static Option<bool> AllowLocalFilesOption() => new("--allow-local-files")
    {
        Description = "Let a local page read the files in its own directory and below from script and CORS requests.",
    };

    private static LocalFileAccess LocalFiles(bool allow) => allow ? LocalFileAccess.PageDirectory : LocalFileAccess.Strict;

    private static Command RenderCommand()
    {
        var input = UrlOrFileArgument();
        var output = new Option<string>("--output", "-o")
        {
            Description = "PNG file to write. With --frames, each frame number goes before the extension.",
            HelpName = "file",
            DefaultValueFactory = _ => "out.png",
        };
        // Nullable with the default in the description, because help would print the default as a record.
        var viewport = new Option<ViewportSize?>("--viewport")
        {
            Description = "Viewport size in CSS px. [default: 800x600]",
            HelpName = "WxH",
            CustomParser = result => TryParseViewport(result.Tokens[0].Value, out var size)
                ? size
                : Invalid<ViewportSize?>(result, "use WxH, such as 1024x768"),
        };
        var fontSize = new Option<float>("--font-size")
        {
            Description = "Default font size in CSS px.",
            HelpName = "px",
            DefaultValueFactory = _ => RenderOptions.DefaultFontSize,
            CustomParser = result => float.TryParse(result.Tokens[0].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var size)
                && size > 0
                    ? size
                    : Invalid<float>(result, "use a number greater than 0"),
        };
        var frames = new Option<int>("--frames")
        {
            Description = "Number of frames to write.",
            HelpName = "count",
            DefaultValueFactory = _ => 1,
            CustomParser = result => int.TryParse(result.Tokens[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                && count >= 1
                    ? count
                    : Invalid<int>(result, "use a whole number of 1 or more"),
        };
        var frameStep = new Option<long>("--frame-step")
        {
            Description = "Time between frames, in milliseconds or with an ms or s suffix.",
            HelpName = "time",
            DefaultValueFactory = _ => 16,
            CustomParser = result => TryParseFrameStep(result.Tokens[0].Value, out var ms)
                ? ms
                : Invalid<long>(result, "use a time such as 16ms, 16 or 0.5s"),
        };
        var dumpLayout = new Option<bool>("--dump-layout") { Description = "Print the box tree to stderr." };
        var allowLocalFiles = AllowLocalFilesOption();

        var command = new Command("render", "Write a PNG of the page.")
        {
            input, output, viewport, fontSize, frames, frameStep, dumpLayout, allowLocalFiles,
        };
        command.SetAction((parseResult, ct) => Render(
            parseResult.GetRequiredValue(input),
            parseResult.GetRequiredValue(output),
            new RenderOptions(parseResult.GetValue(viewport) ?? new ViewportSize(800, 600), parseResult.GetValue(fontSize))
            {
                LocalFiles = LocalFiles(parseResult.GetValue(allowLocalFiles)),
            },
            parseResult.GetValue(frames),
            parseResult.GetValue(frameStep),
            parseResult.GetValue(dumpLayout),
            ct));
        return command;
    }

    private static Command BrowseCommand()
    {
        var input = UrlOrFileArgument();
        var allowLocalFiles = AllowLocalFilesOption();
        var touch = new Option<bool>("--touch") { Description = "Send primary presses and drags as one touch contact." };
        var command = new Command("browse", "Open the page in the terminal.") { input, allowLocalFiles, touch };
        command.SetAction(async (parseResult, ct) =>
        {
            // The shared logger factory writes to stderr, which is the terminal the outline is drawn on.
            using var driver = new PageDriver(NullLoggerFactory.Instance, LocalFiles(parseResult.GetValue(allowLocalFiles)), parseResult.GetValue(touch));
            return await BrowseApp.RunAsync(driver, NormalizeUrlOrPath(parseResult.GetRequiredValue(input)), ct);
        });
        return command;
    }

    private static Command TokenizeCommand()
    {
        var file = new Argument<string>("file") { Description = "HTML file to tokenize." };
        var command = new Command("tokenize", "Print the HTML tokens of a file.") { file };
        command.SetAction(parseResult => Tokenize(parseResult.GetRequiredValue(file)));
        return command;
    }

    private static Command CompletionCommand()
    {
        var shell = new Argument<string>("shell") { Description = "Shell to complete in." };
        shell.AcceptOnlyFromAmong([.. ShellCompletion.Shells]);
        var command = new Command("completion", "Print the tab-completion script for a shell.") { shell };
        command.SetAction(parseResult =>
            parseResult.InvocationConfiguration.Output.Write(ShellCompletion.Script(parseResult.GetRequiredValue(shell))));
        return command;
    }

    private static T Invalid<T>(ArgumentResult result, string expected)
    {
        var name = result.Parent is OptionResult option ? option.Option.Name : result.Argument.Name;
        result.AddError($"Invalid value '{result.Tokens[0].Value}' for {name}: {expected}.");
        return default!;
    }

    private static Uri? ResolveMcpUrl()
    {
        var raw = Environment.GetEnvironmentVariable("STARLING_HEADLESS_MCP_URL");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            Console.Error.WriteLine(
                $"warning: STARLING_HEADLESS_MCP_URL is not a valid absolute URL ('{raw}'); MCP disabled.");
            return null;
        }
        return uri;
    }

    // The token comes from STARLING_HEADLESS_MCP_TOKEN, or the host makes one and prints it. It goes to stderr, not
    // to the logger: a log record reaches the telemetry that the MCP tools return. Null for an invalid token, which
    // leaves the server off.
    private static McpClientAccess.Bearer? ResolveMcpToken()
    {
        const string variable = "STARLING_HEADLESS_MCP_TOKEN";
        var configured = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(configured))
        {
            var generated = McpClientAccess.Bearer.Generate();
            Console.Error.WriteLine($"[mcp] token {generated.Token}");
            return generated;
        }

        try
        {
            return new McpClientAccess.Bearer(configured);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"warning: {variable} is not a valid token ({ex.Message}); MCP disabled.");
            return null;
        }
    }

    private static StarlingMcpServer? StartMcpServer(Uri endpoint, McpClientAccess.Bearer access, TelemetryStream telemetry)
    {
        try
        {
            var server = new StarlingMcpServer(
                endpoint: endpoint,
                access: access,
                identity: new McpServerIdentity(
                    "starling-headless",
                    "Starling Headless",
                    "Use browser_telemetry_* tools to inspect recent engine telemetry."),
                toolGroups: [new TelemetryTools(telemetry)],
                resourceProviders: [new TelemetryResources(telemetry)]);
            server.StartAsync().GetAwaiter().GetResult();
            Console.Error.WriteLine($"[mcp] listening on {server.Endpoint}");
            return server;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"warning: MCP server failed to start: {ex.Message}");
            return null;
        }
    }

    private static void WaitForShutdownSignal(Uri endpoint)
    {
        Console.Error.WriteLine(
            $"[mcp] subcommand finished — server still listening on {endpoint}. " +
            "Press Ctrl+C to exit.");
        using var done = new ManualResetEventSlim(false);
        ConsoleCancelEventHandler handler = (_, e) =>
        {
            e.Cancel = true;
            done.Set();
        };
        Console.CancelKeyPress += handler;
        try
        {
            done.Wait();
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    /// <summary>
    /// Dumps the WHATWG HTML tokenizer's output for the given file. Useful for
    /// debugging tokenizer state output.
    /// </summary>
    private static int Tokenize(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"error: cannot read '{path}': {ex.Message}");
            return 1;
        }

        var sink = new ConsoleParseErrorSink();
        var t = new HtmlTokenizer(sink);
        t.Feed(text);
        t.EndOfInput();

        Console.WriteLine($"tokenizing {path} ({text.Length} bytes)");
        Console.WriteLine(new string('-', 60));

        var n = 0;
        while (true)
        {
            HtmlToken? tok;
            try { tok = t.ReadToken(); }
            catch (NotImplementedException ex)
            {
                Console.WriteLine($"… tokenizer reached an unimplemented state: {ex.Message}");
                Console.WriteLine("   (this file exercises tokenizer states that are not implemented yet)");
                break;
            }
            if (tok is null)
            {
                break;
            }

            Console.WriteLine($"{++n,4}: {FormatToken(tok)}");
            if (tok is EndOfFileToken)
            {
                break;
            }
        }

        if (sink.Count > 0)
        {
            Console.WriteLine(new string('-', 60));
            Console.WriteLine($"{sink.Count} parse error(s) reported.");
        }
        return 0;
    }

    private static string FormatToken(HtmlToken tok) => tok switch
    {
        CharacterToken { CodePoint: var cp } => cp switch
        {
            '\n' => "Character('\\n')",
            '\r' => "Character('\\r')",
            '\t' => "Character('\\t')",
            < 32 or 0x7F => $"Character(U+{cp:X4})",
            _ => $"Character('{(char)cp}')",
        },
        StartTagToken st => $"StartTag <{st.Name}{FormatAttrs(st.Attributes)}{(st.SelfClosing ? "/" : "")}>",
        EndTagToken et => $"EndTag </{et.Name}>",
        CommentToken c => $"Comment(\"{c.Data.Replace("\\", "\\\\").Replace("\"", "\\\"")}\")",
        DoctypeToken d => $"Doctype(name={d.Name ?? "(null)"})",
        EndOfFileToken => "EOF",
        _ => tok.ToString() ?? "(unknown)",
    };

    private static string FormatAttrs(IReadOnlyList<HtmlAttribute> attrs)
    {
        if (attrs.Count == 0)
        {
            return "";
        }

        var parts = attrs.Select(a => $" {a.Name}=\"{a.Value}\"");
        return string.Concat(parts);
    }

    /// <summary>Parse-error sink that prints to stderr. Useful in the CLI.</summary>
    private sealed class ConsoleParseErrorSink : IParseErrorSink
    {
        public int Count { get; private set; }

        public void Report(HtmlParseError code, int line, int column)
        {
            Count++;
            Console.Error.WriteLine($"  parse error at {line}:{column} — {code}");
        }
    }

    private static async Task<int> Render(
        string input, string output, RenderOptions options, int frames, long frameStepMs, bool dumpLayout, CancellationToken ct)
    {
        // Allow bare paths in addition to file:// URLs — agent ergonomics.
        var url = NormalizeUrlOrPath(input);

        ProgramStatus.Write(ProgramStatus.Working($"Rendering {input}"));
        try
        {
            var engine = new StarlingEngine(loggerFactory: s_loggerFactory);
            return frames > 1
                ? await RenderFrameSequence(engine, url, options, output, frames, frameStepMs, ct)
                : await RenderPage(engine, url, options, output, dumpLayout, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ProgramStatus.Write(ProgramStatus.Error("Canceled"));
            return ExitCanceled;
        }
        catch (Exception ex)
        {
            ProgramStatus.Write(ProgramStatus.Error(ex.Message));
            throw;
        }
    }

    private static async Task<int> RenderPage(
        StarlingEngine engine, string url, RenderOptions options, string output, bool dumpLayout, CancellationToken ct)
    {
        var result = await engine.LayoutPageAsync(url, options, ct);
        return result.Match(
            page =>
            {
                using (page)
                {
                    if (dumpLayout)
                    {
                        DumpLayout(page.Root, 0);
                    }

                    try
                    {
                        var ok = engine.CaptureToPng(page, output, nowMs: 0, fullPage: false);
                        Console.WriteLine($"rendered {ok.OutputPath} ({ok.Width}x{ok.Height})");
                        if (ErrorStatusFailure(url, page.HttpStatus) is { } failure)
                        {
                            return failure;
                        }

                        ProgramStatus.Write(ProgramStatus.Done($"Rendered {ok.OutputPath} ({ok.Width}x{ok.Height})"));
                        return 0;
                    }
                    catch (Exception ex)
                    {
                        return RenderFailed($"render failed: {ex.Message}");
                    }
                }
            },
            err => RenderFailed(err.Message));
    }

    // The picture of an error page is still written, but scripts must see that the page was not found.
    private static int? ErrorStatusFailure(string url, int? httpStatus) =>
        httpStatus is >= 400 and var status ? RenderFailed($"{url} returned HTTP {status}") : null;

    private static int RenderFailed(string message)
    {
        Console.Error.WriteLine($"error: {message}");
        ProgramStatus.Write(ProgramStatus.Error(message));
        return 1;
    }

    private static async Task<int> RenderFrameSequence(
        StarlingEngine engine, string url, RenderOptions options, string outputTemplate,
        int frames, long frameStepMs, CancellationToken ct = default)
    {
        // Lay the page out once, then ask the engine to repaint at evenly
        // spaced frame timestamps. The animation/transition engines on the
        // retained LaidOutPage carry their state forward between calls so
        // CSS animations sample correctly across the sequence.
        var layoutTask = engine.LayoutPageAsync(url, options, ct);
        var layoutResult = await layoutTask;
        return layoutResult.Match(
            page =>
            {
                using (page)
                {
                    var width = 0; var height = 0;
                    var pad = frames.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
                    var dir = Path.GetDirectoryName(outputTemplate);
                    var stem = Path.GetFileNameWithoutExtension(outputTemplate);
                    var ext = Path.GetExtension(outputTemplate);
                    if (string.IsNullOrEmpty(ext))
                    {
                        ext = ".png";
                    }

                    try
                    {
                        for (var i = 0; i < frames; i++)
                        {
                            var nowMs = i * frameStepMs;
                            var bitmap = engine.RenderFrame(page, nowMs);
                            try
                            {
                                var name = $"{stem}{i.ToString("D" + pad, System.Globalization.CultureInfo.InvariantCulture)}{ext}";
                                var path = string.IsNullOrEmpty(dir) ? name : Path.Combine(dir, name);
                                if (!string.IsNullOrEmpty(dir))
                                {
                                    Directory.CreateDirectory(dir);
                                }

                                bitmap.SaveAsPng(path);
                                width = bitmap.Width; height = bitmap.Height;
                                Console.WriteLine($"rendered {path} ({bitmap.Width}x{bitmap.Height}) @ t={nowMs}ms");
                            }
                            finally
                            {
                                bitmap.Dispose();
                            }
                        }

                        Console.WriteLine($"wrote {frames} frames ({width}x{height}) step={frameStepMs}ms.");
                        if (ErrorStatusFailure(url, page.HttpStatus) is { } failure)
                        {
                            return failure;
                        }

                        ProgramStatus.Write(ProgramStatus.Done($"Rendered {frames} frames ({width}x{height})"));
                        return 0;
                    }
                    catch (Exception ex)
                    {
                        return RenderFailed($"render failed: {ex.Message}");
                    }
                }
            },
            err => RenderFailed(err.Message));
    }

    private static bool TryParseFrameStep(string raw, out long ms)
    {
        ms = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var s = raw.Trim();
        if (s.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
        {
            s = s[..^2];
        }
        else if (s.EndsWith("s", StringComparison.OrdinalIgnoreCase))
        {
            if (!double.TryParse(s[..^1], System.Globalization.CultureInfo.InvariantCulture, out var sec) || sec <= 0)
            {
                return false;
            }

            ms = (long)(sec * 1000);
            return ms > 0;
        }
        if (!long.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out ms) || ms <= 0)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Pretty-prints the laid-out box tree to stderr — one indented line per box
    /// with its element tag/classes/id and computed <c>Frame</c> (x/y/w/h in the
    /// page coordinate space). Text boxes also report their line-fragment count
    /// and summed fragment width, which is the actual measured text extent
    /// (a <see cref="Starling.Layout.Box.TextBox"/>'s own <c>Frame</c> stays
    /// zero — its geometry lives on the fragments). Enabled by
    /// <c>render --dump-layout</c>; invaluable for diagnosing layout/centering
    /// bugs without a screenshot.
    /// </summary>
    private static void DumpLayout(Starling.Layout.Box.Box box, int depth)
    {
        var el = box.Element;
        var tag = el?.TagName ?? box.Kind.ToString();
        var cls = el is null ? "" : string.Join(".", el.ClassList);
        var label = string.IsNullOrEmpty(cls) ? tag : $"{tag}.{cls}";
        if (!string.IsNullOrEmpty(el?.Id))
        {
            label += $"#{el!.Id}";
        }

        var txt = "";
        if (box is Starling.Layout.Box.TextBox t)
        {
            var fw = 0d;
            foreach (var fr in t.Fragments)
            {
                fw += fr.Width;
            }

            var preview = t.Text.Length > 30 ? t.Text[..30] : t.Text;
            txt = $" \"{preview}\" frags={t.Fragments.Count} fw={fw:F0}";
        }
        var f = box.Frame;
        Console.Error.WriteLine($"{new string(' ', depth * 2)}{label}{txt}  [x={f.X:F0} y={f.Y:F0} w={f.Width:F0} h={f.Height:F0}]");
        foreach (var c in box.Children)
        {
            DumpLayout(c, depth + 1);
        }
    }

    private static bool TryParseViewport(string s, out ViewportSize size)
    {
        size = default;
        var x = s.IndexOf('x', StringComparison.OrdinalIgnoreCase);
        if (x <= 0 || x == s.Length - 1)
        {
            return false;
        }

        if (!int.TryParse(s[..x], out var w) || !int.TryParse(s[(x + 1)..], out var h))
        {
            return false;
        }

        if (w <= 0 || h <= 0)
        {
            return false;
        }

        size = new ViewportSize(w, h);
        return true;
    }

    private static string NormalizeUrlOrPath(string input)
    {
        if (input.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            return input;
        }

        if (input.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return input;
        }

        if (input.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return input;
        }
        // Bare path → file://
        var full = Path.GetFullPath(input);
        return "file://" + (full.StartsWith('/') ? full : "/" + full.Replace('\\', '/'));
    }
}
