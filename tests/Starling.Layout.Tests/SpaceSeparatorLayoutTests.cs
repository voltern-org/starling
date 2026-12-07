// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Css.PropertiesValues;
using Starling.Html;
using Starling.Layout.Box;
using Starling.Layout.Inline;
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

    [TestMethod]
    public void Hanging_ideographic_space_retains_the_inline_background_before_a_break()
    {
        var root = LayoutRoot("<div style='width:15px'><span style='background:green'>X&#x3000;<br>X</span></div>");
        var inline = Descendants(root).OfType<InlineBox>().Single(box => box.Element?.LocalName == "span");
        var borders = new List<InlineBoxFragment>();
        InlineBoxFragments.Collect(inline, inline.Metrics!, borders);

        borders.Should().HaveCount(2);
        borders[0].BorderBox.Width.Should().BeGreaterThan(15);
        borders[1].BorderBox.Width.Should().BeLessThan(15);
    }

    [TestMethod]
    public void Preserved_separator_extends_preformatted_max_content_width()
    {
        var root = LayoutRoot("<div id='test' style='width:max-content;white-space:pre'>X&#x3000;</div>");
        var box = Descendants(root).Single(box => box.Element?.GetAttribute("id") == "test");
        var text = Descendants(box).OfType<TextBox>().Single();
        var last = text.Fragments.Last();
        (last.X + last.Width).Should().BeApproximately(box.Frame.Width, 0.01);
    }

    [TestMethod]
    [DataRow(" ", DisplayName = "Collapsible space")]
    [DataRow("&#x1680;", DisplayName = "Trailing Ogham space")]
    public void Terminal_collapsible_whitespace_does_not_extend_an_inline_border_box(string space)
    {
        var root = LayoutRoot($"<div><span style='background:green'>X{space}</span></div>");
        var inline = Descendants(root).OfType<InlineBox>().Single(box => box.Element?.LocalName == "span");
        var word = inline.Children.OfType<TextBox>().Single().Fragments.Single(f => f.Text == "X");
        var borders = new List<InlineBoxFragment>();
        InlineBoxFragments.Collect(inline, inline.Metrics!, borders);
        borders.Single().BorderBox.Width.Should().BeApproximately(word.Width, 0.01);
    }

    [TestMethod]
    [DataRow("max-content", false, DisplayName = "Max-content keeps spaces at the block end")]
    [DataRow("max-content", true, DisplayName = "Max-content keeps spaces before a forced break")]
    [DataRow("min-content", false, DisplayName = "Min-content fits the word with trailing spaces hanging")]
    public void Pre_wrap_intrinsic_width_depends_on_the_probe(string sizing, bool lineBreak)
    {
        var root = LayoutRoot($"""
            <div id="control" style="width:max-content;white-space:pre">XX  </div>
            <div id="word" style="width:max-content">XX</div>
            <div id="target" style="width:{sizing};white-space:pre-wrap">XX  {(lineBreak ? "<br>X" : "")}</div>
            """);
        var boxes = Descendants(root).Where(box => box.Element?.GetAttribute("id") is not null)
            .ToDictionary(box => box.Element!.GetAttribute("id")!, box => box.Frame.Width);

        boxes["control"].Should().BeGreaterThan(boxes["word"]);
        boxes["target"].Should().BeApproximately(boxes[sizing == "max-content" ? "control" : "word"], 0.01);
    }

    [TestMethod]
    public void Fitting_part_of_a_conditional_hanging_sequence_affects_alignment()
    {
        const string text = "X&#x3000;&#x3000;<span style='white-space:pre-wrap'>  </span>";
        var measure = Layout($"<div>{text}</div>").ToArray();
        var preserved = measure.Single(f => f.Text == "  ");
        var width = (preserved.X + preserved.Width / 2).ToString(System.Globalization.CultureInfo.InvariantCulture);

        var fragments = Layout($"<div style='text-align:right;width:{width}px'>{text}</div>");
        fragments.Single(f => f.Text == "X").X.Should().BeApproximately(0, 0.01);
    }

    private static IEnumerable<Box.Box> Descendants(Box.Box box)
        => new[] { box }.Concat(box.Children.SelectMany(Descendants));

    private static IEnumerable<TextFragment> Layout(string html)
    {
        return Fragments(LayoutRoot(html));

        static IEnumerable<TextFragment> Fragments(Box.Box box)
            => box is TextBox text ? text.Fragments : box.Children.SelectMany(Fragments);
    }

    private static BlockBox LayoutRoot(string html)
        => new LayoutEngine(new StyleEngine(new CustomPropertyRegistry())).LayoutDocument(
            HtmlParser.Parse("<body style='margin:0;font:20px/1 monospace'>" + html), new Size(400, 400));
}
