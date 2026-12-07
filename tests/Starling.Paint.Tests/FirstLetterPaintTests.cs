// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Css.PropertiesValues;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Paint.DisplayList;
using Starling.Spec;

namespace Starling.Paint.Tests;

[TestClass]
public sealed class FirstLetterPaintTests
{
    [TestMethod]
    [Spec("css-pseudo-4", "https://www.w3.org/TR/css-pseudo-4/#first-letter-pseudo")]
    [DataRow(")T)est", ")T)", DisplayName = "Include surrounding punctuation")]
    [DataRow("  «A\u0301!»b", "«A\u0301!»", DisplayName = "Keep combining marks with the first letter")]
    [DataRow("95 days", "9", DisplayName = "Style the first digit")]
    [DataRow("<span>🙂.</span> day", "🙂.", DisplayName = "Keep a supplementary symbol and its punctuation")]
    [DataRow("<div>Hello</div><div>Later</div>", "H", DisplayName = "Use the first in-flow block child")]
    public void First_letter_changes_the_font_and_color_of_the_initial_text_only(string content, string expected)
    {
        var list = BuildList($"<article>{content}</article>", new Size(500, 300),
            "article::first-letter {color:red;font-size:36px}");
        var draws = list.Items.OfType<DrawText>().ToArray();

        string.Concat(draws.Where(draw => draw.Color.R == 255 && draw.Color.G == 0).Select(draw => draw.Text))
            .Should().Be(expected);
        string.Concat(draws.Where(draw => draw.FontSize == 36).Select(draw => draw.Text)).Should().Be(expected);
    }

    [TestMethod]
    [Spec("css-pseudo-4", "https://www.w3.org/TR/css-pseudo-4/#first-letter-application")]
    public void First_letter_selects_generated_text_and_stops_at_a_forced_break()
    {
        var list = BuildList("<section>Here</section><p><br>Later</p>", new Size(500, 300), """
            section::before { content: "Note " }
            section::first-letter, p::first-letter { color:red }
            """);

        string.Concat(list.Items.OfType<DrawText>().Where(draw => draw.Color.R == 255 && draw.Color.G == 0)
            .Select(draw => draw.Text)).Should().Be("N");
    }

    [TestMethod]
    [Spec("css-pseudo-4", "https://www.w3.org/TR/css-pseudo-4/#first-letter-pseudo")]
    public void An_initial_letter_occupies_the_same_line_space_as_a_styled_inline()
    {
        const string properties = "{color:green;font-size:36px;line-height:2}";
        var actual = BuildList("<p>)T)est</p>", new Size(500, 300), "p:first-letter " + properties);
        var expected = BuildList("<p><span>)T)</span>est</p>", new Size(500, 300), "span " + properties);

        actual.Items.OfType<DrawText>().Select(draw => (draw.Text, draw.X, draw.BaselineY, draw.FontSize, draw.Color))
            .Should().Equal(expected.Items.OfType<DrawText>().Select(draw => (draw.Text, draw.X, draw.BaselineY, draw.FontSize, draw.Color)));
    }

    private static DisplayList.DisplayList BuildList(string html, Size viewport, string css)
    {
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(css, StyleOrigin.Author));
        var engine = new LayoutEngine(style, DefaultTextMeasurer.Instance);
        return new DisplayListBuilder().Build(engine.LayoutDocument(HtmlParser.Parse(html), viewport));
    }
}
