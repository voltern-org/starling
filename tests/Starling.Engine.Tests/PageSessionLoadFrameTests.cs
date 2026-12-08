// SPDX-License-Identifier: Apache-2.0
using System.Threading.Channels;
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

    [TestMethod]
    public async Task The_first_frame_arrives_while_a_deferred_script_holds_the_load()
    {
        using var server = await StartServerAsync();
        var received = new TaskCompletionSource<RenderedBitmap>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16) { DeviceScaleFactor = 2 })
        {
            LoadFrame = frame => received.TrySetResult(frame),
        };

        var load = session.NavigateAsync(server.Origin + "/new");
        using var frame = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));

        load.IsCompleted.Should().BeFalse();
        (frame.Width, frame.Height).Should().Be((200, 120));
        frame.GetPixel(20, 20).Should().Be(Blue);
        server.Release(Late);
        (await load).Value.Title.Should().Be("late");
    }

    [TestMethod]
    public async Task A_load_cancelled_after_its_first_frame_leaves_the_previous_page_to_repaint()
    {
        using var server = await StartServerAsync();
        var frames = Channel.CreateUnbounded<RenderedBitmap>();
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16))
        {
            LoadFrame = frame => frames.Writer.TryWrite(frame),
        };
        (await session.NavigateAsync(server.Origin + "/old")).IsOk.Should().BeTrue();
        using (await session.RenderAsync())
        {
        }

        while (frames.Reader.TryRead(out var earlier))
        {
            earlier.Dispose();
        }

        using var cancel = new CancellationTokenSource();
        var load = session.NavigateAsync(server.Origin + "/new", cancel.Token);
        using (await frames.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)))
        {
        }

        cancel.Cancel();
        Func<Task> cancelled = () => load;
        await cancelled.Should().ThrowAsync<OperationCanceledException>();

        (await session.NeedsRenderAsync()).Should().BeTrue();
        using var after = await session.RenderAsync();
        after.GetPixel(10, 10).Should().Be(Red);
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
}
