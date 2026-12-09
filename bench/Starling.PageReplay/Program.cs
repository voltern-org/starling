// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Net;
using System.Text.Json;
using Starling.Net;

namespace Starling.PageReplay;

/// <summary>
/// Records the HTTP responses of one live page load into a snapshot folder, and loads the page again from the
/// folder with no network request. Commands: <c>record</c>, <c>replay</c>, <c>fill</c> and <c>verify</c>.
/// See bench/README.md.
/// </summary>
internal static class Program
{
    private const string Usage = """
        Usage:
          record <snapshot> --out <dir> [--url <url>] [--seconds 90] [--viewport 1280x720] [--watch l,t,r,b] [--shots s,s,...]
          replay <snapshot> --out <dir> [--mode frames|session|engine] [--clock wall|fixed] [--step-ms 16]
                 [--page-seconds 60] [--max-wall-seconds 600] [--watch l,t,r,b] [--shots s,s,...] [--label <name>] [--csv <file>]
          fill   <snapshot> <unrecorded.json>...
          verify <snapshot>
        """;

    public static async Task<int> Main(string[] args)
    {
        var positional = new List<string>();
        var named = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
            {
                positional.Add(args[i]);
            }
            else if (i + 1 < args.Length)
            {
                named[args[i][2..]] = args[++i];
            }
            else
            {
                Console.Error.WriteLine($"{args[i]} needs a value.");
                return 2;
            }
        }

