// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Starling.Common.Image;
using Starling.Css.Media;
using Starling.Dom;
using Starling.Engine;
using Starling.Net;
using Starling.Net.Http.Cookies;
using Starling.Paint;

namespace Starling.PageReplay;

internal enum RunMode
{
    Unknown = 0,

    /// <summary><c>NavigateAsync</c>, then <c>WhenLoadedAsync</c>, then frames.</summary>
    Session,

    /// <summary><c>NavigateAsync</c>, then frames, as a host with a frame loop loads a page.</summary>
    Frames,

    /// <summary>One <c>StarlingEngine.LayoutPageAsync</c> call with a first-paint callback.</summary>
    Engine,
}

internal enum FrameClock
{
    Unknown = 0,

    /// <summary>Each frame moves the page time by one fixed step, and waits for the fetches in flight. The
    /// page gets the same number of frames whatever the speed of the engine or the machine.</summary>
    Fixed,

    /// <summary>The page time is the wall-clock time since the first frame, with a frame about every 16 ms,
    /// as a host drives a page. The session runs the page's work between frames on its own threads, so a frame's
    /// time does not include that work.</summary>
    Wall,
}

/// <summary>A rectangle in frame pixels. <see cref="Right"/> and <see cref="Bottom"/> are exclusive.</summary>
internal readonly record struct PixelRect(int Left, int Top, int Right, int Bottom);

internal sealed record RunOptions
{
    public required string Url { get; init; }

    public required RunMode Mode { get; init; }

    public required FrameClock Clock { get; init; }

    public required int StepMs { get; init; }

    /// <summary>The page time at which the frames stop.</summary>
    public required double PageSeconds { get; init; }

    /// <summary>The wall-clock time at which the frames stop, if the page time has not ended them.</summary>
    public required double MaxWallSeconds { get; init; }

    /// <summary>The region whose first paint the run reports, or null to report none.</summary>
    public required PixelRect? Watch { get; init; }

    /// <summary>The page times, in seconds, at which the run saves a frame.</summary>
    public required IReadOnlyList<double> ShotSeconds { get; init; }

    public required string OutputDirectory { get; init; }

    public required string Label { get; init; }

    public required CaptureSettings Settings { get; init; }
}

/// <summary>A point in a run. <see cref="Frame"/> and <see cref="PageMs"/> are 0 before the first frame.</summary>
internal sealed record Milestone(int Frame, long PageMs, double WallMs, double CpuMs);

internal sealed record RunSummary
{
    public required string Label { get; init; }

    public required RunMode Mode { get; init; }

    public required FrameClock Clock { get; init; }

    public required int StepMs { get; init; }

