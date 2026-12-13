// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A frame's document is laid out and painted inside the frame's box as part
/// of every page frame.</summary>
[TestClass]
public sealed class PageSessionFrameRenderTests
{
    private static readonly (byte, byte, byte, byte) Red = (255, 0, 0, 255);
    private static readonly (byte, byte, byte, byte) Blue = (0, 0, 255, 255);
    private static readonly (byte, byte, byte, byte) White = (255, 255, 255, 255);

    private const string Parent = """
        <style>body { margin: 0 } iframe { border: 0; display: block; width: 100px; height: 50px }</style>
        """;

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/iframe-embed-object.html#the-object-element")]
    public async Task Removing_object_data_replaces_the_cross_origin_document_with_fallback()
    {
        using var origins = await FrameOrigins.StartAsync();
        var child = origins.OnB("/child.html", "<body style='background:blue'>");
        var parent = origins.OnA("/parent.html", $$"""
            <style>body { margin:0 } object, span { display:block; width:80px; height:30px } span { background:red }</style>
            <object id="embed" data="{{child}}"><span></span></object><button id="remove">Remove</button>
            <script>document.addEventListener('click', () => {
              var embed = document.getElementById('embed');
              document.title = embed.contentDocument === null ? 'cross-origin' : 'readable';
              embed.removeAttribute('data');
            });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();
        using var before = await session.ExportFrameAsync(CancellationToken.None);
        before.GetPixel(10, 10).Should().Be(Blue);

        await session.ClickAsync("#remove");
        (await session.AdvanceAsync(clock, 16)).Title.Should().Be("cross-origin");
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        after.GetPixel(10, 10).Should().Be(Red);
    }

    [SpecFact]
    [Spec("csp3", "https://www.w3.org/TR/CSP3/#directive-object-src")]
    public async Task Object_src_controls_the_document_request_independently_of_frame_src()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/blocked.html", "<body style='background:blue'>");
        var parent = origins.OnA("/parent.html", """
            <style>body { margin:0 } span { display:block; width:50px; height:50px; background:red }</style>
            <object data="/blocked.html" type="text/html"><span></span></object>
            """, "Content-Security-Policy: object-src 'none'; frame-src 'self'\r\n");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();
        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(10, 10).Should().Be(Red);
        origins.Requests.Should().NotContain("/blocked.html");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/iframe-embed-object.html#the-object-element")]
    public async Task Html_object_paints_its_document_at_the_object_viewport_and_uses_fallback_on_failure()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", """
            <style>body { margin: 0 } div { position: absolute; right: 50%; width: 50%; height: 100%; background: blue }</style>
            <div></div>
            """);
        var parent = origins.OnA("/parent.html", """
            <style>body { margin: 0 } object, span { display: block; width: 80px; height: 30px } span { background: red }</style>
            <object type="text/html" data="child.html"><span></span></object>
            <object type="text/html" data="missing.html"><span></span></object>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(39, 15).Should().Be(Blue);
        frame.GetPixel(40, 15).Should().Be(White);
        frame.GetPixel(39, 45).Should().Be(Red);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-iframe-element-2", "15.4.4")]
    public async Task A_frame_paints_its_document_inside_its_content_box()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", """
            <style>body { margin: 0; background: blue } div { width: 10px; height: 10px; background: red }</style><div></div>
            """);
        var parent = origins.OnA("/parent.html", Parent + """<iframe src="/child.html"></iframe>""");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(5, 5).Should().Be(Red);
        frame.GetPixel(50, 25).Should().Be(Blue);
        frame.GetPixel(150, 25).Should().Be(White, "the frame ends at its content box");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-iframe-element-2", "15.4.4")]
    public async Task A_cross_origin_frame_paints_its_document()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnB("/child.html", "<style>body { margin: 0; background: blue }</style>");
        var parent = origins.OnA("/parent.html", Parent + $"""<iframe src="{origins.B}/child.html"></iframe>""");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(50, 25).Should().Be(Blue);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#update-the-rendering", "8.1.7.3")]
    public async Task A_frame_script_change_repaints_the_page_without_a_parent_change()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", """
            <style>body { margin: 0; background: blue }</style>
            <script>parent.document.addEventListener('click', function () {
              setTimeout(function () { document.body.style.background = 'red'; parent.document.title = 'fired'; }, 500);
            });</script>
            """);
        var parent = origins.OnA("/parent.html", Parent + """<iframe src="/child.html"></iframe>""");
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();
        using var before = await session.ExportFrameAsync(CancellationToken.None);
        await session.ClickAsync(150, 25);
        (await session.BitmapOutput.AcquireAsync()).Dispose();

        var advanced = await session.AdvanceAsync(clock, 0);
        for (var time = 500; time <= 5000 && advanced.Title != "fired"; time += 500)
        {
            advanced = await session.AdvanceAsync(clock, time);
        }

        advanced.Title.Should().Be("fired");
        var needsRender = await session.BitmapOutput.NeedsRenderAsync();
        using var after = await session.ExportFrameAsync(CancellationToken.None);

        before.GetPixel(50, 25).Should().Be(Blue);
        needsRender.Should().BeTrue("the frame's document changed");
        after.GetPixel(50, 25).Should().Be(Red);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-iframe-element-2", "15.4.4")]
    public async Task A_frame_lays_out_its_document_at_its_content_box_size()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", """
            <style>body { margin: 0 } div { height: 50px; background: red }
            @media (min-width: 90px) { div { background: blue } }</style><div></div>
            """);
        var parent = origins.OnA("/parent.html", Parent + """<iframe src="/child.html" width="40"></iframe>""");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(95, 25).Should().Be(Blue, "the CSS width of 100px is the frame's viewport, not its width attribute");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-iframe-element-2", "15.4.4")]
    public async Task A_frame_paints_at_the_page_device_scale()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", """
            <style>body { margin: 0; background: blue } div { width: 1px; height: 1px; background: red }</style><div></div>
            """);
        var parent = origins.OnA("/parent.html", Parent + """<iframe src="/child.html"></iframe>""");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16) { DeviceScaleFactor = 2 });
        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(1, 1).Should().Be(Red);
        frame.GetPixel(2, 2).Should().Be(Blue);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-iframe-element-2", "15.4.4")]
    public async Task A_hidden_or_empty_frame_paints_nothing()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", "<style>body { margin: 0; background: blue }</style>");
        var parent = origins.OnA("/parent.html", Parent + """
            <iframe src="/child.html" style="display: none"></iframe>
            <iframe src="/child.html" style="height: 0"></iframe>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(50, 25).Should().Be(White);
    }
}
