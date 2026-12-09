// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Starling.Engine;

namespace Starling.Bench;

/// <summary>
/// Loads the github.com snapshot through the engine with one script that writes to one element
/// and then reads it back, and prints the time and allocation of each read. The reads go through
/// the layout host a page script uses while the page loads.
/// Usage: <c>scriptread [--write style|class|child] [--target selector] [--groups N]</c>.
/// With no <c>--write</c>, it loads the page once for each kind of write.
/// </summary>
/// <remarks>
/// The script runs two shapes, each <c>--groups</c> times: a write, a <c>getComputedStyle</c> read
/// of <c>opacity</c> and an <c>offsetWidth</c> read; then a write and the <c>opacity</c> read
/// alone. A <c>style</c> write sets an inline opacity, a <c>class</c> write toggles a class that
/// a rule names, and a <c>child</c> write replaces an empty child and sets an inline opacity.
/// The page's own scripts are removed and its absolute URLs made unusable, so the load makes no
/// network request. <c>performance.now()</c> reads the page clock, so the script marks each step
/// through the console and the host reads the wall clock at each mark.
/// </remarks>
internal static partial class ScriptReadProgram
{
    private const string MarkPrefix = "scriptread:";
    private const string PageName = "scriptread.generated.html";

    private static readonly string[] s_writes = ["style", "class", "child"];

    public static async Task<int> RunAsync(string[] args)
    {
        Fixtures.RequireGitHubSnapshot();
        var write = Option(args, "--write");
        var target = Option(args, "--target") ?? "main h1";
        var groups = int.Parse(Option(args, "--groups") ?? "12", CultureInfo.InvariantCulture);
        if (write is not null && !s_writes.Contains(write))
        {
            Console.Error.WriteLine("--write takes style, class or child.");
            return 2;
        }

        foreach (var kind in write is null ? s_writes : [write])
        {
            var exit = await MeasureAsync(kind, target, groups).ConfigureAwait(false);
            if (exit != 0)
            {
                return exit;
            }
        }

        return 0;
    }

    private static async Task<int> MeasureAsync(string write, string target, int groups)
    {
        // Beside the snapshot's index.html, so its relative asset URLs resolve.
        var pagePath = Path.Combine(Fixtures.GitHubSnapshotRoot, PageName);
        File.WriteAllText(pagePath, PageHtml(File.ReadAllText(Fixtures.GitHubHtmlPath), write, target, groups));

        var marks = new List<Mark>();
        var layouts = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == Starling.Common.Diagnostics.StarlingTelemetry.SourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Name == "engine.prelayout_for_js" ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            ActivityStopped = _ => layouts++,
        };
        ActivitySource.AddActivityListener(listener);

        // The precise count stops every thread, so a step runs from the end of one mark to the start of the next.
        using var logs = new MarkLoggerFactory(mark =>
        {
            var reached = Stopwatch.GetTimestamp();
            var allocated = GC.GetTotalAllocatedBytes(precise: true);
            marks.Add(new Mark(mark, reached, Stopwatch.GetTimestamp(), allocated, layouts));
        });
        var engine = new StarlingEngine(logs);
        var options = new RenderOptions(new ViewportSize(1280, 720)) { LocalFiles = Starling.Net.LocalFileAccess.PageDirectory };
        var result = await engine.LayoutPageAsync(new Uri(pagePath).AbsoluteUri, options).ConfigureAwait(false);
        if (!result.IsOk)
        {
            Console.Error.WriteLine(result.Error.Message);
            return 1;
        }

        using var page = result.Value;
        var failure = marks.FirstOrDefault(static mark => mark.Name.StartsWith("error", StringComparison.Ordinal));
        if (failure is not null || marks.Count == 0)
        {
            Console.Error.WriteLine(failure is null ? "The page script did not run." : $"The page script failed: {failure.Name}");
            return 1;
        }