    public required string Url { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>Wall time from the start of the run to the first layout: the return of the navigation, or the
    /// first-paint callback in engine mode.</summary>
    public required double FirstLayoutWallMs { get; init; }

    /// <summary>When the load ended: the return of <c>WhenLoadedAsync</c> or <c>LayoutPageAsync</c>, or the
    /// first frame after which <c>PageState.Loading</c> was false. Null when the run ended first.</summary>
    public required Milestone? Loaded { get; init; }

    /// <summary>The first frame with a pixel in the watched region that is not white.</summary>
    public required Milestone? WatchAny { get; init; }

    /// <summary>The first frame with <see cref="PageRun.PaintedFraction"/> of the watched region not white.</summary>
    public required Milestone? WatchPainted { get; init; }

    /// <summary>The share of the watched region that is not white in the last frame.</summary>
    public required double FinalWatchFraction { get; init; }

    public required SpanTotal PrelayoutForJs { get; init; }

    public required SpanTotal LayoutFrame { get; init; }

    public required SpanTotal ParseFragment { get; init; }

    /// <summary>The <c>paint.layout.frame</c> spans that ended before the watched region was painted. Null
    /// when it never was.</summary>
    public required SpanTotal? LayoutFrameToPainted { get; init; }

    /// <summary>The number of frames after the one that painted the watched region.</summary>
    public required int FramesAfterPainted { get; init; }

    /// <summary>The mean <c>AdvanceAsync</c> time of those frames, which is the cost of one frame of the
    /// page once it has started. Null when there is no such frame.</summary>
    public required double? MeanAdvanceAfterPaintedMs { get; init; }

    /// <summary>The <c>engine.prelayout_for_js</c> spans by the script read that forced each layout.</summary>
    public required List<SpanTotal> PrelayoutTriggers { get; init; }

    public required int SpanCount { get; init; }

    public required double LongestAdvanceMs { get; init; }

    public required int LongestAdvanceFrame { get; init; }

    public required int Frames { get; init; }

    public required int RenderedFrames { get; init; }

    public required long EndPageMs { get; init; }

    public required double WallMs { get; init; }

    /// <summary>Processor time of the whole process, all threads, from the start of the run to its end.</summary>
    public required double CpuMs { get; init; }

    public required int Requests { get; init; }

    public required int UniqueUrls { get; init; }

    public required int Replayed { get; init; }

    public required int Forwarded { get; init; }

    public required int LocalAnswers { get; init; }

    public required int Unrecorded { get; init; }

    public required int Failed { get; init; }

    public required SortedDictionary<string, int> Hosts { get; init; }

    public required int DnsLookups { get; init; }

    public required int SocketConnects { get; init; }

    /// <summary>The frames whose wait for the fetches in flight ran out of time.</summary>
    public required int FetchWaitTimeouts { get; init; }
}

/// <summary>Loads one page through a transport, drives its frames and writes what it measured.</summary>
internal sealed class PageRun(RunOptions options, HttpMessageHandler transport, RequestLog log, PageClock clock, NetworkWatch network)
{
    /// <summary>The share of the watched region that must differ from white before the run calls it painted.
    /// A loading indicator covers less.</summary>
    public const double PaintedFraction = 0.05;

    private const int WallFrameMs = 16;
    private static readonly TimeSpan FetchWait = TimeSpan.FromSeconds(10);

    private readonly Stopwatch _wall = new();
    private readonly List<string> _frameRows = ["frame,pageMs,wallMs,advanceMs,fetchWaitMs,renderMs,loading,watchFraction"];
    private readonly List<double> _advanceMs = [];
    private TimeSpan _cpuStart;
    private Milestone? _loaded;
    private Milestone? _watchAny;
    private Milestone? _watchPainted;
    private double _watchFraction;
    private double _longestAdvanceMs;
    private int _longestAdvanceFrame;
    private int _frames;
    private int _renderedFrames;
    private long _pageMs;
    private int _fetchWaitTimeouts;

    public async Task<RunSummary> RunAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(options.OutputDirectory);
        using var spans = new SpanCapture();
        var startedAt = DateTimeOffset.UtcNow;
        _cpuStart = Environment.CpuUsage.TotalTime;
        _wall.Start();

        var firstLayoutMs = options.Mode == RunMode.Engine
            ? await RunEngineAsync(ct).ConfigureAwait(false)
            : await RunSessionAsync(ct).ConfigureAwait(false);

