// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Starling.Css.Values;
using Starling.Engine;
using Starling.Layout;
using Starling.Paint;
using Starling.Paint.DisplayList;
using Starling.Paint.Svg;
using TextureHost;

var token = CancellationToken.None;
var viewport = new Rect(0, 0, 31, 19);
var scene = new DisplayList();
scene.Add(new FillRect(new Rect(-1, 3, 15, 11), new CssColor(23, 74, 159), FillRectPixelAlignment.Preserve));
using var first = RenderPlan.Create(scene, viewport, 1, null, null, null);
scene.Add(new PushTransform(Matrix2D.Translate(3, 1)));
scene.Add(new PushClip(new Rect(4, 6, 11, 9)));
scene.Add(new PushTransform(Matrix2D.Scale(2, 2)));
scene.Add(new FillRect(new Rect(1, 4, 16, 6), new CssColor(199, 83, 5), FillRectPixelAlignment.Preserve));
scene.Add(PopTransform.Instance);
scene.Add(PopClip.Instance);
scene.Add(PopTransform.Instance);
using var second = RenderPlan.Create(scene, viewport, 1, null, null, null);
using var host = new VulkanHost(first.Extent);
await using (var page = new PageSession(new ManualPageClock(), new RenderOptions(new ViewportSize(31, 19))))
using (var output = page.CreateOutput(host, (lease, ct) =>
{
    using var drawable = host.Acquire(ct);
    drawable.Sample(lease, ct);
    drawable.Present();
    return ValueTask.FromResult(true);
}))
{
    var load = await page.NavigateAsync("data:text/html,%3Cstyle%3Ehtml%7Bbackground%3Ared%7Dbody%7Bmargin%3A0%7D%3C%2Fstyle%3E", token);
    Require(load.IsOk, "Page did not load");
    await page.AdvanceAsync(token);
    var initialBytes = GC.GetTotalAllocatedBytes(true);
    var start = Stopwatch.GetTimestamp();
    Require(await output.PresentIfChangedAsync(token), "First page frame was dropped");
    var cold = Stopwatch.GetElapsedTime(start);
    var coldBytes = GC.GetTotalAllocatedBytes(true) - initialBytes;
    var firstPresent = host.Counters();
    Require(!await output.PresentIfChangedAsync(token), "An unchanged page was presented twice");
    Require(firstPresent.Samples == 1 && firstPresent.ReadBytes == 0 && firstPresent.SourceBytes == 0, "Expected one texture sample without transfers");
    Console.WriteLine($"First page: {cold.TotalMilliseconds:F3} ms, fences {firstPresent.WaitNs / 1e6:F3} ms, constants {firstPresent.Constants} bytes, {coldBytes} allocated bytes, {host.PeakLayerBytes} layer bytes");
    using var lease = await output.AcquireAsync(token);
    var allocated = GC.GetTotalAllocatedBytes(true);
    var missed = 0;
    const int count = 30;
    start = Stopwatch.GetTimestamp();
    for (var i = 0; i < count; i++)
    {
        var tick = Stopwatch.GetTimestamp();
        using var target = host.Acquire(token);
        target.Sample(lease, token);
        target.Present();
        if (Stopwatch.GetElapsedTime(tick).TotalSeconds > 1d / 60)
        {
            missed++;
        }
    }

    var elapsed = Stopwatch.GetElapsedTime(start);
    allocated = GC.GetTotalAllocatedBytes(true) - allocated;
    var warm = host.Counters();
    Require(warm.Samples == count + 1 && warm.ReadBytes == 0 && warm.SourceBytes == 0 && warm.Constants == firstPresent.Constants,
        "Retained presentation transferred unexpected data");
    Console.WriteLine($"Warm sample: {elapsed.TotalMilliseconds / count:F3} ms, fences {(warm.WaitNs - firstPresent.WaitNs) / 1e6 / count:F3} ms, {allocated / count} allocated bytes, {missed}/{count} over 16.67 ms");
    using var captured = await lease.ExportAsync(token);
    Require(captured.GetPixel(30, 18) == (255, 0, 0, 255), "Wrong page background");
    Console.WriteLine("PASS: PageSession presented once without capture and exported red on request");
}

using var frame = await host.SubmitAsync(first, null, token);
using var held = frame.Retain();
frame.Dispose();
using var newer = await host.SubmitAsync(second, held, token);
Require(held.View.Image != newer.View.Image && held.Descriptor.Version != newer.Descriptor.Version, "Aliased live textures");

using (var target = host.Acquire(token))
{
    target.Sample(held, token);
    target.Present();
    Reject<ObjectDisposedException>(target.Present);
}

Require(host.Captures == 1, "Ordinary presentation read pixels");
Console.WriteLine("PASS: imported two images, sampled and presented without capture");

using (var other = new VulkanHost(first.Extent))
using (var rejected = other.Acquire(token))
{
    Reject<NotSupportedException>(() => rejected.Sample(held, token));
    Reject<InvalidOperationException>(rejected.Present);
}

