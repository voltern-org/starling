// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint.DisplayList;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Paint.Tests;

[TestClass]
public sealed class BitmapRenderDeviceTests
{
    private static readonly Rect Viewport = new(4, 9, 12, 8);
    private static readonly Rect Damage = new(5, 10, 5, 3);

    [TestMethod]
    public async Task Exclusive_patch_matches_full_replay_at_fractional_scale_and_scroll_offset()
    {
        var device = new Painter().CreateBitmapDevice();
        using var blank = RenderPlan.Create(new PaintList(), Viewport, 1.5f, null, null, null);
        using var previous = await device.SubmitAsync(blank, null, CancellationToken.None);
        var original = previous.Descriptor.Version;
        using var update = Red(Damage, original);
        using var patched = await device.SubmitAsync(update, previous, CancellationToken.None);
        using var full = await device.SubmitAsync(update, null, CancellationToken.None);

        patched.Descriptor.Version.Should().NotBe(original);
        patched.View.Rgba.Span.SequenceEqual(full.View.Rgba.Span).Should().BeTrue();
        using var bitmap = await patched.ExportAsync(CancellationToken.None);
        bitmap.GetPixel(2, 2).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
        bitmap.GetPixel(14, 8).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255));
    }

    [TestMethod]
    public async Task Stale_base_replays_pixels_outside_damage_without_consuming_the_previous_lease()
    {
        var device = new Painter().CreateBitmapDevice();
        using var blank = RenderPlan.Create(new PaintList(), Viewport, 1.5f, null, null, null);
        using var previous = await device.SubmitAsync(blank, null, CancellationToken.None);
        using var update = Red(Viewport, ImageVersion.Create());
        using var next = await device.SubmitAsync(update, previous, CancellationToken.None);
        using var bitmap = await next.ExportAsync(CancellationToken.None);

        bitmap.GetPixel(14, 8).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
        previous.View.Rgba.Span[1].Should().Be(255);
    }

    [TestMethod]
    public async Task Retained_reader_can_export_original_pixels_after_a_matching_update()
    {
        var device = new Painter().CreateBitmapDevice();
        using var blank = RenderPlan.Create(new PaintList(), Viewport, 1.5f, null, null, null);
        using var previous = await device.SubmitAsync(blank, null, CancellationToken.None);
        using var reader = previous.Retain();
        using var update = Red(Damage, previous.Descriptor.Version);
        using var next = await device.SubmitAsync(update, previous, CancellationToken.None);
        using var before = await reader.ExportAsync(CancellationToken.None);
        using var after = await next.ExportAsync(CancellationToken.None);

        before.GetPixel(2, 2).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255));
        after.GetPixel(2, 2).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
    }

    private static RenderPlan Red(Rect bounds, ImageVersion damageBase)
    {
        var list = new PaintList();
        list.Add(new FillRect(bounds, CssColor.FromSrgb(1, 0, 0), FillRectPixelAlignment.Preserve));
        return RenderPlan.Create(list, Viewport, 1.5f, null, Damage, damageBase);
    }
}
