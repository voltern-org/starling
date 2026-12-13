// SPDX-License-Identifier: Apache-2.0
using System.Text;
using BenchmarkDotNet.Attributes;
using Starling.Engine;

namespace Starling.Bench;

// A page session over one inline svg of 2,000 shapes: the first frame, a
// hover that restyles one shape, and a frame of one animated shape.
[MemoryDiagnoser]
public class InlineSvgBench
{
    private const int Columns = 50;
    private const int Rows = 40;

    private string _directory = null!;
    private string _url = null!;
    private PageSession _hover = null!;
    private PageSession _animated = null!;
    private bool _hovered;
    private long _frameMs;
    private readonly ManualPageClock _animatedClock = new();

    [GlobalSetup]
    public async Task Setup()
    {
        _directory = Path.Combine(Path.GetTempPath(), "starling-inline-svg-bench-" + Guid.NewGuid());
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "shapes.html");
        await File.WriteAllTextAsync(path, Page());
        _url = new Uri(path).AbsoluteUri;

        _hover = await Open();
        _animated = await Open(_animatedClock);
        _animatedClock.ElapsedMs = 0;
        await _animated.AdvanceAsync();
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _hover.DisposeAsync();
        await _animated.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    [Benchmark]
    public async Task<int> FirstPaint()
    {
        await using var session = await Open();
        using var frame = await session.BitmapOutput.AcquireAsync(CancellationToken.None);
        return frame.View.Width;
    }

    [Benchmark]
    public async Task<int> HoverOneShape()
    {
        _hovered = !_hovered;
        await _hover.MoveAsync(_hovered ? 5 : 1015, _hovered ? 5 : 815);
        using var frame = await _hover.BitmapOutput.AcquireAsync(CancellationToken.None);
        return frame.View.Width;
    }

    [Benchmark]
    public async Task<int> AnimateOneShape()
    {
        _frameMs += 16;
        _animatedClock.ElapsedMs = _frameMs;
        await _animated.AdvanceAsync();
        using var frame = await _animated.BitmapOutput.AcquireAsync(CancellationToken.None);
        return frame.View.Width;
    }

    private async Task<PageSession> Open(ManualPageClock? clock = null)
    {
        var options = new RenderOptions(new ViewportSize(1024, 820), 16);
        var session = clock is null ? new PageSession(options) : new PageSession(clock, options);
        if (!(await session.NavigateAsync(_url)).IsOk)
        {
            throw new InvalidOperationException("The bench page did not load.");
        }

        await session.WhenLoadedAsync();
        return session;
    }

    private static string Page()
    {
        var html = new StringBuilder("""
            <!doctype html><html><head><style>body{margin:0;height:820px}svg{display:block}
            rect{fill:#3a6}svg:hover #r0{fill:#e33}#r1{animation:k 1s linear infinite}
            @keyframes k{from{fill:#000}to{fill:#fff}}</style></head><body>
            <svg width="1000" height="800">
            """);
        for (var i = 0; i < Columns * Rows; i++)
        {
            html.Append($"<rect id=\"r{i}\" x=\"{i % Columns * 20}\" y=\"{i / Columns * 20}\" width=\"18\" height=\"18\"/>");
        }

        return html.Append("</svg></body></html>").ToString();
    }
}