        var wallMs = _wall.Elapsed.TotalMilliseconds;
        var cpuMs = (Environment.CpuUsage.TotalTime - _cpuStart).TotalMilliseconds;
        var requests = log.Requests();
        var hosts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var request in requests)
        {
            var host = Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) ? uri.Host : "(unparsed)";
            hosts[host] = hosts.GetValueOrDefault(host) + 1;
        }

        File.WriteAllLines(Path.Combine(options.OutputDirectory, "frames.csv"), _frameRows);
        WriteRequests(requests);
        var unrecorded = log.Unrecorded();
        if (unrecorded.Count > 0)
        {
            using var stream = File.Create(Path.Combine(options.OutputDirectory, "unrecorded.json"));
            System.Text.Json.JsonSerializer.Serialize(stream, unrecorded, ReplayJson.Default.ListUnrecordedRequest);
        }

        spans.WriteJsonLines(Path.Combine(options.OutputDirectory, "spans.jsonl"));
        return new RunSummary
        {
            Label = options.Label,
            Mode = options.Mode,
            Clock = options.Clock,
            StepMs = options.StepMs,
            Url = options.Url,
            StartedAt = startedAt,
            FirstLayoutWallMs = firstLayoutMs,
            Loaded = _loaded,
            WatchAny = _watchAny,
            WatchPainted = _watchPainted,
            FinalWatchFraction = _watchFraction,
            PrelayoutForJs = spans.Total("engine.prelayout_for_js", untilMs: null),
            LayoutFrame = spans.Total("paint.layout.frame", untilMs: null),
            ParseFragment = spans.Total("html.parse-fragment", untilMs: null),
            LayoutFrameToPainted = _watchPainted is null ? null : spans.Total("paint.layout.frame", _watchPainted.WallMs),
            FramesAfterPainted = AdvancesAfterPainted().Count,
            MeanAdvanceAfterPaintedMs = AdvancesAfterPainted() is { Count: > 0 } after ? after.Average() : null,
            PrelayoutTriggers = spans.TotalsByTrigger("engine.prelayout_for_js"),
            SpanCount = spans.Count,
            LongestAdvanceMs = _longestAdvanceMs,
            LongestAdvanceFrame = _longestAdvanceFrame,
            Frames = _frames,
            RenderedFrames = _renderedFrames,
            EndPageMs = _pageMs,
            WallMs = wallMs,
            CpuMs = cpuMs,
            Requests = requests.Count,
            UniqueUrls = requests.Select(static request => RecordedMessages.Key(request.Method, request.Url)).Distinct(StringComparer.Ordinal).Count(),
            Replayed = requests.Count(static request => request.Outcome == RequestOutcome.Replayed),
            Forwarded = requests.Count(static request => request.Outcome == RequestOutcome.Forwarded),
            LocalAnswers = requests.Count(static request => request.Outcome == RequestOutcome.LocalAnswer),
            Unrecorded = requests.Count(static request => request.Outcome == RequestOutcome.Unrecorded),
            Failed = requests.Count(static request => request.Outcome == RequestOutcome.Failed),
            Hosts = hosts,
            DnsLookups = network.DnsLookups.Count,
            SocketConnects = network.SocketConnects.Count,
            FetchWaitTimeouts = _fetchWaitTimeouts,
        };
    }

    private RenderOptions RenderOptions() => new(new ViewportSize(options.Settings.ViewportWidth, options.Settings.ViewportHeight))
    {
        DeviceScaleFactor = options.Settings.DeviceScaleFactor,
        Languages = options.Settings.Languages,
        PreferredColorScheme = Enum.Parse<ColorScheme>(options.Settings.ColorScheme),
        HttpTransport = transport,
    };

    private async Task<double> RunSessionAsync(CancellationToken ct)
    {
        var frameClock = options.Clock == FrameClock.Fixed ? new ManualPageClock() : null;
        await using var session = frameClock is null ? new PageSession(RenderOptions()) : new PageSession(frameClock, RenderOptions());
        var navigated = await session.NavigateAsync(options.Url, ct).ConfigureAwait(false);
        if (navigated.IsErr)
        {
            throw new InvalidOperationException($"The navigation to {options.Url} failed: {navigated.Error.Message}");
        }

        var firstLayoutMs = _wall.Elapsed.TotalMilliseconds;
        var sinceFirstFrame = Stopwatch.StartNew();
        var output = session.BitmapOutput;
        using (var first = await output.AcquireAsync(ct).ConfigureAwait(false))
        {
            await ObserveAsync(first, "first.png", ct).ConfigureAwait(false);
        }

        if (options.Mode == RunMode.Session)
        {
            await session.WhenLoadedAsync(ct).ConfigureAwait(false);
            _loaded = Mark();
            using var loaded = await output.AcquireAsync(ct).ConfigureAwait(false);
            await ObserveAsync(loaded, "loaded.png", ct).ConfigureAwait(false);
        }

        var pageBudgetMs = (long)(options.PageSeconds * 1000);
        var nextShot = 0;
        while (_pageMs < pageBudgetMs && _wall.Elapsed.TotalSeconds < options.MaxWallSeconds)
        {
            var frameStart = Stopwatch.GetTimestamp();
            _frames++;
            _pageMs = options.Clock == FrameClock.Fixed ? (long)_frames * options.StepMs : Math.Max(_pageMs, sinceFirstFrame.ElapsedMilliseconds);
            clock.NowMs = _pageMs;
            if (frameClock is not null)
            {
                frameClock.ElapsedMs = _pageMs;
            }

            var state = await session.AdvanceAsync(ct).ConfigureAwait(false);
            var advanceMs = Stopwatch.GetElapsedTime(frameStart).TotalMilliseconds;
            _advanceMs.Add(advanceMs);
            if (advanceMs > _longestAdvanceMs)
            {
                _longestAdvanceMs = advanceMs;
                _longestAdvanceFrame = _frames;
            }

            var fetchWaitMs = 0d;
            if (options.Clock == FrameClock.Fixed)
            {
                // A response read from memory still completes on another thread. Waiting here puts each
                // completion in the same frame in every run.
                var waitStart = Stopwatch.GetTimestamp();
                try
                {
                    await session.WaitForResourceFetchesAsync(ct).WaitAsync(FetchWait, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    _fetchWaitTimeouts++;
                }

                fetchWaitMs = Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds;
            }

            if (_loaded is null && !state.Loading)
            {
                _loaded = Mark();
            }

            var shotDue = nextShot < options.ShotSeconds.Count && _pageMs >= options.ShotSeconds[nextShot] * 1000;
            var renderMs = 0d;
            if (await output.NeedsRenderAsync(ct).ConfigureAwait(false))
            {
                var renderStart = Stopwatch.GetTimestamp();
                using var frame = await output.AcquireAsync(ct).ConfigureAwait(false);
                renderMs = Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds;
                var shot = shotDue ? ShotName(options.ShotSeconds[nextShot++]) : null;
                await ObserveAsync(frame, shot, ct).ConfigureAwait(false);
            }
            else if (shotDue)
            {
                using var frame = await session.CaptureAsync(ct).ConfigureAwait(false);
                Save(frame, ShotName(options.ShotSeconds[nextShot++]));
            }

            _frameRows.Add(string.Create(CultureInfo.InvariantCulture,
                $"{_frames},{_pageMs},{_wall.Elapsed.TotalMilliseconds:F1},{advanceMs:F2},{fetchWaitMs:F2},{renderMs:F2},{(state.Loading ? 1 : 0)},{_watchFraction:F5}"));

            if (options.Clock == FrameClock.Wall)
            {
                var remaining = WallFrameMs - (int)Stopwatch.GetElapsedTime(frameStart).TotalMilliseconds;
                if (remaining > 0)
                {
                    await Task.Delay(remaining, ct).ConfigureAwait(false);
                }
            }
        }

        using (var final = await session.CaptureAsync(ct).ConfigureAwait(false))
        {
            Save(final, "final.png");
        }

        var console = await session.GetConsoleAsync(ct).ConfigureAwait(false);
        File.WriteAllLines(Path.Combine(options.OutputDirectory, "console.txt"),
            console.Select(static entry => $"{entry.Timestamp:O} {entry.Level} {entry.Message.ReplaceLineEndings(" ")}"));
        return firstLayoutMs;
    }

    private async Task<double> RunEngineAsync(CancellationToken ct)
    {
        var http = new StarlingHttpClientOptions
        {
            CookieJar = new CookieJar(),
            BlobUrls = new BlobUrlStore(),
            Languages = options.Settings.Languages,
            Transport = transport,
        };
        var engine = new StarlingEngine(httpFactory: () => new StarlingHttpClient(http));
        double? firstLayoutMs = null;
        var result = await engine.LayoutPageAsync(options.Url, RenderOptions(), ct,
            onFirstPaint: _ => firstLayoutMs ??= _wall.Elapsed.TotalMilliseconds).ConfigureAwait(false);
        if (result.IsErr)
        {
            throw new InvalidOperationException($"The load of {options.Url} failed: {result.Error.Message}");
        }

        using var page = result.Value;
        _loaded = Mark();
        using var final = engine.RenderViewport(page, (float)options.Settings.DeviceScaleFactor, editing: null, ScrollbarMode.None);
        _renderedFrames++;
        SaveMilestones(final, Observe(new BitmapView(final.Width, final.Height, final.Rgba)));
        Save(final, "final.png");
        return firstLayoutMs ?? _loaded.WallMs;
    }

    // Frame n is at index n - 1, so the frames after the painted one start at its number.
    private List<double> AdvancesAfterPainted()
        => _watchPainted is null || _watchPainted.Frame >= _advanceMs.Count ? [] : _advanceMs[_watchPainted.Frame..];

    private Milestone Mark() => new(_frames, _pageMs, _wall.Elapsed.TotalMilliseconds, (Environment.CpuUsage.TotalTime - _cpuStart).TotalMilliseconds);

    private async ValueTask ObserveAsync(IFrameLease<BitmapView> frame, string? shot, CancellationToken ct)
    {
        _renderedFrames++;
        var milestones = Observe(frame.View);
        if (shot is null && !milestones.Any && !milestones.Painted)
        {
            return;
        }

        using var bitmap = await frame.ExportAsync(ct).ConfigureAwait(false);
        SaveMilestones(bitmap, milestones);
        if (shot is not null)
        {
            Save(bitmap, shot);
        }
    }

    private (bool Any, bool Painted) Observe(BitmapView frame)
    {
        if (options.Watch is not { } watch)
        {
            return default;
        }

        _watchFraction = NonWhiteFraction(frame, watch);
        var any = _watchAny is null && _watchFraction > 0;
        var painted = _watchPainted is null && _watchFraction >= PaintedFraction;
        if (any)
        {
            _watchAny = Mark();
        }

        if (painted)
        {
            _watchPainted = Mark();
        }

        return (any, painted);
    }

    private void SaveMilestones(RenderedBitmap frame, (bool Any, bool Painted) milestones)
    {
        if (milestones.Any)
        {
            Save(frame, "watch-any.png");
        }

        if (milestones.Painted)
        {
            Save(frame, "watch-painted.png");
        }
    }

    private void Save(RenderedBitmap frame, string name) => frame.SaveAsPng(Path.Combine(options.OutputDirectory, name));

    private static string ShotName(double seconds) => string.Create(CultureInfo.InvariantCulture, $"shot-{seconds:000.#}s.png");

    private static double NonWhiteFraction(BitmapView frame, PixelRect rect)
    {
        const byte White = 250;
        var left = Math.Clamp(rect.Left, 0, frame.Width);
        var right = Math.Clamp(rect.Right, left, frame.Width);
        var top = Math.Clamp(rect.Top, 0, frame.Height);
        var bottom = Math.Clamp(rect.Bottom, top, frame.Height);
        var total = (long)(right - left) * (bottom - top);
        if (total == 0)
        {
            return 0;
        }

        var pixels = frame.Rgba.Span;
        long nonWhite = 0;
        for (var y = top; y < bottom; y++)
        {
            var row = pixels.Slice((y * frame.Width + left) * 4, (right - left) * 4);
            for (var offset = 0; offset < row.Length; offset += 4)
            {
                if (row[offset] < White || row[offset + 1] < White || row[offset + 2] < White)
                {
                    nonWhite++;
                }
            }
        }

        return (double)nonWhite / total;
    }

    private void WriteRequests(List<LoggedRequest> requests)
    {
        var text = new StringBuilder("sequence,wallMs,pageMs,outcome,method,status,bytes,url\n");
        foreach (var request in requests)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"{request.Sequence},{request.WallMs},{request.PageMs},{request.Outcome},{request.Method},{request.Status},{request.Bytes},\"{request.Url.Replace("\"", "\"\"", StringComparison.Ordinal)}\"\n");
        }

        File.WriteAllText(Path.Combine(options.OutputDirectory, "requests.csv"), text.ToString());
    }
}
