// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

[TestClass]
public sealed class PageSessionFrameTests
{
    private static readonly (byte, byte, byte, byte) Red = (255, 0, 0, 255);
    private static readonly (byte, byte, byte, byte) Blue = (0, 0, 255, 255);

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-window-devicepixelratio", "4")]
    public async Task Device_scale_paints_device_pixels_and_reaches_devicePixelRatio()
    {
        using var files = new Pages();
        var url = files.Write("scale.html", """
            <style>html{background:#0000ff}body{margin:0}div{width:40px;height:30px;background:#ff0000}</style>
            <div></div>
            <script>
            document.title = String(window.devicePixelRatio);
            document.addEventListener('click', function(){ document.title = String(window.devicePixelRatio); });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 60), 16));

        await session.SetDeviceScaleAsync(2);
        (await session.GetFrameSizeAsync()).Should().Be(new FramePixelSize(160, 120));
        var loaded = await session.NavigateLoadedAsync(url);

        loaded.Value.Title.Should().Be("2");
        loaded.Value.Viewport.Should().Be(new ViewportSize(80, 60));
        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.Width.Should().Be(160);
        frame.Height.Should().Be(120);
        frame.GetPixel(79, 59).Should().Be(Red);
        frame.GetPixel(81, 61).Should().Be(Blue);
        frame.GetPixel(159, 119).Should().Be(Blue);

        await session.SetDeviceScaleAsync(1.5);
        (await session.ClickAsync(10, 10)).Value.Title.Should().Be("1.5");
    }

    [TestMethod]
    public async Task Iframe_document_paints_at_the_device_scale_of_its_parent()
    {
        using var files = new Pages();
        var child = files.Write("child.html", """
            <style>html{background:#0000ff}body{margin:0;font:16px sans-serif;color:#ffffff}
            i{position:absolute;top:2px;left:10.5px;width:1px;height:12px;background:#ff0000}</style>
            <i></i><p style="margin:0 0 0 14px">Ag</p>
            """);
        var parent = files.Write("parent.html", """
            <style>body{margin:0}iframe{display:block;border:0}</style>
            <iframe src="child.html" width="40" height="20"></iframe>
            """);
        await using var direct = new PageSession(new RenderOptions(new ViewportSize(40, 20), 16));
        await direct.SetDeviceScaleAsync(2);
        (await direct.NavigateLoadedAsync(child)).IsOk.Should().BeTrue();
        using var expected = await direct.ExportFrameAsync(CancellationToken.None);
        await using var framed = new PageSession(new RenderOptions(new ViewportSize(40, 20), 16));
        await framed.SetDeviceScaleAsync(2);

        (await framed.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();
        using var frame = await framed.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(20, 10).Should().Be(Blue);
        frame.GetPixel(21, 10).Should().Be(Red);
        frame.GetPixel(22, 10).Should().Be(Red);
        frame.GetPixel(23, 10).Should().Be(Blue);
        frame.Rgba.AsSpan().SequenceEqual(expected.Rgba).Should().BeTrue("the frame matches its document rendered top-level at 2x");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/images.html#select-an-image-source", "4.8.4.3")]
    public async Task Iframe_image_selects_its_srcset_candidate_at_the_device_scale()
    {
        using var files = new Pages();
        WritePng(Path.Combine(files.Directory, "one.png"), 10, Red);
        WritePng(Path.Combine(files.Directory, "two.png"), 20, Blue);
        files.Write("child.html", """
            <style>body{margin:0}img{display:block}</style>
            <img srcset="one.png 1x, two.png 2x">
            """);
        var parent = files.Write("parent.html", """
            <style>body{margin:0}iframe{display:block;border:0}</style>
            <iframe src="child.html" width="40" height="20"></iframe>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(40, 20), 16));
        await session.SetDeviceScaleAsync(2);

        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();
        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(10, 10).Should().Be(Blue);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/parsing.html#the-end", "13.2.7")]
    public async Task Frame_document_that_arrives_after_the_page_resource_pass_loads_its_style_sheet_before_load()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/parent", """
            <style>body{margin:0}iframe{display:block;border:0}video{display:none}</style>
            <iframe src="/child" width="40" height="20"></iframe><video poster="/poster.svg"></video>
            """);
        server.Page("/child", """<link rel="stylesheet" href="/child.css">""");
        server.Raw("/child.css", () => ImageRouteServer.Response(200, "text/css", "html{background:#0000ff}"u8.ToArray()));
        server.Raw("/poster.svg", () => ImageRouteServer.Response(404, "text/plain", []));
        server.Hold("/child");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(40, 20), 16));

        // The page's own resource pass requests the poster, so the frame document commits after that pass.
        var load = session.NavigateLoadedAsync(server.Origin + "/parent");
        await server.Requested("/poster.svg").WaitAsync(TimeSpan.FromSeconds(10));
        server.Release("/child");
        (await load.WaitAsync(TimeSpan.FromSeconds(10))).IsOk.Should().BeTrue();
        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(10, 10).Should().Be(Blue);
    }

    private static void WritePng(string path, int size, (byte R, byte G, byte B, byte A) color)
    {
        PngComparison.WriteSolid(path, size, size, color);
    }

    private const string ResolutionPage = """
        <style>
        body{margin:0}div{height:5px}
        #min2{width:10px}
        @media (min-resolution: 2dppx){#min2{width:20px}}
        #dpi{width:10px}
        @media (resolution: 144dpi){#dpi{width:15px}}
        #attr{width:10px}
        </style>
        <style media="(min-resolution: 1.5dppx)">#attr{width:30px}</style>
        <div id="min2"></div><div id="dpi"></div><div id="attr"></div>
        <script>
        function show() {
            document.title = [devicePixelRatio, matchMedia('(min-resolution: 2dppx)').matches,
                matchMedia('(resolution: 1.5dppx)').matches].join(' ');
        }
        show();
        document.addEventListener('click', show);
        </script>
        """;

    [SpecFact]
    [Spec("mediaqueries-4", "https://drafts.csswg.org/mediaqueries-4/#resolution", "5.3")]
    [DataRow(1.0, "1 false false", "10px", "10px", "10px")]
    [DataRow(1.5, "1.5 false true", "10px", "15px", "30px")]
    [DataRow(2.0, "2 true false", "20px", "10px", "30px")]
    public async Task Resolution_media_queries_match_the_device_scale_at_load(
        double scale, string title, string min2, string dpi, string attr)
    {
        using var files = new Pages();
        var url = files.Write("resolution.html", ResolutionPage);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 60), 16));
        await session.SetDeviceScaleAsync(scale);

        var loaded = await session.NavigateLoadedAsync(url);

        loaded.Value.Title.Should().Be(title);
        (await session.GetComputedStyleAsync("#min2", Starling.Css.Properties.PropertyId.Width)).Should().Be(min2);
        (await session.GetComputedStyleAsync("#dpi", Starling.Css.Properties.PropertyId.Width)).Should().Be(dpi);
        (await session.GetComputedStyleAsync("#attr", Starling.Css.Properties.PropertyId.Width)).Should().Be(attr);
    }

    [SpecFact]
    [Spec("mediaqueries-4", "https://drafts.csswg.org/mediaqueries-4/#resolution", "5.3")]
    public async Task Resolution_media_queries_follow_a_device_scale_change_on_a_live_page()
    {
        using var files = new Pages();
        var url = files.Write("resolution.html", ResolutionPage);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).Value.Title.Should().Be("1 false false");

        await session.SetDeviceScaleAsync(2);

        (await session.GetComputedStyleAsync("#min2", Starling.Css.Properties.PropertyId.Width)).Should().Be("20px");
        (await session.GetComputedStyleAsync("#attr", Starling.Css.Properties.PropertyId.Width)).Should().Be("30px");
        (await session.ClickAsync(2, 2)).Value.Title.Should().Be("2 true false");

        await session.ResizeAsync(new ViewportSize(90, 60));
        (await session.GetComputedStyleAsync("#min2", Starling.Css.Properties.PropertyId.Width)).Should().Be("20px");

        await session.SetDeviceScaleAsync(1.5);

        (await session.GetComputedStyleAsync("#min2", Starling.Css.Properties.PropertyId.Width)).Should().Be("10px");
        (await session.GetComputedStyleAsync("#dpi", Starling.Css.Properties.PropertyId.Width)).Should().Be("15px");
        (await session.ClickAsync(2, 2)).Value.Title.Should().Be("1.5 false true");
    }

    [TestMethod]
    [DataRow(81, 61, 1.25, 102, 77)]
    [DataRow(80, 60, 1.0, 80, 60)]
    [DataRow(33, 17, 3.0, 99, 51)]
    public async Task Frame_size_matches_the_rendered_frame_without_painting(
        int width, int height, double scale, int pixelWidth, int pixelHeight)
    {
        using var files = new Pages();
        var url = files.Write("plain.html", "<p>size</p>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(width, height), 16));
        await session.SetDeviceScaleAsync(scale);
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var size = await session.GetFrameSizeAsync();
        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        size.Should().Be(new FramePixelSize(pixelWidth, pixelHeight));
        frame.Width.Should().Be(pixelWidth);
        frame.Height.Should().Be(pixelHeight);
    }

    [TestMethod]
    [DataRow(0.0)]
    [DataRow(-1.0)]
    [DataRow(double.NaN)]
    [DataRow(double.PositiveInfinity)]
    [DataRow(1e300)]
    [DataRow(1000.0)]
    public async Task Invalid_device_scale_is_rejected_and_keeps_the_frame_size(double scale)
    {
        await using var session = new PageSession(new RenderOptions(new ViewportSize(800, 600), 16));

        Func<Task> set = () => session.SetDeviceScaleAsync(scale);

        await set.Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await session.GetFrameSizeAsync()).Should().Be(new FramePixelSize(800, 600));
    }

    [TestMethod]
    public async Task Resize_past_the_largest_frame_names_the_viewport()
    {
        await using var session = new PageSession(new RenderOptions(new ViewportSize(800, 600), 16));

        Func<Task> resize = () => session.ResizeAsync(new ViewportSize(100_000, 100_000));

        (await resize.Should().ThrowAsync<ArgumentOutOfRangeException>()).Which.ParamName.Should().Be("viewport");
    }

    [TestMethod]
    public async Task Static_page_stays_clean_across_advances_until_a_host_change()
    {
        using var files = new Pages();
        var url = files.Write("static.html", """
            <style>body{margin:0}div{height:400px;background:linear-gradient(#ff0000,#0000ff)}</style><div></div>
            """);
        var next = files.Write("next.html", "<p>next</p>");
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();

        await RenderAsync(session);
        foreach (var time in new long[] { 100, 200, 300, 1_000 })
        {
            await session.AdvanceAsync(clock, time);
            (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse($"nothing changed by {time} ms");
        }

        await session.ScrollAsync(10, 10, 0, 50);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        await RenderAsync(session);
        await session.ResizeAsync(new ViewportSize(90, 60));
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        await RenderAsync(session);
        await session.SetDeviceScaleAsync(2);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        await RenderAsync(session);
        await session.AdvanceAsync(clock, 1_100);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse();
        (await session.NavigateLoadedAsync(next)).IsOk.Should().BeTrue();
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
    }

    [TestMethod]
    public async Task Timer_change_marks_the_frame_dirty_only_when_it_runs()
    {
        using var files = new Pages();
        var url = files.Write("timer.html", """
            <p id=text>before</p>
            <script>document.addEventListener('click', function(){
              setTimeout(function(){ document.getElementById('text').textContent = 'after'; }, 100);
            });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        (await session.ClickAsync("#text")).IsOk.Should().BeTrue();
        await RenderAsync(session);

        await session.AdvanceAsync(clock, 50);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse();
        await session.AdvanceAsync(clock, 150);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
    }

    [SpecFact]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#the-hover-pseudo", "9.1")]
    public async Task Hover_follows_the_last_pointer_position_when_the_page_scrolls()
    {
        using var files = new Pages();
        var url = files.Write("hover.html", """
            <style>body{margin:0;height:200px}div{width:40px;height:40px;background:red}div:hover{background:blue}</style>
            <div id=first></div><div id=second></div>
            <script>for (const type of ['mouseover','mouseout','mousemove']) {
              document.addEventListener(type, e => { document.title += e.type + ':' + e.target.id + ';'; });
            }</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await RenderAsync(session);

        await session.MoveAsync(10, 10);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using (var hovered = await session.ExportFrameAsync(CancellationToken.None))
        {
            hovered.GetPixel(10, 10).Should().Be(Blue);
        }
        await session.MoveAsync(20, 20);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse();

        await session.ScrollToAsync(0, 24);
        var state = await session.AdvanceAsync(clock, 20);
        using var scrolled = await session.ExportFrameAsync(CancellationToken.None);
        scrolled.GetPixel(20, 20).Should().Be(Blue, "the second box moved under the pointer");
        scrolled.GetPixel(20, 10).Should().Be(Red, "the first box is no longer hovered");
        state.Title.Should().Be("mouseover:first;mousemove:first;mousemove:first;mouseout:first;mouseover:second;");
    }

    [SpecFact]
    [Spec("pointerevents3", "https://w3c.github.io/pointerevents/#boundary-events-caused-by-layout-changes", "4.1.3.3")]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#the-hover-pseudo", "9.1")]
    public async Task A_box_animating_under_a_still_pointer_gains_and_loses_hover()
    {
        using var files = new Pages();
        var url = files.Write("hover-anim.html", """
            <style>body{margin:0}div{width:20px;height:20px;background:red;animation:slide 100ms linear forwards}
            div:hover{background:blue}@keyframes slide{from{transform:translateX(0)}to{transform:translateX(60px)}}</style>
            <div id=box></div>
            <script>for (const type of ['pointerover','pointerout','mouseover','mouseout','mouseenter','mouseleave']) {
              document.addEventListener(type, e => { document.title += e.type + ':' + e.target.id + ';'; }, true);
            }</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(100, 40), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 0);
        (await session.MoveAsync(30, 10)).Title.Should().Be("pointerover:;mouseover:;mouseenter:;mouseenter:;");

        var under = await session.AdvanceAsync(clock, 25);
        under.Title.Should().Be("pointerover:;mouseover:;mouseenter:;mouseenter:;"
            + "pointerout:;mouseout:;pointerover:box;mouseover:box;mouseenter:box;");
        using (var hovered = await session.ExportFrameAsync(CancellationToken.None))
        {
            hovered.GetPixel(30, 10).Should().Be(Blue);
        }

        var past = await session.AdvanceAsync(clock, 75);
        past.Title.Should().EndWith("pointerout:box;mouseout:box;mouseleave:box;pointerover:;mouseover:;");
        using var left = await session.ExportFrameAsync(CancellationToken.None);
        left.GetPixel(55, 10).Should().Be(Red);
    }

    [SpecFact]
    [Spec("pointerevents3", "https://w3c.github.io/pointerevents/#boundary-events-caused-by-layout-changes", "4.1.3.3")]
    public async Task Removing_the_hovered_element_hands_hover_to_the_element_beneath()
    {
        using var files = new Pages();
        var url = files.Write("hover-remove.html", """
            <style>body{margin:0}div{position:absolute;top:0;left:0;width:40px;height:40px}#over{background:red}
            #under{background:green}#under:hover{background:blue}</style>
            <div id=under></div><div id=over></div>
            <script>for (const type of ['mouseover','mouseout','mouseenter','mouseleave']) {
              document.addEventListener(type, e => {
                document.title += e.type + ':' + e.target.id + ':' + (e.relatedTarget?.id ?? 'null') + ';';
              }, true);
            }
            document.addEventListener('keydown', () => { document.title = ''; over.remove(); });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 0);
        (await session.MoveAsync(10, 10)).Title.Should().Contain("mouseover:over:");
        (await session.PressKeyAsync("x")).Title.Should().BeEmpty();

        var state = await session.AdvanceAsync(clock, 20);

        state.Title.Should().Be("mouseover:under:null;mouseenter:under:null;");
        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(10, 10).Should().Be(Blue);
    }

    [SpecFact]
    [Spec("pointerevents3", "https://w3c.github.io/pointerevents/#boundary-events-caused-by-layout-changes", "4.1.3.3")]
    public async Task A_layout_change_that_leaves_the_same_element_under_the_pointer_fires_no_events()
    {
        using var files = new Pages();
        var url = files.Write("hover-still.html", """
            <style>body{margin:0}#box{width:40px;height:40px}</style>
            <div id=box></div>
            <script>for (const type of ['pointerover','pointerout','mouseover','mouseout','mouseenter','mouseleave']) {
              document.addEventListener(type, e => { document.title += e.type + ':' + e.target.id + ';'; }, true);
            }
            document.addEventListener('keydown', () => { box.style.width = '60px'; document.body.append(document.createElement('p')); });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 0);
        var moved = await session.MoveAsync(10, 10);
        await session.PressKeyAsync("x");

        var state = await session.AdvanceAsync(clock, 20);

        moved.Title.Should().Contain("mouseover:box;");
        state.Title.Should().Be(moved.Title);
        (await session.QueryAsync("p")).Should().ContainSingle();
    }

    [SpecFact]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#the-hover-pseudo", "9.1")]
    public async Task Only_entering_or_leaving_a_hover_rule_marks_the_frame_dirty()
    {
        using var files = new Pages();
        var url = files.Write("hover-scope.html", """
            <title>start</title><style>body{margin:0}a,i{display:block}i{height:10px}a{background:red}
            .menu a:hover{background:blue}</style>
            <a><i id=plain></i></a><div class=menu><a><i id=upper></i><i id=lower></i></a></div>
            <script>document.addEventListener('mouseover', e => document.title = e.target.id);</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 0);
        await RenderAsync(session);

        (await session.MoveAsync(5, 5)).Title.Should().Be("plain");
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse("this link is outside .menu");
        (await session.MoveAsync(5, 15)).Title.Should().Be("upper");
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var entered = await session.ExportFrameAsync(CancellationToken.None);
        entered.GetPixel(5, 25).Should().Be(Blue);

        (await session.MoveAsync(5, 25)).Title.Should().Be("lower");
        await session.AdvanceAsync(clock, 16);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse("both children hover the same link");
        (await session.MoveAsync(5, 5)).Title.Should().Be("plain");
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var left = await session.ExportFrameAsync(CancellationToken.None);
        left.GetPixel(5, 25).Should().Be(Red);
    }

    [TestMethod]
    [Spec("css-text-decor-3", "https://www.w3.org/TR/css-text-decor-3/#text-decoration-line-property", "2.1")]
    [DataRow("")]
    [DataRow("a::after{content:'more';display:block;text-decoration-line:inherit}")]
    public async Task Hover_decoration_matches_a_fresh_layout_on_enter_and_leave(string extraRule)
    {
        using var files = new Pages();
        var url = files.Write("underline.html", $$"""
            <style>body{margin:0}a{text-decoration:none}a:hover{text-decoration:underline}{{extraRule}}</style><a>author</a>
            """);
        var viewport = new ViewportSize(96, 60);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(viewport, 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 0);
        using var plain = await session.ExportFrameAsync(CancellationToken.None);

        await session.MoveAsync(5, 8);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var entered = await session.ExportFrameAsync(CancellationToken.None);
        entered.Rgba.AsSpan().SequenceEqual(plain.Rgba).Should().BeFalse();
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse();

        await session.ResizeAsync(viewport);
        using var laidOutHovered = await session.ExportFrameAsync(CancellationToken.None);
        entered.Rgba.AsSpan().SequenceEqual(laidOutHovered.Rgba).Should().BeTrue();
        await session.MoveAsync(90, 50);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var left = await session.ExportFrameAsync(CancellationToken.None);
        left.Rgba.AsSpan().SequenceEqual(plain.Rgba).Should().BeTrue();
    }

    [TestMethod]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#the-hover-pseudo", "9.1")]
    [DataRow("<style>a:hover{line-height:44px}</style>")]
    [DataRow("<style>a:hover + i{display:block;height:24px}</style>")]
    [DataRow("<style>main:has(a:hover) > i{display:block;height:24px}</style>")]
    [DataRow("<style>main:hover{padding-top:24px}</style>")]
    [DataRow("<script>const m=document.querySelector('main'); m.onmouseover=()=>m.style.paddingTop='24px'; m.onmouseout=()=>m.style.paddingTop='0px';</script>")]
    public async Task Hover_decoration_does_not_hide_geometry_changes(string change)
    {
        using var files = new Pages();
        var url = files.Write("hover-geometry.html", $$"""
            <style>body{margin:0;background:white;line-height:20px}main{width:70px}a{text-decoration:none}
            a:hover{text-decoration:underline}i{display:none}#marker{height:14px;background:blue}</style>
            <main><a>author</a><i></i></main><div id=marker></div>{{change}}
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(96, 80), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 0);
        using var before = await session.ExportFrameAsync(CancellationToken.None);
        before.GetPixel(50, 26).Should().Be(Blue);

        await session.MoveAsync(5, 8);
        using var entered = await session.ExportFrameAsync(CancellationToken.None);
        entered.GetPixel(50, 26).Should().NotBe(Blue);
        entered.GetPixel(50, 50).Should().Be(Blue);
        await session.MoveAsync(90, 74);
        using var left = await session.ExportFrameAsync(CancellationToken.None);
        left.Rgba.AsSpan().SequenceEqual(before.Rgba).Should().BeTrue();
    }

    [TestMethod]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#the-hover-pseudo", "9.1")]
    [DataRow(".hit:hover + #indicator::before")]
    [DataRow(".hit:has(> i:hover) + #indicator")]
    [DataRow("#indicator:nth-child(2 of :hover, #indicator)")]
    public async Task Hover_can_change_a_siblings_pixels(string selector)
    {
        using var files = new Pages();
        var url = files.Write("hover-sibling.html", $$"""
            <style>body{margin:0}.hit,i{display:block;width:30px;height:10px}
            #indicator{height:12px;background:red}#indicator::before{content:'';display:block;height:12px}
            @media (min-width:1px){ {{selector}} {background:blue} }</style>
            <main><div class=hit><i></i></div><div id=indicator></div></main>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 0);
        using var before = await session.ExportFrameAsync(CancellationToken.None);
        before.GetPixel(5, 15).Should().Be(Red);

        await session.MoveAsync(5, 5);
        using var entered = await session.ExportFrameAsync(CancellationToken.None);
        entered.GetPixel(5, 15).Should().Be(Blue);
        await session.MoveAsync(70, 5);
        using var left = await session.ExportFrameAsync(CancellationToken.None);
        left.GetPixel(5, 15).Should().Be(Red);
    }

    [TestMethod]
    [DataRow("mouseover", "document.querySelector('#box').style.backgroundColor = 'blue'")]
    [DataRow("mousemove", "document.styleSheets[0].insertRule('#box:hover { background-color:blue }', 2)")]
    public async Task Pointer_handlers_can_change_the_frame_without_an_existing_hover_rule(string type, string change)
    {
        using var files = new Pages();
        var url = files.Write("hover-handler.html", $$"""
            <style>body{margin:0}#box{height:30px;background:red}</style><div id=box></div>
            <script>document.querySelector('#box').addEventListener('{{type}}', () => { {{change}}; });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 0);
        using var before = await session.ExportFrameAsync(CancellationToken.None);
        before.GetPixel(5, 5).Should().Be(Red);
        await session.MoveAsync(5, 5);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        after.GetPixel(5, 5).Should().Be(Blue);
        await session.MoveAsync(5, 45);
        using var left = await session.ExportFrameAsync(CancellationToken.None);
        left.GetPixel(5, 5).Should().Be(type == "mousemove" ? Red : Blue);
    }

    [SpecFact]
    [Spec("css-position-3", "https://drafts.csswg.org/css-position-3/#stickypos-insets", "3.4")]
    public async Task Nested_scroll_pins_sticky_content_to_its_scroller_and_fixed_content_to_the_viewport()
    {
        using var files = new Pages();
        var url = files.Write("pinned.html", """
            <style>body{margin:0;height:200px}#scroller{overflow:auto;width:40px;height:50px}
            #sticky{position:sticky;top:0;height:10px;background:red}
            #fixed{position:fixed;top:4px;left:55px;width:10px;height:8px;background:blue}</style>
            <div style="height:20px"></div><div id=scroller><div><div style="height:16px"></div>
            <div id=sticky></div><div style="height:100px;background:blue"></div></div></div><div id=fixed></div>
            <script>document.addEventListener('click', e => { document.title = e.target.id; });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 0);
        using var initial = await session.ExportFrameAsync(CancellationToken.None);
        initial.GetPixel(4, 40).Should().Be(Red);

        (await session.ScrollAsync(4, 40, 0, 30)).ScrollY.Should().Be(0);
        await session.AdvanceAsync(clock, 16);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var nested = await session.ExportFrameAsync(CancellationToken.None);
        nested.GetPixel(4, 24).Should().Be(Red);
        nested.GetPixel(4, 40).Should().Be(Blue);

        (await session.ScrollToAsync(0, 12)).ScrollY.Should().Be(12);
        await session.AdvanceAsync(clock, 32);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var root = await session.ExportFrameAsync(CancellationToken.None);
        root.GetPixel(4, 12).Should().Be(Red);
        root.GetPixel(4, 24).Should().Be(Blue);
        root.GetPixel(60, 8).Should().Be(Blue);
        (await session.ClickAsync(4, 12)).Value.Title.Should().Be("sticky");
        (await session.ClickAsync(60, 8)).Value.Title.Should().Be("fixed");
    }

    [TestMethod]
    [DataRow("document.addEventListener('scroll', expand);")]
    [DataRow("new IntersectionObserver(entries => { if (entries[0].isIntersecting) expand(); }).observe(target);")]
    public async Task A_scroll_callback_that_changes_geometry_invalidates_the_already_painted_frame(string observe)
    {
        using var files = new Pages();
        var url = files.Write("scroll-callback.html", $$"""
            <style>body{margin:0;height:220px;background:white}#target{width:10px;height:20px;background:red}
            #target:hover{background:blue}</style>
            <div style="height:90px"></div><div id=target></div>
            <script>var target = document.getElementById('target');
            function expand(){ target.style.width = '48px'; } {{observe}}</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 0);
        await session.MoveAsync(35, 15);
        await session.ScrollToAsync(0, 80);
        using var before = await session.ExportFrameAsync(CancellationToken.None);
        before.GetPixel(5, 15).Should().Be(Red);
        before.GetPixel(35, 15).Should().NotBe(Red);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse();

        await session.AdvanceAsync(clock, 16);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        after.GetPixel(35, 15).Should().Be(Blue, "the callback widened the target under the stationary pointer");
    }

    [TestMethod]
    public async Task Finite_animation_is_dirty_while_running_and_through_its_last_frame()
    {
        using var files = new Pages();
        var url = files.Write("animation.html", """
            <style>
            body{margin:0}
            @keyframes fade{from{background-color:rgb(255,0,0)}to{background-color:rgb(0,0,255)}}
            div{width:40px;height:40px;background:rgb(0,0,255)}
            .run{animation:fade 200ms linear}
            </style>
            <div></div>
            <script>document.addEventListener('click', function(){ document.querySelector('div').className = 'run'; });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.ClickAsync(10, 10);
        await RenderAsync(session);

        await session.AdvanceAsync(clock, 100);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        await RenderAsync(session);
        await session.AdvanceAsync(clock, 400);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue("the frame after the animation ends differs from the one mid-animation");
        using (var done = await session.ExportFrameAsync(CancellationToken.None))
        {
            done.GetPixel(10, 10).Should().Be(Blue);
        }
        await session.AdvanceAsync(clock, 500);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse();
    }

    [TestMethod]
    public async Task Typing_into_a_focused_input_marks_the_frame_dirty()
    {
        using var files = new Pages();
        var url = files.Write("input.html", "<input id=field style='font-size:20px'>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#field");
        await RenderAsync(session);

        await session.TypeTextAsync("Hi");

        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
    }

    [TestMethod]
    [DataRow("requestAnimationFrame(tick);", "")]
    [DataRow("requestAnimationFrame(tick);", "box.style.backgroundColor = 'rgb(255, 0, 0)';")]
    [DataRow("requestAnimationFrame(tick);", "box.className = 'box';")]
    [DataRow("requestAnimationFrame(tick);", "box.getBoundingClientRect();")]
    [DataRow("requestAnimationFrame(tick);", "document.title = 'tick ' + ticks;")]
    [DataRow("setTimeout(tick, 16);", "")]
    [DataRow("setTimeout(tick, 16);", "document.title = 'tick ' + ticks;")]
    [DataRow("setTimeout(tick, 16);", "box.style.backgroundColor = 'rgb(255, 0, 0)';")]
    public async Task Script_loop_that_changes_no_pixels_stays_clean(string schedule, string work)
    {
        using var files = new Pages();
        var url = files.Write("noop-loop.html", $$"""
            <style>body{margin:0}.box{width:40px;height:40px}</style>
            <div id=box class=box style="background-color: rgb(255, 0, 0)"></div>
            <script>
            var box = document.getElementById('box');
            var ticks = 0;
            function tick(){ ticks++; {{work}} {{schedule}} }
            tick();
            document.addEventListener('click', function(){ document.title = String(ticks); });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 50);
        await RenderAsync(session);
        var ticksAtRender = int.Parse((await session.ClickAsync(10, 10)).Value.Title!);
        await RenderAsync(session);

        foreach (var time in new long[] { 100, 150, 200, 250, 1_000 })
        {
            await session.AdvanceAsync(clock, time);
            (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse($"the loop changed no pixels by {time} ms");
        }

        var ticksAtEnd = int.Parse((await session.ClickAsync(10, 10)).Value.Title!);
        ticksAtEnd.Should().BeGreaterThan(ticksAtRender, "the loop must keep running for the check to mean anything");
    }

    [TestMethod]
    [DataRow("requestAnimationFrame(tick);")]
    [DataRow("setTimeout(tick, 16);")]
    public async Task Script_loop_that_changes_a_colour_is_stale_after_each_change(string schedule)
    {
        using var files = new Pages();
        var url = files.Write("colour-loop.html", $$"""
            <style>body{margin:0}div{width:40px;height:40px;background-color:rgb(255,0,0)}</style>
            <div id=box></div>
            <script>
            var box = document.getElementById('box');
            var blue = false;
            function tick(){
              blue = !blue;
              box.style.backgroundColor = blue ? 'rgb(0, 0, 255)' : 'rgb(255, 0, 0)';
              {{schedule}}
            }
            document.addEventListener('click', tick);
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.ClickAsync(10, 10);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        var expected = Blue;
        using (var first = await session.ExportFrameAsync(CancellationToken.None))
        {
            first.GetPixel(10, 10).Should().Be(expected);
        }

        // A timer's delay starts after the time spent in tick. Observe each style
        // change independently of the dirty flag, advancing at most one tick at a time.
        var previous = (await session.QueryAsync("#box")).Single().Html;
        var changes = 0;
        for (var time = 16; changes < 4 && time <= 1_000; time += 16)
        {
            await session.AdvanceAsync(clock, time);
            var current = (await session.QueryAsync("#box")).Single().Html;
            if (current == previous)
            {
                continue;
            }

            previous = current;
            changes++;
            expected = expected == Blue ? Red : Blue;
            (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue($"the colour changed at {time} ms");
            using var frame = await session.ExportFrameAsync(CancellationToken.None);
            frame.GetPixel(10, 10).Should().Be(expected);
        }

        changes.Should().Be(4);
    }

    [TestMethod]
    public async Task Host_changes_mark_the_frame_dirty_while_a_no_op_loop_runs()
    {
        using var files = new Pages();
        var url = files.Write("busy.html", """
            <style>body{margin:0}div{height:400px;background:linear-gradient(#ff0000,#0000ff)}</style>
            <input id=field><div></div>
            <script>
            function frame(){ requestAnimationFrame(frame); }
            frame();
            setInterval(function(){}, 16);
            </script>
            """);
        var next = files.Write("next.html", "<p>next</p>");
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        long time = 0;

        async Task SettleAsync()
        {
            await RenderAsync(session);
            time += 50;
            await session.AdvanceAsync(clock, time);
            (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse();
        }

        await SettleAsync();
        await session.ScrollAsync(10, 10, 0, 50);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue("the page scrolled");
        await SettleAsync();
        await session.ScrollToAsync(0, 0);
        await session.FocusAsync("#field");
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue("focus moved");
        await SettleAsync();
        await session.TypeTextAsync("Hi");
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue("text was typed");
        await SettleAsync();
        await session.ResizeAsync(new ViewportSize(210, 60));
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue("the viewport changed");
        await SettleAsync();
        (await session.NavigateLoadedAsync(next)).IsOk.Should().BeTrue();
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue("a new page loaded");
    }

    [TestMethod]
    [DataRow("transform", "translateY(6px)")]
    [DataRow("transform", "translateX(0) scale(1)")]
    [DataRow("box-shadow", "0 0 4px rgb(0,0,0)")]
    [DataRow("background-image", "linear-gradient(#ff0000,#0000ff)")]
    [DataRow("opacity", ".5")]
    public async Task Declared_transition_at_rest_stays_clean(string property, string value)
    {
        using var files = new Pages();
        var url = files.Write("rest.html", $$"""
            <style>body{margin:0}div{width:40px;height:40px;background:#ff0000;{{property}}:{{value}};transition:{{property}} 500ms}</style>
            <div></div>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await RenderAsync(session);

        foreach (var time in new long[] { 50, 100, 600, 1_200 })
        {
            await session.AdvanceAsync(clock, time);
            (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse($"no value changed by {time} ms");
        }
    }

    [TestMethod]
    [DataRow("box.animate([{backgroundColor:'rgb(0, 0, 255)'},{backgroundColor:'rgb(0, 0, 255)'}], {duration:0, fill:'forwards'});")]
    [DataRow("held.cancel();")]
    [DataRow("paused.currentTime = 1000;")]
    [DataRow("paused.finish();")]
    public async Task Script_animation_change_from_a_timer_reaches_the_next_frame(string change)
    {
        using var files = new Pages();
        var url = files.Write("script-animation.html", $$"""
            <style>body{margin:0}div{width:40px;height:40px;background-color:rgb(255,0,0)}</style>
            <div id=box></div><div id=other></div><div id=third></div>
            <script>
            var box = document.getElementById('box');
            var blue = [{backgroundColor:'rgb(0, 0, 255)'},{backgroundColor:'rgb(0, 0, 255)'}];
            var fade = [{backgroundColor:'rgb(255, 0, 0)'},{backgroundColor:'rgb(0, 0, 255)'}];
            var held = document.getElementById('other').animate(blue, {duration:10, fill:'forwards'});
            var paused = document.getElementById('third').animate(fade, {duration:1000, fill:'forwards'});
            paused.pause();
            document.addEventListener('click', function(){
              setTimeout(function(){ {{change}} }, 100);
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 130), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 100);
        await session.AdvanceAsync(clock, 200);
        await session.ClickAsync(60, 10);
        using var before = await session.ExportFrameAsync(CancellationToken.None);

        await session.AdvanceAsync(clock, 250);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse("the timer has not run");
        await session.AdvanceAsync(clock, 350);

        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        after.Rgba.AsSpan().SequenceEqual(before.Rgba).Should().BeFalse("the change is visible");
    }

    [TestMethod]
    public async Task Title_change_reaches_the_next_frame_when_a_stylesheet_displays_the_title()
    {
        using var files = new Pages();
        var url = files.Write("shown-title.html", """
            <style>title{display:block}</style><title>a</title><p id=text>text</p>
            <script>document.addEventListener('click', function(){
              setTimeout(function(){ document.title = 'a much longer title'; }, 100);
            });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(300, 120), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 10);
        (await session.ClickAsync("#text")).IsOk.Should().BeTrue();
        using var before = await session.ExportFrameAsync(CancellationToken.None);

        await session.AdvanceAsync(clock, 200);

        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        after.Rgba.AsSpan().SequenceEqual(before.Rgba).Should().BeFalse("the title text is on screen");
    }

    [TestMethod]
    public async Task Animation_without_keyframes_stays_clean()
    {
        using var files = new Pages();
        var url = files.Write("missing.html", """
            <style>div{width:40px;height:40px;background:#ff0000;animation:missing 1s linear infinite}</style><div></div>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 50);
        await RenderAsync(session);

        foreach (var time in new long[] { 100, 600, 1_200 })
        {
            await session.AdvanceAsync(clock, time);
            (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse($"no animation runs at {time} ms");
        }
    }

    [TestMethod]
    public async Task Transform_transition_is_dirty_while_running_then_settles_clean()
    {
        using var files = new Pages();
        var url = files.Write("slide.html", """
            <style>
            body{margin:0;background:#0000ff}
            div{width:20px;height:20px;background:#ff0000;transform:translateX(0);transition:transform 200ms linear}
            .moved{transform:translateX(40px)}
            </style>
            <div></div>
            <script>document.addEventListener('click', function(){ document.querySelector('div').className = 'moved'; });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 100);
        await session.ClickAsync(5, 5);
        await RenderAsync(session);

        await session.AdvanceAsync(clock, 200);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue("the box is halfway");
        using (var halfway = await session.ExportFrameAsync(CancellationToken.None))
        {
            halfway.GetPixel(5, 10).Should().Be(Blue);
            halfway.GetPixel(30, 10).Should().Be(Red);
        }
        await session.AdvanceAsync(clock, 500);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue("the last frame differs from the one mid-transition");
        using (var done = await session.ExportFrameAsync(CancellationToken.None))
        {
            done.GetPixel(30, 10).Should().Be(Blue);
            done.GetPixel(50, 10).Should().Be(Red);
        }
        foreach (var time in new long[] { 600, 700, 1_300 })
        {
            await session.AdvanceAsync(clock, time);
            (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse($"the transition ended before {time} ms");
        }
    }

    [TestMethod]
    [DataRow("document.getElementById('box').style.backgroundColor = 'rgb(0, 0, 255)';")]
    [DataRow("document.getElementById('box').className = 'blue';")]
    [DataRow("document.getElementById('label').setAttribute('data-label', 'generated text');")]
    [DataRow("document.getElementById('link').removeAttribute('href');")]
    [DataRow("document.getElementById('pic').setAttribute('alt', 'a much longer replacement text');")]
    [DataRow("document.getElementById('field').value = 'typed by script';")]
    [DataRow("document.getElementById('check').checked = true;")]
    [DataRow("document.getElementById('radio').checked = true;")]
    [DataRow("document.getElementById('field').disabled = true;")]
    [DataRow("document.getElementById('field').focus();")]
    [DataRow("window.scrollTo(0, 30);")]
    [DataRow("document.getElementById('scroller').scrollTop = 30;")]
    [DataRow("document.getElementById('area').value = 'typed by script';")]
    [DataRow("document.getElementById('choice').selectedIndex = 1;")]
    [DataRow("document.getElementById('more').open = true;")]
    [DataRow("document.getElementById('box').setAttribute('hidden', '');")]
    [DataRow("document.getElementById('box').textContent = 'text';")]
    public async Task Timer_change_that_affects_pixels_reaches_the_next_frame(string change)
    {
        using var files = new Pages();
        var url = files.Write("change.html", $$"""
            <style>#box{width:40px;height:40px;background-color:rgb(255,0,0)}
            body{margin:0;height:400px}.blue{background-color:rgb(0,0,255) !important}
            input:focus{outline:4px solid rgb(0,0,255)}input:disabled{outline:4px solid rgb(0,255,0)}a:link{color:rgb(255,0,0)}
            #label::after{content:attr(data-label)}</style>
            <div id=box></div><p id=label></p><a id=link href="https://example.com/">link</a>
            <input id=field><input id=check type=checkbox><input id=radio type=radio name=group><img id=pic alt=x src="missing.png">
            <textarea id=area></textarea><select id=choice><option>one<option>two</select>
            <details id=more><summary>more</summary><p>detail</p></details>
            <div id=scroller style="width:60px;height:30px;overflow:auto"><p>a</p><p>b</p><p>c</p><p>d</p></div>
            <script>document.addEventListener('click', function(){
              setTimeout(function(){ {{change}} }, 100);
            });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(300, 300), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.ClickAsync(250, 280);
        using var before = await session.ExportFrameAsync(CancellationToken.None);

        await session.AdvanceAsync(clock, 50);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse();
        await session.AdvanceAsync(clock, 150);

        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        after.Rgba.AsSpan().SequenceEqual(before.Rgba).Should().BeFalse("the change is visible");
    }

    private static readonly (byte, byte, byte, byte) White = (255, 255, 255, 255);

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-auto", "3.1")]
    public async Task Page_taller_than_the_viewport_shows_a_viewport_thumb_at_rest()
    {
        using var files = new Pages();
        var url = files.Write("tall.html", "<style>body{margin:0;height:300px}</style>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(75, 8).Should().NotBe(White, "the thumb sits at the top of the right edge");
        frame.GetPixel(40, 8).Should().Be(White, "the bar paints only at the edge");
        frame.GetPixel(75, 50).Should().Be(White, "the thumb is shorter than the track");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-auto", "3.1")]
    public async Task Viewport_thumb_moves_down_after_a_scroll()
    {
        using var files = new Pages();
        var url = files.Write("tall.html", "<style>body{margin:0;height:300px}</style>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        using var rest = await session.ExportFrameAsync(CancellationToken.None);

        (await session.ScrollAsync(40, 30, 0, 500)).ScrollY.Should().Be(240);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var scrolled = await session.ExportFrameAsync(CancellationToken.None);

        scrolled.GetPixel(75, 50).Should().NotBe(White, "the thumb reaches the bottom of the track");
        scrolled.GetPixel(75, 8).Should().Be(White, "the thumb left the top");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-propagation", "3.3")]
    public async Task Viewport_height_body_with_auto_overflow_shows_one_bar_at_the_right_edge()
    {
        using var files = new Pages();
        var url = files.Write("vh.html", "<style>body{height:100vh;overflow:auto}</style><div style=\"height:300px\"></div>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        var bars = 0;
        var inBar = false;
        for (var x = 40; x < 80; x++)
        {
            var painted = frame.GetPixel(x, 12) != White;
            if (painted && !inBar)
            {
                bars++;
            }

            inBar = painted;
        }

        bars.Should().Be(1);
        frame.GetPixel(75, 12).Should().NotBe(White, "the viewport bar shows the body's content");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-propagation", "3.3")]
    public async Task Full_height_body_with_auto_overflow_scrolls_the_viewport_and_its_thumb_follows()
    {
        using var files = new Pages();
        var url = files.Write("shell.html", """
            <style>html,body{height:100%;margin:0}body{overflow:auto}#top{height:20px;width:40px;background:rgb(255,0,0)}</style>
            <div id=top></div><div style="height:280px"></div>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        using var rest = await session.ExportFrameAsync(CancellationToken.None);
        var state = await session.ScrollAsync(30, 30, 0, 100);
        using var scrolled = await session.ExportFrameAsync(CancellationToken.None);

        state.ScrollY.Should().Be(100, "the body's auto applies to the viewport, and the body does not scroll itself");
        rest.GetPixel(10, 10).Should().Be(Red);
        rest.GetPixel(75, 10).Should().NotBe(White, "the thumb sits at the top of the viewport's right edge");
        scrolled.GetPixel(10, 10).Should().Be(White, "the content moved up");
        scrolled.GetPixel(75, 10).Should().Be(White, "the thumb left the top");
        scrolled.GetPixel(75, 26).Should().NotBe(White, "the thumb moved down");
    }

    [TestMethod]
    [DataRow("body{margin:0;overflow:hidden}", DisplayName = "body grows")]
    [DataRow("html,body{height:100%;margin:0}body{overflow:hidden}", DisplayName = "full-height body")]
    public async Task Body_overflow_hidden_on_a_tall_page_shows_no_bar(string style)
    {
        using var files = new Pages();
        var url = files.Write("hidden.html", "<style>" + style + "</style><div style=\"height:300px\"></div>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        for (var y = 0; y < 60; y++)
        {
            for (var x = 0; x < 80; x++)
            {
                frame.GetPixel(x, y).Should().Be(White);
            }
        }
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-propagation", "3.3")]
    [DataRow(".on{color:rgb(255,0,0)}", "setTimeout(() => { document.body.className = 'on'; document.title = getComputedStyle(document.body).color; }, 0)", DisplayName = "color class toggle")]
    [DataRow("@keyframes pad{to{padding-top:20px}}body{animation:pad 1s linear infinite}", "", DisplayName = "padding animation")]
    public async Task Restyled_body_with_hidden_overflow_keeps_the_viewport_still_and_shows_no_bar(string css, string script)
    {
        using var files = new Pages();
        var url = files.Write("restyled.html", "<style>body{margin:0;overflow:hidden}" + css + "</style><div style=\"height:300px\"></div>"
            + "<script>" + script + "</script>");
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 100);

        var state = await session.ScrollAsync(10, 10, 0, 100);
        await session.AdvanceAsync(clock, 100);
        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        state.ScrollY.Should().Be(0);
        if (script.Length > 0)
        {
            state.Title.Should().Be("rgb(255, 0, 0)");
        }

        for (var y = 0; y < 60; y++)
        {
            for (var x = 0; x < 80; x++)
            {
                frame.GetPixel(x, y).Should().Be(White);
            }
        }
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-propagation", "3.3")]
    public async Task Overflow_restyle_of_a_body_in_the_top_layer_reaches_the_viewport()
    {
        using var files = new Pages();
        var url = files.Write("top-layer.html", "<html style=\"height:300px\"><body popover style=\"margin:0;overflow:visible\"><div style=\"height:300px\"></div><script>"
            + "const source = document.body; source.showPopover(); document.title = 'shown ' + source.matches(':popover-open');"
            + "addEventListener('keydown', () => { source.style.overflow = source.style.overflow === 'hidden' ? 'visible' : 'hidden';"
            + " document.title = source.style.overflow + ' ' + document.querySelector(':popover-open')?.localName; });"
            + "</script></body></html>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).Value.Title.Should().Be("shown true");

        await session.PressKeyAsync("a");
        var hidden = await session.ScrollAsync(10, 10, 0, 100);
        await session.PressKeyAsync("a");
        var visible = await session.ScrollAsync(10, 10, 0, 100);

        hidden.Title.Should().Be("hidden body");
        hidden.ScrollY.Should().Be(0, "the source's hidden overflow reaches the viewport");
        visible.Title.Should().Be("visible body");
        visible.ScrollY.Should().BeGreaterThan(0);
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-propagation", "3.3")]
    public async Task Body_whose_animation_sets_overflow_hidden_does_not_clip()
    {
        using var files = new Pages();
        var url = files.Write("animated-overflow.html", """
            <style>@keyframes clip{from,to{overflow:hidden}}body{margin:0;height:20px;animation:clip 10s infinite}
            #c{height:60px;width:40px;background:rgb(255,0,0)}</style><div id=c></div>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 100);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(10, 50).Should().Be(Red, "the body's used overflow is visible");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-auto", "3.1")]
    public async Task Overflowing_auto_box_shows_a_thumb_inside_its_right_padding_edge()
    {
        using var files = new Pages();
        var url = files.Write("box.html", """
            <style>body{margin:0}#box{overflow:auto;width:40px;height:40px;border:4px solid rgb(0,0,255)}</style>
            <div id=box><div style="height:200px"></div></div>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(39, 12).Should().NotBe(White, "the thumb sits 2px inside the right padding edge at x 44");
        frame.GetPixel(39, 12).Should().NotBe(Blue, "the thumb is inside the border");
        frame.GetPixel(20, 12).Should().Be(White, "the bar paints only at the edge");
        frame.GetPixel(39, 40).Should().Be(White, "the thumb is shorter than the track");
        frame.GetPixel(75, 12).Should().Be(White, "the page does not scroll");
    }

    [TestMethod]
    [DataRow("<textarea>1\n2\n3\n4\n5\n6\n7\n8\n9\n10\n11\n12\n13\n14\n15</textarea>", DisplayName = "textarea")]
    [DataRow("<select multiple size=3><option>1<option>2<option>3<option>4<option>5<option>6<option>7<option>8<option>9<option>10</select>", DisplayName = "list box select")]
    [DataRow("<dialog id=d><div style='height:300px'></div></dialog><script>document.getElementById('d').showModal();</script>", DisplayName = "modal dialog")]
    public async Task User_agent_scroll_container_shows_a_thumb_inside_its_padding_edge(string control)
    {
        using var files = new Pages();
        var url = files.Write("control.html", """
            <style>body{margin:0}textarea,select,dialog{position:fixed;left:0;top:0;margin:0;width:60px;height:60px;
            box-sizing:border-box;max-width:none;max-height:none;border:4px solid rgb(0,0,255);padding:0;background:rgb(255,255,255);color:rgb(255,255,255)}
            dialog::backdrop{background:transparent}</style>
            """ + control);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(2, 30).Should().Be(Blue, "the border is at the box edge");
        frame.GetPixel(51, 12).Should().NotBe(White, "the thumb sits 2px inside the right padding edge at x 56");
        frame.GetPixel(51, 12).Should().NotBe(Blue, "the thumb is inside the border");
        frame.GetPixel(30, 12).Should().Be(White, "the bar paints only at the edge");
    }

    [TestMethod]
    public async Task Region_repaint_of_a_strip_under_the_thumb_matches_a_cold_render()
    {
        // At offset 100 of 240 the thumb covers y 18.7 to 34.7; the strip covers y 24 to 28.
        const string style = "<style>body{margin:0}#sc{overflow:auto;width:60px;height:60px}#s{height:4px;background:rgb(255,0,0)}";
        const string content = "<div id=sc><div style='height:124px'></div><div id=s></div><div style='height:172px'></div></div>";
        using var files = new Pages();
        var hover = files.Write("hover.html", style + "#s:hover{background:rgb(0,0,255)}</style>" + content);
        var blue = files.Write("blue.html", style + "#s{background:rgb(0,0,255)}</style>" + content);
        await using var warm = new PageSession(new RenderOptions(new ViewportSize(80, 60), 16));
        (await warm.NavigateLoadedAsync(hover)).IsOk.Should().BeTrue();
        await warm.ScrollAsync(30, 30, 0, 100);
        (await warm.BitmapOutput.AcquireAsync()).Dispose();

        await warm.MoveAsync(20, 26);
        using var repainted = await warm.ExportFrameAsync(CancellationToken.None);
        await using var cold = new PageSession(new RenderOptions(new ViewportSize(80, 60), 16));
        (await cold.NavigateLoadedAsync(blue)).IsOk.Should().BeTrue();
        await cold.ScrollAsync(30, 30, 0, 100);
        using var expected = await cold.ExportFrameAsync(CancellationToken.None);

        repainted.GetPixel(30, 26).Should().Be(Blue, "the strip took its hover colour");
        repainted.GetPixel(55, 26).Should().NotBe(Blue, "the thumb paints over the strip");
        repainted.Rgba.AsSpan().SequenceEqual(expected.Rgba).Should().BeTrue("the frame matches a cold render at the same offset");
    }

    [TestMethod]
    public async Task Typing_that_grows_a_textarea_scroll_range_matches_a_whole_frame_paint()
    {
        using var files = new Pages();
        var url = files.Write("type.html", "<style>body{margin:0}textarea{width:80px;height:40px}</style><textarea id=f>a</textarea>");
        await using var stepped = new PageSession(new RenderOptions(new ViewportSize(120, 80), 16));
        await using var once = new PageSession(new RenderOptions(new ViewportSize(120, 80), 16));
        foreach (var session in (PageSession[])[stepped, once])
        {
            (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
            await session.FocusAsync("#f");
            (await session.BitmapOutput.AcquireAsync()).Dispose();
        }

        for (var i = 0; i < 6; i++)
        {
            foreach (var session in (PageSession[])[stepped, once])
            {
                await session.PressKeyAsync("Enter");
                await session.TypeTextAsync("x");
            }

            (await stepped.BitmapOutput.AcquireAsync()).Dispose();
        }

        using var last = await stepped.ExportFrameAsync(CancellationToken.None);

        // A scale change, even to the same scale, paints the next frame whole.
        await once.SetDeviceScaleAsync(1);
        using var expected = await once.ExportFrameAsync(CancellationToken.None);

        last.Rgba.AsSpan().SequenceEqual(expected.Rgba).Should().BeTrue("the thumb follows the range the typing grew");
    }

    [TestMethod]
    public async Task Animated_frame_whose_scroll_range_grows_matches_a_cold_render()
    {
        using var files = new Pages();
        var url = files.Write("grow.html", """
            <style>body{margin:0}#sc{overflow:auto;width:60px;height:60px}
            #a{height:100px;background:rgb(255,0,0);animation:slide 1000ms linear both}
            @keyframes slide{from{transform:translateY(0)}to{transform:translateY(200px)}}</style>
            <div id=sc><div id=a></div></div>
            """);
        var warmClock = new ManualPageClock();
        await using var warm = new PageSession(warmClock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await warm.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        foreach (var time in new long[] { 0, 250 })
        {
            await warm.AdvanceAsync(warmClock, time);
            (await warm.BitmapOutput.AcquireAsync()).Dispose();
        }

        await warm.AdvanceAsync(warmClock, 500);
        using var animated = await warm.ExportFrameAsync(CancellationToken.None);
        var coldClock = new ManualPageClock();
        await using var cold = new PageSession(coldClock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await cold.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await cold.AdvanceAsync(coldClock, 500);
        using var expected = await cold.ExportFrameAsync(CancellationToken.None);

        animated.Rgba.AsSpan().SequenceEqual(expected.Rgba).Should().BeTrue("the thumb follows the range the animation grew");
    }

    private const string TallFrameChild = "<style>html{background:rgb(0,0,255)}body{margin:0;height:400px}</style>";

    private const string TallFrameParent = """
        <style>body{margin:0}iframe{display:block;border:0}</style><iframe src="child.html" width="60" height="60"></iframe>
        """;

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-auto", "3.1")]
    public async Task Iframe_with_a_tall_document_shows_its_viewport_thumb_in_a_session_frame()
    {
        using var files = new Pages();
        files.Write("child.html", TallFrameChild);
        var url = files.Write("parent.html", TallFrameParent);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 80), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(30, 8).Should().Be(Blue, "the frame shows its document");
        frame.GetPixel(55, 8).Should().NotBe(Blue, "the frame's viewport thumb sits at the top of its right edge");
        frame.GetPixel(55, 50).Should().Be(Blue, "the thumb is shorter than the track");
        frame.GetPixel(95, 8).Should().Be(White, "the parent page does not scroll");
    }

    [TestMethod]
    public async Task Render_and_capture_paint_no_thumb_in_a_tall_iframe()
    {
        using var files = new Pages();
        files.Write("child.html", TallFrameChild);
        var url = files.Write("parent.html", TallFrameParent);
        var rendered = Path.Combine(files.Directory, "render.png");
        var captured = Path.Combine(files.Directory, "capture.png");
        var options = new RenderOptions(new ViewportSize(100, 80), 16f);
        var engine = new StarlingEngine();

        var result = await engine.RenderAsync(url, options, rendered);
        var laid = await engine.LayoutPageAsync(url, options, CancellationToken.None);
        laid.IsOk.Should().BeTrue(laid.IsErr ? laid.Error.Message : "");
        using (var page = laid.Value)
        {
            engine.CaptureToPng(page, captured, fullPage: false);
        }

        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
        foreach (var path in new[] { rendered, captured })
        {
            using var image = PngComparison.Load(path);
            PngComparison.CountExact(image, Blue).Should().Be(60 * 60, path);
            PngComparison.CountExact(image, White).Should().Be((100 * 80) - (60 * 60), path);
        }
    }

    [TestMethod]
    public async Task Iframe_paint_in_one_scrollbar_mode_is_not_reused_in_the_other()
    {
        using var files = new Pages();
        files.Write("child.html", TallFrameChild);
        var url = files.Write("parent.html", TallFrameParent);
        var engine = new StarlingEngine();
        var laid = await engine.LayoutPageAsync(url, new RenderOptions(new ViewportSize(100, 80), 16f), CancellationToken.None);
        laid.IsOk.Should().BeTrue(laid.IsErr ? laid.Error.Message : "");
        using var page = laid.Value;

        using var noneFirst = engine.RenderViewport(page, 1, editing: null, Starling.Dom.ScrollbarMode.None);
        using var overlay = engine.RenderViewport(page, 1, editing: null, Starling.Dom.ScrollbarMode.Overlay);
        using var noneAgain = engine.RenderViewport(page, 1, editing: null, Starling.Dom.ScrollbarMode.None);

        noneFirst.GetPixel(55, 8).Should().Be(Blue);
        overlay.GetPixel(55, 8).Should().NotBe(Blue, "the frame's viewport thumb shows");
        noneAgain.GetPixel(55, 8).Should().Be(Blue, "the frame does not reuse its overlay paint");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-scroll", "3.1")]
    public async Task Scroll_box_without_overflow_shows_a_track_and_rests()
    {
        using var files = new Pages();
        var url = files.Write("scroll.html", """
            <style>body{margin:0}#sc{overflow:scroll;width:60px;height:60px;scrollbar-color:rgb(255,0,0) rgb(0,0,255)}</style>
            <div id=sc><div style="height:20px"></div></div>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 80), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(55, 30).Should().Be(Blue, "the vertical track shows without overflow");
        frame.GetPixel(30, 55).Should().Be(Blue, "the horizontal track shows without overflow");
        PngComparison.CountExact(frame, Red).Should().Be(0, "no axis can scroll, so no thumb shows");
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse("the track does not change at rest");
    }

    [TestMethod]
    public async Task Typing_that_gives_a_scroll_textarea_a_range_matches_a_whole_frame_paint()
    {
        using var files = new Pages();
        var url = files.Write("type.html", """
            <style>body{margin:0}textarea{width:80px;height:40px;overflow-y:scroll;scrollbar-color:rgb(255,0,0) rgb(0,0,255)}</style>
            <textarea id=f>a</textarea>
            """);
        await using var stepped = new PageSession(new RenderOptions(new ViewportSize(120, 80), 16));
        await using var once = new PageSession(new RenderOptions(new ViewportSize(120, 80), 16));
        var first = 0;
        foreach (var session in (PageSession[])[stepped, once])
        {
            (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
            await session.FocusAsync("#f");
            using var frame = await session.ExportFrameAsync(CancellationToken.None);
            PngComparison.CountExact(frame, Red).Should().Be(0, "the textarea cannot scroll yet");
            first = PngComparison.CountExact(frame, Blue);
        }

        for (var i = 0; i < 6; i++)
        {
            foreach (var session in (PageSession[])[stepped, once])
            {
                await session.PressKeyAsync("Enter");
                await session.TypeTextAsync("x");
            }

            (await stepped.BitmapOutput.AcquireAsync()).Dispose();
        }

        using var last = await stepped.ExportFrameAsync(CancellationToken.None);
        await once.SetDeviceScaleAsync(1);
        using var expected = await once.ExportFrameAsync(CancellationToken.None);

        first.Should().BePositive("the track shows before the textarea can scroll");
        PngComparison.CountExact(last, Red).Should().BePositive("the thumb shows once the textarea can scroll");
        last.Rgba.AsSpan().SequenceEqual(expected.Rgba).Should().BeTrue("the region repaint leaves no stale track");
    }

    [TestMethod]
    public async Task Hover_that_shrinks_a_scroll_box_without_overflow_leaves_no_stale_track()
    {
        const string style = "<style>body{margin:0}#sc{overflow-y:scroll;width:60px;height:60px;scrollbar-color:rgb(255,0,0) rgb(0,0,255)}";
        const string content = "<div id=sc><div style='height:10px'></div></div>";
        using var files = new Pages();
        var hover = files.Write("hover.html", style + "#sc:hover{height:30px}</style>" + content);
        var small = files.Write("small.html", style + "#sc{height:30px}</style>" + content);
        await using var warm = new PageSession(new RenderOptions(new ViewportSize(100, 80), 16));
        (await warm.NavigateLoadedAsync(hover)).IsOk.Should().BeTrue();
        using (var before = await warm.ExportFrameAsync(CancellationToken.None))
        {
            before.GetPixel(55, 50).Should().Be(Blue, "the track runs down the tall box");
        }

        await warm.MoveAsync(20, 10);
        using var repainted = await warm.ExportFrameAsync(CancellationToken.None);
        await using var cold = new PageSession(new RenderOptions(new ViewportSize(100, 80), 16));
        (await cold.NavigateLoadedAsync(small)).IsOk.Should().BeTrue();
        await cold.MoveAsync(20, 10);
        using var expected = await cold.ExportFrameAsync(CancellationToken.None);

        repainted.GetPixel(55, 50).Should().Be(White, "the track left the area the box no longer covers");
        repainted.Rgba.AsSpan().SequenceEqual(expected.Rgba).Should().BeTrue("the frame matches a cold render of the small box");
    }

    [TestMethod]
    public async Task Animation_that_gives_a_scroll_box_a_range_matches_a_cold_render()
    {
        using var files = new Pages();
        var url = files.Write("grow.html", """
            <style>body{margin:0}#sc{overflow:scroll;width:60px;height:60px;scrollbar-color:rgb(255,0,0) rgb(0,0,255)}
            #a{width:20px;height:20px;background:rgb(0,128,0);animation:slide 1000ms linear both}
            @keyframes slide{from{transform:translateY(0)}to{transform:translateY(200px)}}</style>
            <div id=sc><div id=a></div></div>
            """);
        var warmClock = new ManualPageClock();
        await using var warm = new PageSession(warmClock, new RenderOptions(new ViewportSize(100, 80), 16));
        (await warm.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await warm.AdvanceAsync(warmClock, 0);
        using (var still = await warm.ExportFrameAsync(CancellationToken.None))
        {
            still.GetPixel(55, 30).Should().Be(Blue, "the track shows before the box can scroll");
            PngComparison.CountExact(still, Red).Should().Be(0, "no thumb shows before the box can scroll");
        }

        await warm.AdvanceAsync(warmClock, 250);
        (await warm.BitmapOutput.AcquireAsync()).Dispose();

        await warm.AdvanceAsync(warmClock, 500);
        using var animated = await warm.ExportFrameAsync(CancellationToken.None);
        var coldClock = new ManualPageClock();
        await using var cold = new PageSession(coldClock, new RenderOptions(new ViewportSize(100, 80), 16));
        (await cold.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await cold.AdvanceAsync(coldClock, 500);
        using var expected = await cold.ExportFrameAsync(CancellationToken.None);

        PngComparison.CountExact(animated, Red).Should().BePositive("the thumb shows once the box can scroll");
        animated.Rgba.AsSpan().SequenceEqual(expected.Rgba).Should().BeTrue("the frame matches a cold render at the same time");
    }

    private static async Task RenderAsync(PageSession session)
    {
        (await session.BitmapOutput.AcquireAsync()).Dispose();
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse("a render was just returned");
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-page-frames-" + Guid.NewGuid());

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