        Console.WriteLine($"github snapshot, {write} write to '{target}', {groups} groups per shape");
        Report(marks, "write, opacity, offset", "a:write", "a:opacity", "opacity read");
        Report(marks, "write, opacity, offset", "a:opacity", "a:offset", "offset read");
        Report(marks, "write, opacity", "b:write", "b:opacity", "opacity read");
        return 0;
    }

    private static string? Option(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    // One line per step: the spread of its time, its allocation and the script layouts it ran.
    private static void Report(List<Mark> marks, string shape, string from, string to, string step)
    {
        var times = new List<double>();
        var bytes = new List<double>();
        var layouts = 0;
        for (var i = 1; i < marks.Count; i++)
        {
            if (marks[i].Name == to && marks[i - 1].Name == from)
            {
                times.Add(Stopwatch.GetElapsedTime(marks[i - 1].Left, marks[i].Reached).TotalMilliseconds);
                bytes.Add(marks[i].AllocatedBytes - marks[i - 1].AllocatedBytes);
                layouts += marks[i].Layouts - marks[i - 1].Layouts;
            }
        }

        times.Sort();
        bytes.Sort();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  {shape,-22} {step,-12} median {times[times.Count / 2],8:F2} ms (min {times[0]:F2}, max {times[^1]:F2}), "
            + $"median {bytes[bytes.Count / 2] / 1048576d,7:F2} MB, {layouts} layouts in {times.Count} reads"));
    }

    private static string PageHtml(string snapshot, string write, string target, int groups)
    {
        var html = PageScript().Replace(snapshot, static match =>
            match.Groups["type"].Value is "application/json" or "importmap" ? match.Value : string.Empty);
        html = AbsoluteUrl().Replace(html, "blocked://");
        // Each write differs from the one before it, so none is a write of the same value.
        var mutate = write switch
        {
            "style" => "el.style.opacity = String(0.2 + (k++ % 50) / 100);",
            "class" => "el.classList.toggle('scriptread-on');",
            _ => "if (probe) { el.removeChild(probe); } probe = document.createElement('div'); el.appendChild(probe);"
                + "el.style.opacity = String(0.2 + (k++ % 50) / 100);",
        };
        var script = new StringBuilder()
            .Append("<style>.scriptread-on { opacity: 0.5; }</style>")
            .Append("<script>(function () { try {")
            .Append("var el = document.querySelector('").Append(JavaScriptEncoder.Default.Encode(target)).Append("');")
            .Append("var mark = function (name) { console.log('").Append(MarkPrefix).Append("' + name); };")
            .Append("var n = ").Append(groups.ToString(CultureInfo.InvariantCulture)).Append(", i, k = 0, probe = null;")
            // The first read lays the page out from nothing, which no later read does.
            .Append("getComputedStyle(el).opacity; el.offsetWidth;")
            .Append("for (i = 0; i < n; i++) {").Append(mutate)
            .Append("mark('a:write'); getComputedStyle(el).opacity; mark('a:opacity'); el.offsetWidth; mark('a:offset'); }")
            .Append("for (i = 0; i < n; i++) {").Append(mutate)
            .Append("mark('b:write'); getComputedStyle(el).opacity; mark('b:opacity'); }")
            .Append("} catch (e) { console.log('").Append(MarkPrefix).Append("error ' + e); } })();</script>");
        var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return end < 0 ? html + script : html.Insert(end, script.ToString());
    }

    [GeneratedRegex("""<script\b(?:[^>]*?\btype="(?<type>[^"]*)")?[^>]*>.*?</script>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex PageScript();

    // The svg and xhtml namespace names are not fetched.
    [GeneratedRegex("""https?://(?!www\.w3\.org/)""", RegexOptions.IgnoreCase)]
    private static partial Regex AbsoluteUrl();

    private sealed record Mark(string Name, long Reached, long Left, long AllocatedBytes, int Layouts);

    // Passes each console message that starts with the mark prefix to a callback, on the script's thread.
    private sealed class MarkLoggerFactory(Action<string> onMark) : ILoggerFactory, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Information || state is not IReadOnlyList<KeyValuePair<string, object?>> values)
            {
                return;
            }

            foreach (var (key, value) in values)
            {
                if (key == "Message" && value is string message && message.StartsWith(MarkPrefix, StringComparison.Ordinal))
                {
                    onMark(message[MarkPrefix.Length..]);
                }
            }
        }
    }
}
