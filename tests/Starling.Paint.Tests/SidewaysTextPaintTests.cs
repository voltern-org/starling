// SPDX-License-Identifier: Apache-2.0
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Spec;

namespace Starling.Paint.Tests;

[TestClass]
public sealed class SidewaysTextPaintTests
{
    [TestMethod]
    [Spec("css-writing-modes-3", "https://www.w3.org/TR/css-writing-modes-3/#text-orientation", section: "5.1")]
    public void Sideways_text_paints_down_the_fragment_column()
    {
        const string letters = "WWWWWW";
        var root = new BlockBox(style: null, element: null);
        var text = new TextBox(letters, style: null);
        text.Fragments.Add(new TextFragment(letters, 20, 10, 20, 100, 16) { Sideways = true });
        root.AppendChild(text);

        using var image = new Painter().PaintLaidOut(root, new Size(125, 125), scrollState: null);
        var deepColumnInk = 0;
        var outsideColumnInk = 0;
        var rgba = image.Rgba;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                var offset = (y * image.Width + x) * 4;
                if (rgba[offset] >= 128 || rgba[offset + 3] < 128)
                {
                    continue;
                }

                if (x is >= 20 and < 40 && y >= 65)
                {
                    deepColumnInk++;
                }

                if (x >= 40)
                {
                    outsideColumnInk++;
                }
            }
        }

        Assert.IsGreaterThan(0, deepColumnInk);
        Assert.AreEqual(0, outsideColumnInk);
    }
}