using var mismatch = RenderPlan.Create(scene, viewport, 2, null, null, null);
var stroked = SvgImage.ParseText("<svg><circle cx='6' cy='6' r='4' stroke='blue'/></svg>", null, null);
scene.Add(new DrawVectorImage(viewport, stroked, viewport));
using var unsupported = RenderPlan.Create(scene, viewport, 1, null, null, null);
using var unsupportedDocument = new DocumentImage(unsupported, new Painter().CreateBitmapDevice());
var parent = new DisplayList();
parent.Add(new DrawVectorImage(viewport, unsupportedDocument, viewport));
using var unsupportedParent = RenderPlan.Create(parent, viewport, 1, null, null, null);
using var abandoned = host.Acquire(token);
var beforeRejection = host.Counters();
Reject<NotSupportedException>(() => abandoned.Render(mismatch, token));
Reject<NotSupportedException>(() => abandoned.Render(unsupported, token));
Reject<NotSupportedException>(() => abandoned.Render(unsupportedParent, token));
Require(beforeRejection == host.Counters(), "Rejected plan issued GPU work");
Reject<InvalidOperationException>(abandoned.Present);
abandoned.Render(second, token);
Reject<InvalidOperationException>(() => abandoned.Sample(held, token));
abandoned.Dispose();
Reject<ObjectDisposedException>(abandoned.Present);
Console.WriteLine("PASS: rejected foreign device, extent, unsupported pass and drawable reuse; abandoned after write");

using (var target = host.Acquire(token))
{
    target.Sample(held, token);
    using var sampled = target.Capture(token);
    using var original = await held.ExportAsync(token);
    Require(sampled.Rgba.AsSpan().SequenceEqual(original.Rgba), "Sample differs from retained version");
    Require(original.GetPixel(7, 9) == (23, 74, 159, 255) && original.GetPixel(14, 9) == (255, 255, 255, 255), "Wrong first frame");
    target.Present();
}

var releasedImage = held.View.Image;
var releasedVersion = held.Descriptor.Version;
held.Dispose();
using var recycled = await host.SubmitAsync(second, newer, token);
Require(recycled.View.Image == releasedImage && recycled.Descriptor.Version != releasedVersion, "Slot reuse lost version identity");

using (var lent = host.Acquire(token))
{
    lent.Render(second, token);
    using var direct = lent.Capture(token);
    lent.Present();
    host.Dispose();
    using var exported = await newer.ExportAsync(token);
    Require(direct.Rgba.AsSpan().SequenceEqual(exported.Rgba), "Direct replay differs from leased texture");
    Require(exported.GetPixel(7, 9) == (199, 83, 5, 255) && exported.GetPixel(0, 3) == (23, 74, 159, 255), "Wrong paint order");
    using var cpu = await new Painter().CreateBitmapDevice().SubmitAsync(second, null, token);
    Require(cpu.View.Rgba.Span.SequenceEqual(exported.Rgba), "Transformed clip differs from ImageSharp CPU");
}

Require(host.Captures == 5, "Unexpected readback count");
Require(host.Counters().ReadBytes == 5UL * (ulong)first.Extent.RgbaLength, "Unexpected image-to-buffer traffic");
Console.WriteLine("PASS: sampled and direct drawable captures match completed leases, including export after host disposal");

using var renderer = new VulkanHost(first.Extent);
await PixelChecks.RunAsync(CaptureAsync, token);

