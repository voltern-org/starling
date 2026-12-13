// SPDX-License-Identifier: Apache-2.0
using System.Text;
using BenchmarkDotNet.Attributes;
using Starling.Engine;

namespace Starling.Bench;

// One full PageSession animation frame, from the clock advance to the bitmap.
//   * Transforms — 1,000 boxes each animate transform.
//   * OneOnStaticPage — one small box animates transform on a page of 2,000
//     static paragraphs.
//   * Widths — 100 blocks each animate width, which lays them out again.
[MemoryDiagnoser]
public class AnimationFrameRasterBench
{
    public enum Case { Transforms, OneOnStaticPage, Widths }

    [Params(Case.Transforms, Case.OneOnStaticPage, Case.Widths)]
    public Case Shape;

    private const long FrameMs = 16;

    private string _directory = null!;
    private PageSession _session = null!;
    private readonly ManualPageClock _clock = new();

    [GlobalSetup]
    public void Setup()
    {
        var html = new StringBuilder("<style>@keyframes spin { to { transform: rotate(360deg) } } body { margin: 0 } ");
        if (Shape == Case.Transforms)
        {
            html.Append("div { width: 10px; height: 10px; display: inline-block; background: #08f; animation: spin 1s linear infinite }</style>");
            for (var i = 0; i < 1000; i++)
            {
                html.Append("<div></div>");
            }
        }
        else if (Shape == Case.Widths)
        {
            html.Append("@keyframes grow { from { width: 10px } to { width: 600px } } div { height: 4px; margin: 1px; background: #08f; animation: grow 1s linear infinite }</style>");
            for (var i = 0; i < 100; i++)
            {
                html.Append("<div></div>");
            }
        }
        else
        {
            html.Append("#spin { width: 20px; height: 20px; background: #08f; animation: spin 1s linear infinite } p { margin: 2px; font: 14px sans-serif; border-bottom: 1px solid #ccc }</style><div id=spin></div>");
            for (var i = 0; i < 2000; i++)
            {
                html.Append("<p>Paragraph ").Append(i).Append(" of static text that does not change between frames.</p>");
            }
        }

        _directory = Path.Combine(Path.GetTempPath(), "starling-frame-bench-" + Guid.NewGuid());
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "page.html");
        File.WriteAllText(path, html.ToString());
        _session = new PageSession(_clock, new RenderOptions(new ViewportSize(1024, 768), 16));
        if (!_session.NavigateAsync(new Uri(path).AbsoluteUri).GetAwaiter().GetResult().IsOk)
        {
            throw new InvalidOperationException("The bench page did not load.");
        }

        _session.WhenLoadedAsync().GetAwaiter().GetResult();
        _clock.ElapsedMs = 0;
        Frame();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Directory.Delete(_directory, recursive: true);
    }

    [Benchmark]
    public int Frame()
    {
        _clock.ElapsedMs += FrameMs;
        _session.AdvanceAsync().GetAwaiter().GetResult();
        using var bitmap = _session.BitmapOutput.AcquireAsync(CancellationToken.None).GetAwaiter().GetResult();
        return bitmap.View.Width;
    }
}
