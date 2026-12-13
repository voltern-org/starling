// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using System.Globalization;
using Starling.Engine;

namespace Starling.PageLoadBench;

/// <summary>
/// Opens the text-heavy snapshot pages from <c>file:</c> URLs and prints the time and allocation from the
/// start of navigation to the first rendered frame. Pass 0 is the first open in the process; the warm
/// figure is the median of the later passes, each a fresh <see cref="PageSession"/>.
/// Usage: <c>firstpaint [page] [passes]</c>, run from inside the repository.
/// </summary>
internal static class FirstPaintBench
{
    private static readonly (string Name, string[] Path)[] Pages =
    [
        ("github", ["testdata", "sites", "github", "index.html"]),
        ("xcom-nasa", ["testdata", "sites", "xcom-nasa", "index.html"]),
        ("nginx", ["testdata", "snapshots", "nginx.org", "index.html"]),
        ("words", ["testdata", "sites", "words", "index.html"]),
    ];

    public static async Task RunAsync(string? only, int passes)
    {
        var root = RepoRoot();
        foreach (var (name, parts) in Pages)
        {
            if (only is null || only == name)
            {
                await MeasureAsync(name, new Uri(Path.Combine([root, .. parts])).AbsoluteUri, passes).ConfigureAwait(false);
            }
        }
    }

    private static async Task MeasureAsync(string name, string url, int passes)
    {
        var times = new List<double>();
        var bytes = new List<long>();
        for (var pass = 0; pass < passes; pass++)
        {
            GC.Collect();
            var allocated = GC.GetTotalAllocatedBytes(precise: true);
            var clock = Stopwatch.StartNew();
            await using var session = new PageSession(new RenderOptions(new ViewportSize(1024, 768)));
            var result = await session.NavigateAsync(url).ConfigureAwait(false);
            if (!result.IsOk)
            {
                Console.WriteLine($"{name}: {result.Error.Message}");
                return;
            }

            (await session.BitmapOutput.AcquireAsync(CancellationToken.None).ConfigureAwait(false)).Dispose();
            clock.Stop();
            times.Add(clock.Elapsed.TotalMilliseconds);
            bytes.Add(GC.GetTotalAllocatedBytes(precise: true) - allocated);
        }

        var warm = times.Skip(1).Order().ToList();
        var warmBytes = bytes.Skip(1).Order().ToList();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{name} cold: {times[0]:F1} ms and {bytes[0] / 1048576d:F1} MB"));
        if (warm.Count > 0)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{name} warm: median {warm[warm.Count / 2]:F1} ms (min {warm[0]:F1}, max {warm[^1]:F1}) and {warmBytes[warmBytes.Count / 2] / 1048576d:F1} MB over {warm.Count} passes"));
        }
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(Environment.CurrentDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Starling.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Run firstpaint from inside the repository.");
    }
}
