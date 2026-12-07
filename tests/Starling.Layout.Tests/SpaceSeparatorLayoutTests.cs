// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Css.PropertiesValues;
using Starling.Html;
using Starling.Layout.Box;
using Starling.Spec;

namespace Starling.Layout.Tests;

[TestClass]
[Spec("css-text-3", "https://drafts.csswg.org/css-text-3/#white-space-phase-2")]
public sealed class SpaceSeparatorLayoutTests
{
    [TestMethod]
    [DataRow("normal", "&#x3000;", false, DisplayName = "Ideographic space hangs under normal wrapping")]
    [DataRow("nowrap", "&#x2003;", false, DisplayName = "Em space hangs under nowrap")]
    [DataRow("break-spaces", "&#x2003;", true, DisplayName = "Em space contributes under break spaces")]
    public void Final_space_separator_has_an_advance_and_can_hang(string mode, string separator, bool contributes)
    {
        var fragments = Layout($"<div style='width:100px;text-align:right;white-space:{mode}'>X{separator}</div>");
        var referenceStart = Layout($"<div style='width:100px;text-align:right;white-space:{mode}'>X</div>").First().X;
        var text = fragments.First(f => f.Text.StartsWith('X'));
        if (contributes)
        {
            text.X.Should().BeLessThan(referenceStart);
            var last = fragments.Last();
            (last.X + last.Width).Should().BeApproximately(100, 0.01);
        }
        else
        {
            text.X.Should().BeApproximately(referenceStart, 0.01);
            var last = fragments.Last();
            (last.X + last.Width).Should().BeGreaterThan(100);
        }
    }

    [TestMethod]
    public void Overflowing_ideographic_spaces_remain_on_the_line_at_a_soft_wrap()
    {
        var fragments = Layout("<div style='width:15px'>X<span>&#x3000;&#x3000;</span>X</div>");
        var words = fragments.Where(f => f.Text == "X").ToArray();
        var spaces = fragments.Where(f => f.Text.All(c => c == '\u3000')).ToArray();
        string.Concat(spaces.Select(f => f.Text)).Should().Be("\u3000\u3000");
        words.Should().HaveCount(2);
        (spaces[^1].X + spaces[^1].Width).Should().BeGreaterThan(15);
        spaces.Should().OnlyContain(space => space.Y == words[0].Y);
        words[1].Y.Should().BeGreaterThan(words[0].Y);
    }

    private static IEnumerable<TextFragment> Layout(string html)
    {
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry())).LayoutDocument(
            HtmlParser.Parse("<body style='margin:0;font:20px/1 monospace'>" + html), new Size(400, 400));
        return Fragments(root);

        static IEnumerable<TextFragment> Fragments(Box.Box box)
            => box is TextBox text ? text.Fragments : box.Children.SelectMany(Fragments);
    }
}