        if (positional.Count < 2)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        var snapshot = Path.GetFullPath(positional[1]);
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, pressed) =>
        {
            pressed.Cancel = true;
            stop.Cancel();
        };

        switch (positional[0])
        {
            case "record":
                return await RecordAsync(snapshot, named, stop.Token).ConfigureAwait(false);
            case "replay":
                return await ReplayAsync(snapshot, named, stop.Token).ConfigureAwait(false);
            case "fill":
                return await FillAsync(snapshot, positional.Skip(2), stop.Token).ConfigureAwait(false);
            case "verify":
                return Verify(snapshot);
            default:
                Console.Error.WriteLine(Usage);
                return 2;
        }
    }

    private static async Task<int> RecordAsync(string directory, Dictionary<string, string> named, CancellationToken ct)
    {
        if (Snapshot.Exists(directory))
        {
            Console.Error.WriteLine($"{directory} already holds a snapshot. Record into a new folder.");
            return 2;
        }

        var viewport = named.GetValueOrDefault("viewport", "1280x720").Split('x');
        var settings = new CaptureSettings
        {
            ViewportWidth = int.Parse(viewport[0], CultureInfo.InvariantCulture),
            ViewportHeight = int.Parse(viewport[1], CultureInfo.InvariantCulture),
            DeviceScaleFactor = 1,
            UserAgent = StarlingHttpClientOptions.DefaultUserAgent,
            Languages = StarlingHttpClientOptions.DefaultLanguages,
            ColorScheme = nameof(Css.Media.ColorScheme.Light),
        };
        var seconds = double.Parse(named.GetValueOrDefault("seconds", "90"), CultureInfo.InvariantCulture);
        var options = new RunOptions
        {
            Url = named.GetValueOrDefault("url", "https://github.com/"),
            Mode = RunMode.Frames,
            Clock = FrameClock.Wall,
            StepMs = 0,
            PageSeconds = seconds,
            MaxWallSeconds = seconds + 600,
            Watch = WatchRect(named),
            ShotSeconds = Shots(named),
            OutputDirectory = OutputDirectory(named),
            Label = "record",
            Settings = settings,
        };

        Directory.CreateDirectory(directory);
        var capturedAt = DateTimeOffset.UtcNow;
        using var network = new NetworkWatch();
        var clock = new PageClock();
        var log = new RequestLog(clock);
        using var transport = new RecordingTransport(directory, log);
        RunSummary summary;
        try
        {
            summary = await new PageRun(options, transport, log, clock, network).RunAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            // A run that fails part way still keeps the responses it got, so the live load is not wasted.
            var recorded = transport.Recorded();
            Snapshot.WriteManifest(directory, new SnapshotManifest
            {
                FormatVersion = SnapshotManifest.CurrentFormatVersion,
                Url = options.Url,
                CapturedAt = capturedAt,
                RecordSeconds = clock.NowMs / 1000d,
                Settings = settings,
                Responses = recorded.Responses,
                LocalAnswers = recorded.LocalAnswers,
                FailedRequests = recorded.Failed,
            });
        }

        var (responses, localAnswers, failed) = transport.Recorded();
        WriteSummary(summary, options.OutputDirectory, csv: null);

        Console.WriteLine($"Recorded {responses.Count} responses, {responses.Sum(static response => response.ByteLength)} decoded bytes, into {directory}.");
        Console.WriteLine($"Answered {localAnswers.Count} requests locally. {failed.Count} requests got no response.");
        foreach (var bucket in responses.GroupBy(static response => (response.PageTimeMs ?? 0) / 10_000).OrderBy(static bucket => bucket.Key))
        {
            Console.WriteLine($"  page time {bucket.Key * 10,3}-{(bucket.Key + 1) * 10,3} s: {bucket.Count()} responses");
        }

        PrintSummary(summary);
        return 0;
    }

    private static async Task<int> ReplayAsync(string directory, Dictionary<string, string> named, CancellationToken ct)
    {
        var snapshot = Snapshot.Load(directory);
        var manifest = snapshot.Manifest;
        if (manifest.Settings.UserAgent != StarlingHttpClientOptions.DefaultUserAgent)
        {
            Console.Error.WriteLine("Warning: the engine's user agent differs from the recorded one.");
        }

        var mode = Enum.Parse<RunMode>(named.GetValueOrDefault("mode", "frames"), ignoreCase: true);
        var options = new RunOptions
        {
            Url = manifest.Url,
            Mode = mode,
            Clock = Enum.Parse<FrameClock>(named.GetValueOrDefault("clock", "wall"), ignoreCase: true),
            StepMs = int.Parse(named.GetValueOrDefault("step-ms", "16"), CultureInfo.InvariantCulture),
            PageSeconds = double.Parse(named.GetValueOrDefault("page-seconds", "60"), CultureInfo.InvariantCulture),
            MaxWallSeconds = double.Parse(named.GetValueOrDefault("max-wall-seconds", "600"), CultureInfo.InvariantCulture),
            Watch = WatchRect(named),
            ShotSeconds = Shots(named),
            OutputDirectory = OutputDirectory(named),
            Label = named.GetValueOrDefault("label", mode.ToString().ToLowerInvariant()),
            Settings = manifest.Settings,
        };
        if (options.Mode == RunMode.Unknown || options.Clock == FrameClock.Unknown || options.StepMs <= 0)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        using var network = new NetworkWatch();
        var clock = new PageClock();
        var log = new RequestLog(clock);
        using var transport = new ReplayTransport(snapshot, log);
        var summary = await new PageRun(options, transport, log, clock, network).RunAsync(ct).ConfigureAwait(false);
        WriteSummary(summary, options.OutputDirectory, named.GetValueOrDefault("csv"));
        PrintSummary(summary);
        foreach (var lookup in network.DnsLookups)
        {
            Console.WriteLine($"DNS lookup: {lookup}");
        }

        foreach (var connect in network.SocketConnects)
        {
            Console.WriteLine($"Socket connect: {connect}");
        }

        foreach (var missing in log.Unrecorded())
        {
            Console.WriteLine($"Unrecorded: {missing.Method} {missing.Url}");
        }

        // A replay that touched the network, or that the snapshot could not answer, is not the recorded load.
        return summary.DnsLookups + summary.SocketConnects + summary.Unrecorded == 0 ? 0 : 1;
    }

    private static async Task<int> FillAsync(string directory, IEnumerable<string> files, CancellationToken ct)
    {
        var manifest = Snapshot.ReadManifest(directory);
        var held = manifest.Responses.Select(static response => (response.Method, response.Url, response.RequestOrigin)).ToHashSet();
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
        };
        using var client = new HttpClient(handler);
        var added = 0;
        foreach (var file in files)
        {
            List<UnrecordedRequest> wanted;
            using (var stream = File.OpenRead(file))
            {
                wanted = JsonSerializer.Deserialize(stream, ReplayJson.Default.ListUnrecordedRequest) ?? [];
            }

            foreach (var request in wanted)
            {
                if (request.Method is not ("GET" or "HEAD") || !held.Add((request.Method, request.Url, request.Origin)))
                {
                    continue;
                }

                using var message = new HttpRequestMessage(new HttpMethod(request.Method), request.Url)
                {
                    Version = HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                };
                message.Headers.TryAddWithoutValidation("User-Agent", manifest.Settings.UserAgent);
                message.Headers.TryAddWithoutValidation("Accept-Language", string.Join(",", manifest.Settings.Languages));
                AddHeader(message, "Accept", request.Accept);
                AddHeader(message, "Origin", request.Origin);
                AddHeader(message, "Referer", request.Referer);
                using var response = await client.SendAsync(message, ct).ConfigureAwait(false);
                var body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                manifest.Responses.Add(new RecordedResponse
                {
                    Sequence = manifest.Responses.Count + 1,
                    Source = ResponseSource.Fill,
                    PageTimeMs = null,
                    Method = request.Method,
                    Url = request.Url,
                    RequestOrigin = request.Origin,
                    Status = (int)response.StatusCode,
                    ReasonPhrase = response.ReasonPhrase ?? "",
                    HttpVersion = response.Version.ToString(),
                    ContentType = response.Content.Headers.ContentType?.ToString(),
                    ByteLength = body.LongLength,
                    Sha256 = Snapshot.WriteBody(directory, body),
                    Headers = RecordingTransport.Lines(response.Headers.NonValidated),
                    ContentHeaders = RecordingTransport.Lines(response.Content.Headers.NonValidated),
                });
                added++;
                Console.WriteLine($"{(int)response.StatusCode} {body.Length,9} {request.Method} {request.Url}");
            }
        }

        Snapshot.WriteManifest(directory, manifest);
        Console.WriteLine($"Added {added} responses to {directory}.");
        return 0;
    }

    private static int Verify(string directory)
    {
        var manifest = Snapshot.ReadManifest(directory);
        var bodies = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var problems = Snapshot.Verify(directory, manifest, bodies);
        Console.WriteLine($"Snapshot of {manifest.Url}, captured {manifest.CapturedAt:O}, {manifest.RecordSeconds:F1} s of page time.");
        Console.WriteLine($"{manifest.Responses.Count} responses, {manifest.Responses.Sum(static response => response.ByteLength)} decoded bytes.");
        Console.WriteLine($"{bodies.Count} distinct bodies, {bodies.Values.Sum(static body => body.LongLength)} bytes, match their length and SHA-256.");
        Console.WriteLine($"{manifest.LocalAnswers.Count} requests were answered locally. {manifest.FailedRequests.Count} got no response.");
        foreach (var host in manifest.Responses.GroupBy(static response => new Uri(response.Url).Host).OrderBy(static host => host.Key, StringComparer.Ordinal))
        {
            Console.WriteLine($"  {host.Count(),4} responses from {host.Key}");
        }

        foreach (var url in manifest.Responses.GroupBy(static response => RecordedMessages.Key(response.Method, response.Url)))
        {
            var differing = url.Select(static response => (response.Status, response.Sha256, AllowOrigin(response))).Distinct().Count();
            if (differing > 1)
            {
                Console.WriteLine($"  {differing} different responses for {url.Key}");
            }
        }

        foreach (var problem in problems)
        {
            Console.Error.WriteLine($"MISMATCH: {problem}");
        }

        return problems.Count == 0 ? 0 : 1;
    }

    private static string? AllowOrigin(RecordedResponse response)
        => response.Headers.Find(static header => header.Name.Equals("Access-Control-Allow-Origin", StringComparison.OrdinalIgnoreCase))?.Value;

    private static void AddHeader(HttpRequestMessage message, string name, string? value)
    {
        if (value is not null)
        {
            message.Headers.TryAddWithoutValidation(name, value);
        }
    }

    private static string OutputDirectory(Dictionary<string, string> named)
        => Path.GetFullPath(named.TryGetValue("out", out var output) ? output : throw new ArgumentException("--out <dir> is required."));

    private static PixelRect? WatchRect(Dictionary<string, string> named)
    {
        if (!named.TryGetValue("watch", out var text))
        {
            return null;
        }

        var sides = text.Split(',').Select(static side => int.Parse(side, CultureInfo.InvariantCulture)).ToArray();
        return sides.Length == 4 ? new PixelRect(sides[0], sides[1], sides[2], sides[3]) : throw new ArgumentException("--watch takes left,top,right,bottom.");
    }

    private static double[] Shots(Dictionary<string, string> named)
        => named.TryGetValue("shots", out var text)
            ? [.. text.Split(',').Select(static mark => double.Parse(mark, CultureInfo.InvariantCulture)).Order()]
            : [];

    private static void WriteSummary(RunSummary summary, string directory, string? csv)
    {
        using (var stream = File.Create(Path.Combine(directory, "summary.json")))
        {
            JsonSerializer.Serialize(stream, summary, ReplayJson.Default.RunSummary);
        }

        if (csv is null)
        {
            return;
        }

        (string Name, string Value)[] columns =
        [
            ("label", summary.Label),
            ("mode", summary.Mode.ToString()),
            ("clock", summary.Clock.ToString()),
            ("stepMs", Number(summary.StepMs)),
            ("firstLayoutWallMs", Number(summary.FirstLayoutWallMs)),
            ("loadedWallMs", Number(summary.Loaded?.WallMs)),
            ("loadedPageMs", Number(summary.Loaded?.PageMs)),
            ("watchAnyPageMs", Number(summary.WatchAny?.PageMs)),
            ("watchAnyWallMs", Number(summary.WatchAny?.WallMs)),
            ("watchPaintedPageMs", Number(summary.WatchPainted?.PageMs)),
            ("watchPaintedWallMs", Number(summary.WatchPainted?.WallMs)),
            ("watchPaintedCpuMs", Number(summary.WatchPainted?.CpuMs)),
            ("finalWatchFraction", Number(summary.FinalWatchFraction)),
            ("prelayoutForJsCount", Number(summary.PrelayoutForJs.Count)),
            ("prelayoutForJsMs", Number(summary.PrelayoutForJs.TotalMs)),
            ("layoutFrameCount", Number(summary.LayoutFrame.Count)),
            ("layoutFrameMs", Number(summary.LayoutFrame.TotalMs)),
            ("parseFragmentCount", Number(summary.ParseFragment.Count)),
            ("layoutFrameCountToPainted", Number(summary.LayoutFrameToPainted?.Count)),
            ("layoutFrameMsToPainted", Number(summary.LayoutFrameToPainted?.TotalMs)),
            ("framesAfterPainted", Number(summary.FramesAfterPainted)),
            ("meanAdvanceAfterPaintedMs", Number(summary.MeanAdvanceAfterPaintedMs)),
            ("longestAdvanceMs", Number(summary.LongestAdvanceMs)),
            ("longestAdvanceFrame", Number(summary.LongestAdvanceFrame)),
            ("frames", Number(summary.Frames)),
            ("renderedFrames", Number(summary.RenderedFrames)),
            ("endPageMs", Number(summary.EndPageMs)),
            ("wallMs", Number(summary.WallMs)),
            ("cpuMs", Number(summary.CpuMs)),
            ("requests", Number(summary.Requests)),
            ("uniqueUrls", Number(summary.UniqueUrls)),
            ("unrecorded", Number(summary.Unrecorded)),
            ("localAnswers", Number(summary.LocalAnswers)),
            ("dnsLookups", Number(summary.DnsLookups)),
            ("socketConnects", Number(summary.SocketConnects)),
            ("fetchWaitTimeouts", Number(summary.FetchWaitTimeouts)),
        ];
        var path = Path.GetFullPath(csv);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
        {
            File.WriteAllText(path, string.Join(',', columns.Select(static column => column.Name)) + "\n");
        }

        File.AppendAllText(path, string.Join(',', columns.Select(static column => column.Value)) + "\n");
    }

    private static string Number(double? value) => value?.ToString("0.###", CultureInfo.InvariantCulture) ?? "";

    private static void PrintSummary(RunSummary summary)
    {
        Console.WriteLine($"{summary.Label}: mode {summary.Mode}, clock {summary.Clock}, {summary.Frames} frames, {summary.RenderedFrames} rendered, page time {summary.EndPageMs} ms.");
        Console.WriteLine($"  first layout {summary.FirstLayoutWallMs:F0} ms; loaded {Point(summary.Loaded)}; wall {summary.WallMs:F0} ms; CPU {summary.CpuMs:F0} ms.");
        Console.WriteLine($"  watched region: first pixel {Point(summary.WatchAny)}; painted {Point(summary.WatchPainted)}; final share {summary.FinalWatchFraction:P1}.");
        Console.WriteLine($"  longest AdvanceAsync {summary.LongestAdvanceMs:F0} ms at frame {summary.LongestAdvanceFrame}; {summary.FramesAfterPainted} frames after painted, mean {summary.MeanAdvanceAfterPaintedMs?.ToString("F0", CultureInfo.InvariantCulture) ?? "none"} ms.");
        Console.WriteLine($"  spans: {Total(summary.PrelayoutForJs)}; {Total(summary.LayoutFrame)}; {Total(summary.ParseFragment)}; {summary.SpanCount} in all.");
        if (summary.LayoutFrameToPainted is { } toPainted)
        {
            Console.WriteLine($"  spans before the region was painted: {Total(toPainted)}.");
        }

        foreach (var trigger in summary.PrelayoutTriggers.Take(12))
        {
            Console.WriteLine($"    prelayout trigger {trigger.Name}: {trigger.Count} spans, {trigger.TotalMs:F0} ms");
        }

        Console.WriteLine($"  requests: {summary.Requests} ({summary.UniqueUrls} distinct), replayed {summary.Replayed}, forwarded {summary.Forwarded}, local {summary.LocalAnswers}, unrecorded {summary.Unrecorded}, failed {summary.Failed}.");
        Console.WriteLine($"  network: {summary.DnsLookups} DNS lookups, {summary.SocketConnects} socket connects, {summary.FetchWaitTimeouts} fetch-wait timeouts.");
        foreach (var (host, count) in summary.Hosts)
        {
            Console.WriteLine($"    {count,4} requests to {host}");
        }
    }

    private static string Point(Milestone? milestone)
        => milestone is null ? "never" : string.Create(CultureInfo.InvariantCulture, $"at wall {milestone.WallMs:F0} ms, page {milestone.PageMs} ms, frame {milestone.Frame}");

    private static string Total(SpanTotal total) => string.Create(CultureInfo.InvariantCulture, $"{total.Name} {total.Count} / {total.TotalMs:F0} ms");
}
