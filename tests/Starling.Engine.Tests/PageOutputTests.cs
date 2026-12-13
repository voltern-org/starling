// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Paint;
using Starling.Paint.DisplayList;

namespace Starling.Engine.Tests;

[TestClass]
public sealed class PageOutputTests
{
    private static PageSession Open(RenderServices? services) => new(new ManualPageClock(),
        new RenderOptions(new ViewportSize(90, 60), 16) { Rendering = services });

    private static async Task LoadAsync(PageSession page, string html)
    {
        var path = Path.Combine(Path.GetTempPath(), $"starling-output-{Guid.NewGuid()}.html");
        try
        {
            await File.WriteAllTextAsync(path, "<!doctype html>" + html);
            (await page.NavigateLoadedAsync(new Uri(path).AbsoluteUri)).IsOk.Should().BeTrue();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task Texture_and_target_require_the_exact_services_configured_before_navigation()
    {
        var renderer = new OpaqueDevice(_ => ValueTask.CompletedTask);
        await using var page = Open(renderer.Services);
        await LoadAsync(page, "<body>texture");
        var copy = renderer.Services with { };
        Assert.Throws<ArgumentException>(() => page.CreateTextureOutput(new OpaqueDevice(_ => ValueTask.CompletedTask) { Services = copy }));
        Assert.Throws<ArgumentException>(() => page.CreateTargetOutput(new Target(copy)));

        using var texture = page.CreateTextureOutput(renderer);
        (await texture.PresentIfChangedAsync()).Should().BeTrue();
        (await texture.NeedsRenderAsync()).Should().BeFalse();
        using var frame = await texture.AcquireAsync();
        frame.Descriptor.Extent.Width.Should().Be(90);
        texture.Dispose();
        renderer.Live.Should().Be(1);
        frame.Dispose();
        renderer.Live.Should().Be(0);
    }

    [TestMethod]
    public async Task A_busy_or_superseded_target_leaves_the_new_scene_pending()
    {
        var target = new Target(new Painter().Services);
        await using var page = Open(target.Services);
        using var output = page.CreateTargetOutput(target);
        (await output.PresentIfChangedAsync()).Should().BeFalse();
        await LoadAsync(page, "<body>old");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Render = async (plan, token) =>
        {
            entered.TrySetResult();
            await ready.Task.WaitAsync(token);
            plan.Extent.Width.Should().Be(90);
            return true;
        };
        var pending = output.PresentIfChangedAsync();
        await entered.Task;
        (await output.PresentIfChangedAsync()).Should().BeFalse();
        (await output.NeedsRenderAsync()).Should().BeTrue();
        await page.SetDeviceScaleAsync(2);
        using var newer = await page.BitmapOutput.AcquireAsync();
        ready.SetResult();
        (await pending).Should().BeFalse();
        (await output.NeedsRenderAsync()).Should().BeTrue();
        target.Render = (plan, _) => ValueTask.FromResult(plan.Extent == newer.Descriptor.Extent);
        (await output.PresentIfChangedAsync()).Should().BeTrue();
        (await output.NeedsRenderAsync()).Should().BeFalse();
        (await output.PresentIfChangedAsync()).Should().BeFalse();
    }

    [TestMethod]
    public async Task A_target_only_accepts_successful_rendering_without_loss_or_cancellation()
    {
        var target = new Target(new Painter().Services);
        await using var page = Open(target.Services);
        using var output = page.CreateTargetOutput(target);
        await LoadAsync(page, "<body>pending");
        (await output.PresentIfChangedAsync()).Should().BeFalse();
        (await output.NeedsRenderAsync()).Should().BeTrue();
        target.Render = (_, _) => throw new InvalidOperationException("Failed render");
        await Assert.ThrowsAsync<InvalidOperationException>(() => output.PresentIfChangedAsync());
        (await output.NeedsRenderAsync()).Should().BeTrue();
        using var stop = new CancellationTokenSource();
        target.Render = (_, _) =>
        {
            stop.Cancel();
            return ValueTask.FromResult(true);
        };
        await Assert.ThrowsAsync<OperationCanceledException>(() => output.PresentIfChangedAsync(stop.Token));
        (await output.NeedsRenderAsync()).Should().BeTrue();
        target.Render = (_, _) =>
        {
            target.IsLost = true;
            return ValueTask.FromResult(true);
        };
        await Assert.ThrowsAsync<RenderDeviceLostException>(() => output.PresentIfChangedAsync());
        (await output.NeedsRenderAsync()).Should().BeTrue();
        await Assert.ThrowsAsync<RenderDeviceLostException>(() => output.PresentIfChangedAsync());
    }

    [TestMethod]
    public async Task A_held_frame_survives_new_content_scale_and_session_disposal()
    {
        await using var page = Open(null);
        await LoadAsync(page, "<style>html{background:red}</style>");
        using var a = await page.BitmapOutput.AcquireAsync();
        using (var repeated = await page.BitmapOutput.AcquireAsync())
        {
            repeated.View.Rgba.Equals(a.View.Rgba).Should().BeTrue();
            repeated.Descriptor.Should().Be(a.Descriptor);
        }

        await page.SetDeviceScaleAsync(1.5);
        await LoadAsync(page, "<style>html{background:blue}</style>");
        using var capture = await page.CaptureAsync();
        capture.Width.Should().Be(135);
        capture.GetPixel(134, 89).B.Should().Be(255);
        (await page.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var b = await page.BitmapOutput.AcquireAsync();
        b.Descriptor.Scale.Should().Be(1.5f);
        await page.DisposeAsync();
        using var original = await a.ExportAsync(CancellationToken.None);
        original.Width.Should().Be(90);
        original.Height.Should().Be(60);
        original.GetPixel(89, 59).R.Should().Be(255);
        original.Rgba[0] = 0;
        a.View.Rgba.Span[0].Should().Be(255);
    }

    [TestMethod]
    public async Task Slow_or_declined_presentation_does_not_consume_another_outputs_changes()
    {
        await using var page = Open(null);
        await LoadAsync(page, "<style>html{background:red}</style>");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = false;
        using var slow = page.CreateBitmapOutput(async (_, token) =>
        {
            entered.TrySetResult();
            await ready.Task.WaitAsync(token);
            return accepted;
        });
        var pending = slow.PresentIfChangedAsync();
        await entered.Task;
        (await slow.PresentIfChangedAsync()).Should().BeFalse();
        await page.ResizeAsync(new ViewportSize(67, 39));
        using var fast = await page.BitmapOutput.AcquireAsync();
        fast.View.Width.Should().Be(67);
        ready.SetResult();
        (await pending).Should().BeFalse();
        (await slow.PresentIfChangedAsync()).Should().BeFalse();
        (await slow.NeedsRenderAsync()).Should().BeTrue();
        (await page.BitmapOutput.NeedsRenderAsync()).Should().BeFalse();
        accepted = true;
        (await slow.PresentIfChangedAsync()).Should().BeTrue();
        (await slow.PresentIfChangedAsync()).Should().BeFalse();
    }

    [TestMethod]
    public async Task A_late_submission_cannot_deliver_an_obsolete_scene_and_failures_leave_it_pending()
    {
        await using var page = Open(null);
        await LoadAsync(page, "<body>old");
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = new OpaqueDevice(async token =>
        {
            submitted.TrySetResult();
            await ready.Task.WaitAsync(token);
        });
        var delivered = new List<int>();
        using var output = page.CreateOutput(device, (lease, _) =>
        {
            delivered.Add(lease.Descriptor.Extent.Width);
            return ValueTask.FromResult(true);
        });
        var late = output.PresentIfChangedAsync();
        await submitted.Task;
        await page.SetDeviceScaleAsync(2);
        using var newer = await page.BitmapOutput.AcquireAsync();
        ready.SetResult();
        (await late).Should().BeFalse();
        delivered.Should().BeEmpty();
        device.BeforeWrite = _ => throw new InvalidOperationException("device lost");
        await Assert.ThrowsAsync<InvalidOperationException>(() => output.PresentIfChangedAsync());
        (await output.NeedsRenderAsync()).Should().BeTrue();
        device.BeforeWrite = _ => ValueTask.CompletedTask;
        (await output.PresentIfChangedAsync()).Should().BeTrue();
        delivered.Should().Equal(180);
        using var reader = await output.AcquireAsync();
        output.Dispose();
        device.Live.Should().Be(1);
        reader.Dispose();
        device.Live.Should().Be(0);
    }

    [TestMethod]
    public async Task Loss_invalidates_an_accepted_slot_without_a_page_change()
    {
        await using var page = Open(null);
        await LoadAsync(page, "<style>html{background:red}</style>");
        var device = new OpaqueDevice(_ => ValueTask.CompletedTask);
        using var output = page.CreateOutput(device, static (_, _) => ValueTask.FromResult(true));
        using var held = await output.AcquireAsync();
        (await output.NeedsRenderAsync()).Should().BeFalse();
        device.IsLost = true;
        (await output.NeedsRenderAsync()).Should().BeTrue();
        await Assert.ThrowsAsync<RenderDeviceLostException>(() => output.AcquireAsync());
        await Assert.ThrowsAsync<RenderDeviceLostException>(() => output.PresentIfChangedAsync());

        using var replacement = page.CreateBitmapOutput(static (_, _) => ValueTask.FromResult(true));
        using var recovered = await replacement.AcquireAsync();
        recovered.Descriptor.Extent.Should().Be(held.Descriptor.Extent);
        recovered.View.Rgba.Span[..4].SequenceEqual<byte>([255, 0, 0, 255]).Should().BeTrue();
        held.Dispose();
        device.Live.Should().Be(0);
    }

    [TestMethod]
    public async Task A_failed_present_replays_the_scene_without_reusing_the_lost_image()
    {
        await using var page = Open(null);
        await LoadAsync(page, "<body>recover");
        var device = new OpaqueDevice(_ => ValueTask.CompletedTask);
        ImageVersion? lost = null;
        using var output = page.CreateOutput(device, (frame, _) =>
        {
            if (lost is null)
            {
                lost = frame.Descriptor.Version;
                throw new InvalidOperationException("Presentation device lost");
            }

            return ValueTask.FromResult(frame.Descriptor.Version != lost);
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => output.PresentIfChangedAsync());
        (await output.NeedsRenderAsync()).Should().BeTrue();
        (await output.PresentIfChangedAsync()).Should().BeTrue();
        (await output.NeedsRenderAsync()).Should().BeFalse();
    }

    [TestMethod]
    public async Task Opaque_output_receives_a_nested_scene_and_script_reads_do_not_need_a_free_slot()
    {
        await using var page = Open(null);
        await LoadAsync(page, """
            <style>
              body{margin:0}iframe{filter:blur(1px);border:0;width:60px;height:40px}
              #c{position:absolute;left:65px;top:0}
              #planes{position:absolute;top:42px;width:16px;height:16px;transform-style:preserve-3d}
              i,b{position:absolute;inset:0;background:red;transform:rotateY(45deg)}
              b{background:blue;transform:rotateY(-45deg)}
              aside{position:absolute;left:20px;top:42px;width:12px;height:12px;backdrop-filter:blur(1px)}
            </style>
            <iframe srcdoc="<body style='margin:0'><svg width='12' height='12' style='mask-image:linear-gradient(red,blue)'><rect width='12' height='12'/></svg><canvas width='10' height='10'></canvas><script>document.querySelector('canvas').getContext('2d').fillRect(0,0,10,10)</script>"></iframe>
            <div id=planes><i></i><b></b></div><aside></aside>
            <canvas id=c width=10 height=10></canvas>
            <script>
              const c = document.querySelector('#c');
              const ctx = c.getContext('2d');
              const off = new OffscreenCanvas(10,10);
              const source = off.getContext('2d');
              source.fillStyle = 'red';
              source.fillRect(0,0,10,10);
              const transferred = off.transferToImageBitmap();
              ctx.drawImage(transferred,0,0);
              transferred.close();
              document.addEventListener('click', () => {
                document.title = ctx.getImageData(0,0,1,1).data[3] + ':' + c.toDataURL().slice(0,14);
                document.querySelector('iframe').remove();
              });
            </script>
            """);
        var device = new OpaqueDevice(_ => ValueTask.CompletedTask);
        using var first = page.CreateOutput(device, static (_, _) => ValueTask.FromResult(true));
        using var second = page.CreateOutput(device, static (_, _) => ValueTask.FromResult(true));
        using var a = await first.AcquireAsync();
        a.View.Should().Contain(typeof(PushFilter)).And.Contain(typeof(DocumentImage)).And.Contain(typeof(DrawImage));
        a.View.Should().Contain(typeof(PushMask)).And.Contain(typeof(DrawBackdropFilter));
        a.View.Count(t => t == typeof(PushPlane)).Should().BeGreaterThan(2);
        using var bitmap = await page.BitmapOutput.AcquireAsync();
        (await page.ClickAsync("#c")).Value.Title.Should().Be("255:data:image/png");
        await page.SetDeviceScaleAsync(2);
        using var b = await second.AcquireAsync();
        b.View.Should().NotContain(typeof(DocumentImage));
        b.Descriptor.Extent.Width.Should().Be(180);
        a.Descriptor.Extent.Width.Should().Be(90);
        (await first.NeedsRenderAsync()).Should().BeTrue();
        (await second.NeedsRenderAsync()).Should().BeFalse();
        using var original = await bitmap.ExportAsync(CancellationToken.None);
        original.Width.Should().Be(90);
        original.GetPixel(69, 5).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
    }

    private sealed class Target(RenderServices services) : IRenderTarget
    {
        public RenderServices Services { get; } = services;
        public bool IsLost { get; set; }
        public Func<RenderPlan, CancellationToken, ValueTask<bool>> Render { get; set; } = static (_, _) => ValueTask.FromResult(false);

        public ValueTask<bool> RenderAsync(RenderPlan plan, CancellationToken cancellationToken) => Render(plan, cancellationToken);
    }

    private sealed class OpaqueDevice(Func<CancellationToken, ValueTask> beforeWrite) : ITextureRenderer<Type[]>
    {
        public RenderServices Services { get; init; } = new Painter().Services;
        public Func<CancellationToken, ValueTask> BeforeWrite { get; set; } = beforeWrite;
        public bool IsLost { get; set; }
        public int Live { get; private set; }

        public async ValueTask<IFrameLease<Type[]>> SubmitAsync(RenderPlan plan, IFrameLease<Type[]>? previous, CancellationToken cancellationToken)
        {
            var types = new List<Type>();
            plan.Preflight(pass =>
            {
                if (pass.Item is { } item)
                {
                    types.Add(item.GetType());
                }

                return true;
            });
            types.AddRange(plan.Inputs.Values.Select(input => input.GetType()));
            await BeforeWrite(cancellationToken);
            Live++;
            return FrameLease<Type[]>.Create(types.ToArray(), new ImageDescriptor(ImageVersion.Create(), plan.Extent, plan.Scale),
                () => Live--, static _ => throw new NotSupportedException("Opaque frame"));
        }
    }
}
