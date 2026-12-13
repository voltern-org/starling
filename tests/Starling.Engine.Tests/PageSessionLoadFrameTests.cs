// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A host that sets <see cref="PageSession.LoadFrame"/> sees a load's first frame before the load finishes.</summary>
[TestClass]
public sealed class PageSessionLoadFrameTests
{
    private static readonly (byte, byte, byte, byte) Red = (255, 0, 0, 255);
    private static readonly (byte, byte, byte, byte) Blue = (0, 0, 255, 255);

    private const string Late = "/late.js";

    private static async Task<ImageRouteServer> StartServerAsync()
    {
        var server = await ImageRouteServer.StartAsync();
        server.Page("/old", "<style>body { margin: 0; background: red }</style>");
        server.Page("/new", $"<style>body {{ margin: 0; background: blue }}</style><script defer src='{Late}'></script>");
        server.Raw(Late, () => ImageRouteServer.Response(200, "text/javascript", "document.title = 'late';"u8.ToArray()));
        server.Hold(Late);
        return server;
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/parsing.html#the-end", "13.2.7")]
    public async Task A_load_returns_at_its_first_frame_and_advance_runs_the_rest()
    {
        using var server = await StartServerAsync();
        var received = new TaskCompletionSource<RenderedBitmap>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16) { DeviceScaleFactor = 2 })
        {
            LoadFrame = frame => received.TrySetResult(frame),
        };

        var loaded = await session.NavigateAsync(server.Origin + "/new").WaitAsync(TimeSpan.FromSeconds(10));
        using var frame = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));

        loaded.Value.Loading.Should().BeTrue();
        loaded.Value.Title.Should().BeNull();
        (frame.Width, frame.Height).Should().Be((200, 120));
        frame.GetPixel(20, 20).Should().Be(Blue);
        (await session.AdvanceAsync()).Loading.Should().BeTrue("the deferred script is still on the network");

        server.Release(Late);
        var state = await session.AdvanceAsync();
        for (var deadline = DateTime.UtcNow.AddSeconds(10); state.Loading && DateTime.UtcNow < deadline;)
        {
            await Task.Delay(5);
            state = await session.AdvanceAsync();
        }

        state.Loading.Should().BeFalse();
        state.Title.Should().Be("late");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-getboundingclientrect", "7")]
    public async Task A_deferred_script_after_a_resize_reads_the_new_viewport()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/page", "<style>body { margin: 0 }</style><div id=d></div><script defer src='/read.js'></script>");
        server.Raw("/read.js", () => ImageRouteServer.Response(200, "text/javascript",
            "document.title = document.getElementById('d').getBoundingClientRect().width;"u8.ToArray()));
        server.Hold("/read.js");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));

        (await session.NavigateAsync(server.Origin + "/page").WaitAsync(TimeSpan.FromSeconds(10))).Value.Loading.Should().BeTrue();
        await session.ResizeAsync(new ViewportSize(240, 60));
        server.Release("/read.js");

        (await session.WhenLoadedAsync().WaitAsync(TimeSpan.FromSeconds(10))).Title.Should().Be("240");
    }

    [TestMethod]
    public async Task A_token_cancelled_after_the_first_frame_keeps_the_new_page()
    {
        using var server = await StartServerAsync();
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/old")).IsOk.Should().BeTrue();

        using var cancel = new CancellationTokenSource();
        var loaded = await session.NavigateAsync(server.Origin + "/new", cancel.Token).WaitAsync(TimeSpan.FromSeconds(10));
        cancel.Cancel();
        server.Release(Late);

        loaded.IsOk.Should().BeTrue();
        (await session.WhenLoadedAsync().WaitAsync(TimeSpan.FromSeconds(10))).Title.Should().Be("late");
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        after.GetPixel(10, 10).Should().Be(Blue);
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#images-3", "15.4.4")]
    public async Task A_block_level_image_that_is_still_loading_is_an_empty_box_with_its_attribute_ratio()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/page", """
            <style>
            body { margin: 0 }
            #frame { width: 100px; background: red; color: black; font-size: 16px }
            img { display: block; max-width: 100%; height: auto }
            #after { height: 10px; background: blue }
            </style>
            <div id=frame><img src="/shot.png" width="200" height="100" alt="alternative text"></div><div id=after></div>
            <script>document.title = 'scripted';</script>
            """);
        server.Raw("/shot.png", () => ImageRouteServer.Response(404, "text/plain", []));
        server.Hold("/shot.png");
        var received = new TaskCompletionSource<RenderedBitmap>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 120), 16))
        {
            LoadFrame = frame => received.TrySetResult(frame),
        };

        var load = session.NavigateAsync(server.Origin + "/page");
        using var frame = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var imageArea = Enumerable.Range(0, 50).SelectMany(y => Enumerable.Range(0, 100).Select(x => frame.GetPixel(x, y))).Distinct().ToArray();
        var below = frame.GetPixel(50, 55);
        server.Release("/shot.png");
        await load;

        imageArea.Should().Equal(Red);
        below.Should().Be(Blue);
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-auto", "3.1")]
    public async Task The_first_frame_of_a_tall_page_shows_the_viewport_thumb()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/tall", $"<style>body {{ margin: 0; height: 300px; background: blue }}</style><script defer src='{Late}'></script>");
        server.Raw(Late, () => ImageRouteServer.Response(200, "text/javascript", ""u8.ToArray()));
        server.Hold(Late);
        var received = new TaskCompletionSource<RenderedBitmap>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16))
        {
            LoadFrame = frame => received.TrySetResult(frame),
        };

        await session.NavigateAsync(server.Origin + "/tall").WaitAsync(TimeSpan.FromSeconds(10));
        using var frame = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        server.Release(Late);

        frame.GetPixel(95, 8).Should().NotBe(Blue, "the thumb sits at the top of the right edge");
        frame.GetPixel(50, 8).Should().Be(Blue, "the bar paints only at the edge");
        frame.GetPixel(95, 50).Should().Be(Blue, "the thumb is shorter than the track");
    }
}