await using (var page = new PageSession(new ManualPageClock(), new RenderOptions(new ViewportSize(31, 19))))
using (var output = page.CreateOutput(renderer, static (_, _) => ValueTask.FromResult(true)))
{
    var html = """
        <style>
        body{margin:0}iframe{display:block;border:0;width:20px;height:10px;filter:invert(100%)}
        aside{position:absolute;left:0;top:0;width:5px;height:10px;backdrop-filter:invert(100%)}
        div{position:absolute;left:20px;top:0;width:10px;height:10px;transform-style:preserve-3d}
        i,b{position:absolute;inset:0;background:red;transform:rotateY(45deg)}
        b{background:blue;transform:rotateY(-45deg)}
        </style>
        <iframe srcdoc="<body style='margin:0'><svg width='10' height='10' style='display:block;mask-image:linear-gradient(black,black)'><rect width='10' height='10' fill='red'/></svg><canvas style='position:absolute;top:0;left:10px' width='10' height='10'></canvas><script>const off=new OffscreenCanvas(10,10);const ctx=off.getContext('2d');ctx.fillStyle='blue';ctx.fillRect(0,0,10,10);const bitmap=off.transferToImageBitmap();document.querySelector('canvas').getContext('2d').drawImage(bitmap,0,0);bitmap.close()</script>"></iframe>
        <aside></aside><div><i></i><b></b></div>
        """;
    var loaded = await page.NavigateAsync("data:text/html," + Uri.EscapeDataString(html), token);
    Require(loaded.IsOk, "Nested page failed to load");
    await page.WhenLoadedAsync(token);
    var before = renderer.Counters();
    using var nestedFrame = await output.AcquireAsync(token);
    using var target = renderer.Acquire(token);
    target.Sample(nestedFrame, token);
    target.Present();
    var after = renderer.Counters();
    Require(after.ReadBytes == before.ReadBytes && after.SourceBytes - before.SourceBytes == 400,
        $"Nested composition transferred {after.SourceBytes - before.SourceBytes} source bytes or requested readback");
    using var exported = await nestedFrame.ExportAsync(token);
    using var cpu = await page.BitmapOutput.AcquireAsync(token);
    using var expected = await cpu.ExportAsync(token);
    foreach (var x in new[] { 2, 7, 15, 23, 27 })
    {
        Require(exported.GetPixel(x, 4) == expected.GetPixel(x, 4), $"Nested pixel {x}: {exported.GetPixel(x, 4)} vs {expected.GetPixel(x, 4)}");
    }

    Require(exported.GetPixel(2, 4) == (255, 0, 0, 255) && exported.GetPixel(7, 4) == (0, 255, 255, 255)
        && exported.GetPixel(15, 4) == (255, 255, 0, 255) && exported.GetPixel(23, 4) != exported.GetPixel(27, 4),
        "Missing backdrop, filtered child or split plane");
    Console.WriteLine("PASS: nested masked SVG, transferred canvas, filter, backdrop and split planes; 400 source bytes, no readback");
}

await using (var page = new PageSession(new ManualPageClock(), new RenderOptions(new ViewportSize(31, 19))))
using (var failing = new VulkanHost(first.Extent))
using (var output = page.CreateOutput(failing, static (_, _) => ValueTask.FromResult(true)))
{
    var html = """
        <style>body{margin:0}canvas{display:block;filter:invert(100%)}</style>
        <canvas width=31 height=19></canvas>
        <script>const ctx=document.querySelector('canvas').getContext('2d');ctx.fillStyle='red';ctx.fillRect(0,0,31,19)</script>
        """;
    var loaded = await page.NavigateAsync("data:text/html," + Uri.EscapeDataString(html), token);
    Require(loaded.IsOk, "Canvas page failed to load");
    await page.WhenLoadedAsync(token);
    using var old = await output.AcquireAsync(token);
    failing.LoseNextSubmission();
    using (var drawable = failing.Acquire(token))
    {
        Reject<RenderDeviceLostException>(() => drawable.Sample(old, token));
    }

    Require(failing.IsLost && await output.NeedsRenderAsync(token), "An accepted texture survived device loss");
    Reject<RenderDeviceLostException>(() => old.ExportAsync(token).AsTask().GetAwaiter().GetResult());
    Require(failing.Counters().ReadBytes == 0, "A lost image requested readback");
    using var replacement = page.CreateOutput(renderer, static (_, _) => ValueTask.FromResult(true));
    var before = renderer.Counters();
    using var restored = await replacement.AcquireAsync(token);
    var after = renderer.Counters();
    Require(after.ReadBytes == before.ReadBytes && after.SourceBytes - before.SourceBytes == (ulong)first.Extent.RgbaLength,
        "Expected only the original canvas upload during recovery");
    using var pixels = await restored.ExportAsync(token);
    Require(pixels.GetPixel(30, 18) == (0, 255, 255, 255), "Recovery lost the filtered canvas");
    Console.WriteLine("PASS: controlled queue loss rejected old export and replayed the filtered canvas on a new device");
}

Console.WriteLine($"Comparison and recovery host: peak layer buffer {renderer.PeakLayerBytes} bytes, {renderer.Captures} explicit reads, {renderer.Counters().ReadBytes} readback bytes");

async Task<byte[]> CaptureAsync(RenderPlan plan, string name, ulong uploads, CancellationToken cancellationToken)
{
    var before = renderer.Counters();
    using var lease = await renderer.SubmitAsync(plan, null, cancellationToken);
    using var target = renderer.Acquire(cancellationToken);
    target.Render(plan, cancellationToken);
    var after = renderer.Counters();
    Require(after.ReadBytes == before.ReadBytes && after.SourceBytes - before.SourceBytes == 2 * uploads, $"Unexpected transfer: {name}");
    using var direct = target.Capture(cancellationToken);
    target.Present();
    using var actual = await lease.ExportAsync(cancellationToken);
    Require(direct.Rgba.AsSpan().SequenceEqual(actual.Rgba), $"Direct replay mismatch: {name}");
    return actual.Rgba.ToArray();
}

static void Require(bool condition, string failure)
{
    if (!condition)
    {
        throw new InvalidOperationException(failure);
    }
}

static void Reject<TException>(Action operation) where TException : Exception
{
    try
    {
        operation();
    }
    catch (TException)
    {
        return;
    }

    throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
}
