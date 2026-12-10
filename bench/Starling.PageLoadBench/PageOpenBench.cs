// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using System.Globalization;
using Starling.Common.Diagnostics;
using Starling.Engine;

namespace Starling.PageLoadBench;

/// <summary>
/// Opens small pages through one <see cref="PageSession"/> and prints the median time per
/// <see cref="PageSession.NavigateAsync"/> after warm-up, so one-time JIT and type loading
/// are left out, and the median time to create a page's script session. Cases: <c>plain</c>
/// has no script; <c>script</c> has one small inline script; <c>upgraded</c> opens the plain page and then
/// runs a host <c>javascript:</c> URL in it, which creates its script realm.
/// Usage: <c>pageopen [opens] [case]</c>; the case defaults to both.
/// </summary>
internal static class PageOpenBench
{
    private const int Warmup = 50;
    private const string SessionSpan = "engine.begin_scripts";

    public static async Task RunAsync(string dir, int opens, string? only)
    {
        await File.WriteAllTextAsync(Path.Combine(dir, "plain.html"),
            "<!doctype html><title>t</title><style>p{margin:1em}</style><h1>Title</h1><p>Some text <a href=x.html>a link</a>.</p>").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(dir, "script.html"),
            "<!doctype html><title>t</title><style>p{margin:1em}</style><h1>Title</h1><p id=p>Some text.</p>"
            + "<script>document.getElementById('p').textContent += ' More.';</script>").ConfigureAwait(false);
        foreach (var name in only is null ? ["plain", "script", "upgraded"] : new[] { only })
        {
            await MeasureAsync(dir, name, opens).ConfigureAwait(false);
        }
    }

    private static async Task MeasureAsync(string dir, string name, int opens)
    {
        var upgrade = name == "upgraded";
        var url = new Uri(Path.Combine(dir, (upgrade ? "plain" : name) + ".html")).AbsoluteUri;
        var sessions = new List<double>();
        var allocated = new List<long>();
        var measuring = false;
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == StarlingTelemetry.SourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Name == SessionSpan ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            // Session creation runs on one thread, so the thread's allocation counter brackets it.
            ActivityStarted = activity => activity.SetCustomProperty(SessionSpan, GC.GetAllocatedBytesForCurrentThread()),
            ActivityStopped = activity =>
            {
                if (measuring && activity.OperationName == SessionSpan)
                {
                    lock (sessions)
                    {
                        sessions.Add(activity.Duration.TotalMilliseconds);
                        allocated.Add(GC.GetAllocatedBytesForCurrentThread() - (long)activity.GetCustomProperty(SessionSpan)!);
                    }
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        // A manual clock: the session runs the page only in its calls, so each measured call holds all of its work and
        // no real waiting.
        await using var session = new PageSession(new ManualPageClock(), new RenderOptions(new ViewportSize(1024, 768)));
        var times = new List<double>();
        for (var i = 0; i < Warmup + opens; i++)
        {
            measuring = i >= Warmup;
            var clock = Stopwatch.StartNew();
            var result = await session.NavigateAsync(url).ConfigureAwait(false);
            await session.WhenLoadedAsync().ConfigureAwait(false);
            if (result.IsOk && upgrade)
            {
                result = await session.NavigateAsync("javascript:void 0").ConfigureAwait(false);
                await session.AdvanceAsync().ConfigureAwait(false);
            }

            clock.Stop();
            if (!result.IsOk)
            {
                Console.WriteLine($"{name}: {result.Error.Message}");
                return;
            }

            if (measuring)
            {
                times.Add(clock.Elapsed.TotalMilliseconds);
            }
        }

        times.Sort();
        sessions.Sort();
        allocated.Sort();
        var created = sessions.Count == 0 ? "no script session" : string.Create(CultureInfo.InvariantCulture,
            $"script session median {sessions[sessions.Count / 2]:F2} ms, p10 {sessions[sessions.Count / 10]:F2} ms, {allocated[allocated.Count / 2] / 1024} KB allocated, in {sessions.Count} opens");
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{name}: median {times[times.Count / 2]:F2} ms, p10 {times[times.Count / 10]:F2} ms, p90 {times[times.Count * 9 / 10]:F2} ms over {opens} opens; {created}"));
    }
}
