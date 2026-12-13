// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Modal dialogs and popovers in the top layer: their place, their backdrop, their paint order and what
/// a pointer reaches.</summary>
[TestClass]
[Spec("css-position-4", "https://drafts.csswg.org/css-position-4/#top-layer", "3")]
public sealed class PageSessionTopLayerTests
{
    private static readonly (byte, byte, byte, byte) Green = (0, 128, 0, 255);
    private static readonly (byte, byte, byte, byte) Blue = (0, 0, 255, 255);

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#flow-content-3", "15.3.3")]
    public async Task A_modal_dialog_is_centred_above_everything_with_a_backdrop_that_takes_the_pointer()
    {
        using var files = new Pages();
        var url = files.Write("modal.html", """
            <title></title>
            <style>
              body { margin: 0; background: rgb(0, 0, 255) }
              #clip { position: relative; width: 30px; height: 30px; overflow: hidden; transform: translateX(5px) }
              #over { position: absolute; z-index: 999; left: 0; top: 0; width: 200px; height: 200px; background: rgb(0, 0, 255) }
              dialog { padding: 0; border: 0; background: rgb(0, 128, 0) }
              dialog::backdrop { background: rgb(255, 0, 0) }
            </style>
            <div id=over></div>
            <div id=clip><dialog id=d><div style="width:60px;height:40px"></div></dialog></div>
            <script>
            d.showModal();
            const r = d.getBoundingClientRect();
            document.title = [r.x, r.y, r.width, r.height].join(',');
            document.addEventListener('click', e => { document.title += ' click:' + e.target.id; });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        var loaded = await session.NavigateLoadedAsync(url);

        loaded.IsOk.Should().BeTrue();
        loaded.Value.Title.Should().Be("70,30,60,40");
        using (var frame = await session.ExportFrameAsync(CancellationToken.None))
        {
            frame.GetPixel(100, 50).Should().Be(Green);
            frame.GetPixel(5, 5).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
        }

        await session.ClickAsync(5, 5);
        (await session.AdvanceAsync()).Title.Should().EndWith(" click:d");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/popover.html#the-popover-attribute", "6.12")]
    public async Task Top_layer_elements_paint_in_the_order_they_entered_it()
    {
        using var files = new Pages();
        var url = files.Write("order.html", """
            <style>
              body { margin: 0 }
              [popover], dialog { padding: 0; border: 0; width: 40px; height: 40px }
              dialog::backdrop { background: transparent }
              #p { background: rgb(0, 0, 255) }
              #d { background: rgb(0, 128, 0) }
            </style>
            <dialog id=d></dialog><div id=p popover=manual></div>
            <script>
            p.showPopover();
            d.showModal();
            document.addEventListener('keydown', () => { p.hidePopover(); p.showPopover(); });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 100), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        using (var dialogOnTop = await session.ExportFrameAsync(CancellationToken.None))
        {
            dialogOnTop.GetPixel(50, 50).Should().Be(Green);
        }

        await session.PressKeyAsync("x");
        using var popoverOnTop = await session.ExportFrameAsync(CancellationToken.None);
        popoverOnTop.GetPixel(50, 50).Should().Be(Blue);
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-top-layer-" + Guid.NewGuid());

        public Pages() => System.IO.Directory.CreateDirectory(Directory);

        public string Write(string name, string html)
        {
            var path = Path.Combine(Directory, name);
            File.WriteAllText(path, "<!doctype html><html><body>" + html + "</body></html>");
            return new Uri(path).AbsoluteUri;
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
