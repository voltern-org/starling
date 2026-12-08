// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Values;
using Starling.Layout.Text;
using Starling.Paint.DisplayList;
using LayoutRect = Starling.Layout.Rect;
using LayoutSize = Starling.Layout.Size;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Paint.Tests;

[TestClass]
public sealed class PaintDisplayListTests
{
    [TestMethod]
    public void A_caller_built_list_paints_its_rectangle_and_text()
    {
        var list = new PaintList();
        list.Add(new FillRect(new LayoutRect(10, 10, 40, 20), new CssColor(255, 0, 0), FillRectPixelAlignment.SnapToDevicePixels));
        list.Add(new DrawText
        {
            Text = "Bookmarks",
            X = 10,
            BaselineY = 70,
            FontSize = 16,
            Color = new CssColor(0, 0, 255),
            Font = FontSpec.Default,
        });

        using var bitmap = new Painter().PaintDisplayList(list, new LayoutSize(200, 100), scale: 1);

        bitmap.Width.Should().Be(200);
        bitmap.Height.Should().Be(100);
        BitmapPixels.CountExact(bitmap, 255, 0, 0).Should().Be(40 * 20);
        BitmapPixels.CountBluish(bitmap).Should().BeGreaterThan(0);
    }

    [TestMethod]
    public void Scale_multiplies_the_bitmap_and_what_it_shows()
    {
        var list = new PaintList();
        list.Add(new FillRect(new LayoutRect(10, 10, 40, 20), new CssColor(255, 0, 0), FillRectPixelAlignment.SnapToDevicePixels));

        using var bitmap = new Painter().PaintDisplayList(list, new LayoutSize(200, 100), scale: 2);

        bitmap.Width.Should().Be(400);
        bitmap.Height.Should().Be(200);
        BitmapPixels.CountExact(bitmap, 255, 0, 0).Should().Be(80 * 40);
    }
}
