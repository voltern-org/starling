using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Html;
using Starling.Layout.Box;
using Starling.Spec;
using Starling.Css.PropertiesValues;

namespace Starling.Layout.Tests;

/// <summary>
/// Behavioral coverage for CSS Text Module Level 3 inline properties applied by
/// <see cref="Starling.Layout.Inline.InlineLayout"/>: <c>white-space</c> (plus
/// the <c>white-space-collapse</c> + <c>text-wrap</c> longhands),
/// <c>text-transform</c>, <c>letter-spacing</c>, <c>word-spacing</c>,
/// <c>text-indent</c>, <c>tab-size</c>, <c>overflow-wrap</c>, and
/// <c>word-break</c>.
/// </summary>
[TestClass]
public sealed class CssText3InlineTests
{
    private static BlockBox Layout(string html, Size viewport)
        => new LayoutEngine(new StyleEngine(new CustomPropertyRegistry())).LayoutDocument(HtmlParser.Parse(html), viewport);

    private static List<TextFragment> Fragments(Box.Box root)
    {
        var result = new List<TextFragment>();
        Recurse(root);
        return result;

        void Recurse(Box.Box b)
        {
            if (b is TextBox tb)
            {
                result.AddRange(tb.Fragments);
            }

            foreach (var c in b.Children)
            {
                Recurse(c);
            }
        }
    }

    private static int LineCount(IEnumerable<TextFragment> frags)
        => frags.Select(f => Math.Round(f.Y, 2)).Distinct().Count();

    // ---- white-space ------------------------------------------------------

    [TestMethod]
    [Spec("css-text-4", "https://www.w3.org/TR/css-text-4/#text-wrap-style", section: "7.1")]
    [DataRow("text-wrap:balance", 1, DisplayName = "Shorthand")]
    [DataRow("text-wrap-style:balance", 1, DisplayName = "Longhand")]
    [DataRow("text-wrap:balance", 2, DisplayName = "Forced break")]
    [DataRow("text-wrap:balance", 4, DisplayName = "Line limit applies to each forced group")]
    public void Balance_preserves_line_count_and_alignment_width(string declaration, int groupCount)
    {
        var words = string.Join("<br>", Enumerable.Repeat("aaaa aa aa aa", groupCount));
        var root = Layout($$"""
            <body style="margin:0;font:16px/20px Arial">
              <div style="width:80px;text-align:right;{{declaration}}">{{words}}</div>
            </body>
            """, new Size(400, 200));

        var lines = Fragments(root).Where(static f => f.Text != " ").GroupBy(static f => f.Y).ToArray();
        lines.Length.Should().Be(groupCount * 2);
        foreach (var line in lines)
        {
            line.Should().HaveCount(2);
            line.Max(static fragment => fragment.X + fragment.Width).Should().BeApproximately(80, 0.01);
        }
    }

    [TestMethod]
    [Spec("css-text-4", "https://www.w3.org/TR/css-text-4/#text-wrap-style", section: "7.1")]
    [DataRow("dd")]
    [DataRow("dddd")]
    public void Balance_can_move_a_word_without_shortening_every_line(string lastWord)
    {
        var root = Layout($$"""
            <body style="margin:0;font:16px/20px monospace">
              <div style="width:90px;text-wrap:balance">aa aaaaaaaa bbbb cccc {{lastWord}}</div>
            </body>
            """, new Size(400, 200));

        var lines = Fragments(root).Where(static f => f.Text != " ").GroupBy(static f => f.Y)
            .Select(static line => string.Join(" ", line.Select(static f => f.Text)));
        lines.Should().Equal("aa aaaaaaaa", "bbbb", "cccc " + lastWord);
    }

    [TestMethod]
    [Spec("css-text-4", "https://www.w3.org/TR/css-text-4/#text-wrap-style", section: "7.1")]
    [DataRow("left")]
    [DataRow("right")]
    public void Balance_equalizes_space_left_after_float_intrusion(string side)
    {
        var root = Layout($$"""
            <body style="margin:0;font:20px/30px monospace">
              <div style="width:270px;text-wrap:balance"><div style="float:{{side}};width:107px;height:56px"></div>111 22 33 444 555 666 7777 888 9999</div>
            </body>
            """, new Size(400, 200));

        var lines = Fragments(root).Where(static f => f.Text != " ").GroupBy(static f => f.Y)
            .Select(static line => string.Join(" ", line.Select(static f => f.Text)));
        lines.Should().Equal("111 22 33", "444 555", "666 7777 888 9999");
    }

    [TestMethod]
    [Spec("css-text-4", "https://www.w3.org/TR/css-text-4/#text-wrap-style", section: "7.1")]
    public void Balance_uses_visible_content_and_ellipsis_width_after_clamping()
    {
        var root = Layout("""
            <body style="margin:0;font:16px/20px monospace">
              <div style="width:68px;text-wrap:balance;display:-webkit-box;-webkit-box-orient:vertical;
                          -webkit-line-clamp:3;overflow:hidden">1 2 3 4 5 6 7 8 9 unbreakable stuff</div>
            </body>
            """, new Size(400, 200));

        var lines = Fragments(root).Where(static f => f.Text != " ").GroupBy(static f => f.Y)
            .Select(static line => string.Join(" ", line.Select(static f => f.Text)));
        lines.Should().Equal("1 2 3", "4 5 6", "7 8 9 …");
    }

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#valdef-white-space-pre", section: "3")]
    public void Preformatted_text_overflows_its_line_beside_a_float_without_retrying()
    {
        var root = Layout("""
            <body style="margin:0;font:16px/20px sans-serif">
              <div style="float:left;width:40px;height:40px"></div>
              <div style="white-space:pre;width:70px">abcdefgh</div>
            </body>
            """, new Size(400, 600));

        var word = Fragments(root).Single(static f => f.Text == "abcdefgh");
        word.X.Should().BeApproximately(40, 0.01);
        word.Y.Should().BeApproximately(0, 0.01);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visuren.html#line-box", section: "9.4.2")]
    [DataRow("<div style='position:absolute'></div><div style='float:left; width:40px; height:20px'></div>", DisplayName = "Out-of-flow siblings")]
    [DataRow("<div style='height:0'></div>", DisplayName = "In-flow block between lines")]
    public void An_empty_line_after_a_trailing_br_does_not_separate_blocks(string siblings)
    {
        var root = Layout($"""
            <body style="margin:0;font:15px/20px serif"><div>A<br>{siblings}B</div></body>
            """, new Size(400, 200));
        var outer = root.Children.Single().Children.Single();
        var lines = outer.Children.OfType<AnonymousBlockBox>()
            .SelectMany(box => Fragments(box).Select(fragment => (fragment.Text, Top: box.Frame.Y + fragment.Y)))
            .ToDictionary(fragment => fragment.Text, fragment => fragment.Top);

        lines["A"].Should().BeApproximately(0, 0.01);
        lines["B"].Should().BeApproximately(20, 0.01);
    }

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#white-space-phase-2", section: "4.1.2")]
    [DataRow("normal", false, false, false, DisplayName = "Collapsed spaces without floats")]
    [DataRow("normal", true, false, false, DisplayName = "Collapsed spaces beside a right float")]
    [DataRow("pre-wrap", true, false, true, DisplayName = "Preserved spaces at the block end")]
    [DataRow("pre-wrap", true, true, true, DisplayName = "Preserved spaces before a forced break")]
    [DataRow("pre", true, false, true, DisplayName = "Preserved spaces in pre")]
    [DataRow("break-spaces", true, false, true, DisplayName = "Preserved spaces in break-spaces")]
    public void Right_alignment_accounts_for_the_white_space_mode_at_line_end(
        string mode, bool shapedFloat, bool forcedBreak, bool spaceContributes)
    {
        const string Float = """<div style="float:right; width:100px; height:50px; shape-outside:inset(0 0 0 40px)"></div>""";
        var root = Layout($$"""
            <body style="margin:0">
              <div style="width:200px;text-align:right">{{(shapedFloat ? Float : "")}}<span style="white-space:{{mode}}">X </span>{{(forcedBreak ? "<br>" : "")}}</div>
            </body>
            """, new Size(400, 600));

        var fragments = Fragments(root);
        var final = spaceContributes ? fragments.Last(f => f.Text == " ") : fragments.Single(f => f.Text == "X");
        (final.X + final.Width).Should().BeApproximately(shapedFloat ? 140 : 200, 0.01);
    }

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#white-space-phase-2", section: "4.1.2")]
    public void Pre_wrap_space_at_a_soft_break_does_not_shift_right_aligned_text()
    {
        var root = Layout("""
            <body style="margin:0;font:20px/1 monospace">
              <div style="width:30px;text-align:right;white-space:pre-wrap">XX XX</div>
            </body>
            """, new Size(400, 600));

        var words = Fragments(root).Where(f => f.Text == "XX").ToArray();
        words.Should().HaveCount(2);
        words[0].Y.Should().BeLessThan(words[1].Y);
        (words[0].X + words[0].Width).Should().BeApproximately(30, 0.01);
    }

    [TestMethod]
    public void WhiteSpace_normal_collapses_runs_and_newlines_onto_one_line()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"white-space:normal\">a  b\nc</p></body>",
            new Size(2000, 600));

        var frags = Fragments(root);
        LineCount(frags).Should().Be(1, "white-space:normal collapses the newline and the double space");
        // No fragment should carry two consecutive spaces — they collapsed.
        frags.Should().NotContain(f => f.Text.Contains("  "));
    }

    [TestMethod]
    public void WhiteSpace_pre_preserves_double_space_and_breaks_at_newline()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"white-space:pre\">a  b\nc</p></body>",
            new Size(2000, 600));

        var frags = Fragments(root);
        // Forced break at \n → two lines.
        LineCount(frags).Should().Be(2, "white-space:pre keeps the forced newline");
        // A run of two preserved spaces survives as a space token.
        frags.Should().Contain(f => f.Text == "  ", "the double space is preserved");
    }

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#valdef-white-space-break-spaces")]
    [DataRow("white-space:break-spaces", "A  \n B", 100, "A  ", " B", DisplayName = "Shorthand preserves newline and adjacent spaces")]
    [DataRow("white-space-collapse:break-spaces", "A  \n B", 100, "A  ", " B", DisplayName = "Longhand preserves newline and adjacent spaces")]
    [DataRow("white-space:break-spaces", "A   B", 13, "A  ", " B", DisplayName = "Wrap inside a preserved run")]
    [DataRow("white-space:break-spaces", "A AA B", 23, "A ", "AA B", DisplayName = "Keep a word with its first following space")]
    [DataRow("white-space:pre;white-space-collapse:break-spaces;text-wrap:wrap", "A   B", 13, "A  ", " B", DisplayName = "Longhands override an earlier shorthand")]
    public void Break_spaces_preserves_text_and_wraps_after_each_space(
        string style, string text, int width, string firstLine, string secondLine)
    {
        var root = Layout($"<body style='margin:0;font-size:10px'><div style='{style};width:{width}px'>{text}</div></body>",
            new Size(200, 100));

        var lines = Fragments(root).GroupBy(fragment => fragment.Y)
            .Select(line => string.Concat(line.Select(fragment => fragment.Text)));
        lines.Should().Equal(firstLine, secondLine);
    }

    [TestMethod]
    public void WhiteSpace_pre_does_not_soft_wrap()
    {
        // A long line under a tiny viewport must stay on a single line (pre
        // disables soft wrapping) — only the forced break would split it.
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"white-space:pre\">aaaa bbbb cccc dddd eeee ffff</p></body>",
            new Size(40, 600));

        LineCount(Fragments(root)).Should().Be(1);
    }

    [TestMethod]
    public void WhiteSpace_pre_line_collapses_spaces_but_keeps_newlines()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"white-space:pre-line\">a  b\nc</p></body>",
            new Size(2000, 600));

        var frags = Fragments(root);
        LineCount(frags).Should().Be(2, "pre-line keeps the newline");
        frags.Should().NotContain(f => f.Text.Contains("  "), "pre-line still collapses runs of spaces");
    }

    [TestMethod]
    public void WhiteSpace_nowrap_keeps_text_on_one_line()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"white-space:nowrap\">the quick brown fox jumps over</p></body>",
            new Size(40, 600));

        LineCount(Fragments(root)).Should().Be(1, "nowrap suppresses soft wrapping");
    }

    [TestMethod]
    public void WhiteSpaceCollapse_preserve_longhand_preserves_double_space()
    {
        // Modern longhands without the legacy shorthand.
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"white-space-collapse:preserve; text-wrap:nowrap\">a  b</p></body>",
            new Size(2000, 600));

        Fragments(root).Should().Contain(f => f.Text == "  ");
    }

    [TestMethod]
    public void TextWrap_nowrap_longhand_suppresses_soft_wrap()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"text-wrap:nowrap\">the quick brown fox jumps over</p></body>",
            new Size(40, 600));

        LineCount(Fragments(root)).Should().Be(1);
    }

    [TestMethod]
    public void Pre_element_from_ua_sheet_preserves_whitespace()
    {
        // <pre> gets `white-space: pre` from the UA stylesheet; that must now
        // take effect end-to-end.
        var root = Layout(
            "<body style=\"margin:0\"><pre>a  b\nc</pre></body>",
            new Size(2000, 600));

        var frags = Fragments(root);
        LineCount(frags).Should().Be(2);
        frags.Should().Contain(f => f.Text == "  ");
    }

    // ---- text-transform ---------------------------------------------------

    [TestMethod]
    public void TextTransform_uppercase_uppercases_fragments()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"text-transform:uppercase\">hello world</p></body>",
            new Size(2000, 600));

        var words = Fragments(root).Where(f => !string.IsNullOrWhiteSpace(f.Text)).Select(f => f.Text).ToList();
        words.Should().Contain("HELLO");
        words.Should().Contain("WORLD");
    }

    [TestMethod]
    public void TextTransform_lowercase_lowercases_fragments()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"text-transform:lowercase\">HELLO World</p></body>",
            new Size(2000, 600));

        var words = Fragments(root).Where(f => !string.IsNullOrWhiteSpace(f.Text)).Select(f => f.Text).ToList();
        words.Should().Contain("hello");
        words.Should().Contain("world");
    }

    [TestMethod]
    public void TextTransform_capitalize_uppercases_word_starts()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"text-transform:capitalize\">hello world</p></body>",
            new Size(2000, 600));

        var words = Fragments(root).Where(f => !string.IsNullOrWhiteSpace(f.Text)).Select(f => f.Text).ToList();
        words.Should().Contain("Hello");
        words.Should().Contain("World");
    }

    [TestMethod]
    [Spec("css-text-3", "https://drafts.csswg.org/css-text-3/#text-transform-property", section: "2.1")]
    public void TextTransform_applies_to_button_text_including_inherit()
    {
        var root = Layout(
            """
            <body style="margin:0"><ul style="text-transform:uppercase">
            <li><button style="text-transform:inherit">Manage cookies</button></li>
            <li><button style="text-transform:lowercase">PLAIN</button></li>
            </ul></body>
            """,
            new Size(2000, 600));

        var texts = Fragments(root).Where(f => !string.IsNullOrWhiteSpace(f.Text)).Select(f => f.Text).ToList();
        texts.Should().ContainInOrder("MANAGE", "COOKIES");
        texts.Should().Contain("plain");
    }

    // ---- letter-spacing / word-spacing ------------------------------------

    [TestMethod]
    public void LetterSpacing_increases_run_width()
    {
        var baseRoot = Layout(
            "<body style=\"margin:0\"><p>aaaaaaaaaa</p></body>", new Size(2000, 600));
        var spacedRoot = Layout(
            "<body style=\"margin:0\"><p style=\"letter-spacing:5px\">aaaaaaaaaa</p></body>", new Size(2000, 600));

        var baseWidth = Fragments(baseRoot).Single(f => !string.IsNullOrWhiteSpace(f.Text)).Width;
        var spacedWidth = Fragments(spacedRoot).Single(f => !string.IsNullOrWhiteSpace(f.Text)).Width;

        // 10 letters × 5px extra = +50px.
        spacedWidth.Should().BeApproximately(baseWidth + 50, 0.5);
    }

    [TestMethod]
    public void WordSpacing_pushes_following_word_right()
    {
        var baseRoot = Layout(
            "<body style=\"margin:0\"><p>aa bb</p></body>", new Size(2000, 600));
        var spacedRoot = Layout(
            "<body style=\"margin:0\"><p style=\"word-spacing:30px\">aa bb</p></body>", new Size(2000, 600));

        double SecondWordX(BlockBox r) => Fragments(r)
            .Where(f => !string.IsNullOrWhiteSpace(f.Text))
            .OrderBy(f => f.X)
            .Last().X;

        SecondWordX(spacedRoot).Should().BeApproximately(SecondWordX(baseRoot) + 30, 0.5);
    }

    // ---- text-indent ------------------------------------------------------

    [TestMethod]
    public void TextIndent_offsets_first_line_start()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"font-size:16px; text-indent:2em\">hello</p></body>",
            new Size(2000, 600));

        var first = Fragments(root).Where(f => !string.IsNullOrWhiteSpace(f.Text)).OrderBy(f => f.X).First();
        first.X.Should().BeApproximately(32, 0.5, "2em at 16px font-size = 32px");
    }

    [TestMethod]
    public void TextIndent_only_indents_the_first_line()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"font-size:16px; text-indent:40px\">alpha beta gamma delta epsilon zeta</p></body>",
            new Size(120, 600));

        var frags = Fragments(root).Where(f => !string.IsNullOrWhiteSpace(f.Text)).ToList();
        LineCount(frags).Should().BeGreaterThan(1);
        var firstLineY = frags.Min(f => f.Y);
        var firstLineMinX = frags.Where(f => Math.Abs(f.Y - firstLineY) < 0.01).Min(f => f.X);
        var laterMinX = frags.Where(f => f.Y > firstLineY + 0.01).Min(f => f.X);
        firstLineMinX.Should().BeApproximately(40, 0.5);
        laterMinX.Should().BeLessThan(firstLineMinX);
    }

    // ---- tab-size ---------------------------------------------------------

    [TestMethod]
    public void TabSize_expands_tab_in_preserved_whitespace()
    {
        // Smaller tab-size → the word after the tab starts further left.
        var small = Layout(
            "<body style=\"margin:0\"><pre style=\"tab-size:2\">a\tb</pre></body>", new Size(2000, 600));
        var large = Layout(
            "<body style=\"margin:0\"><pre style=\"tab-size:16\">a\tb</pre></body>", new Size(2000, 600));

        double LastX(BlockBox r) => Fragments(r)
            .Where(f => !string.IsNullOrWhiteSpace(f.Text)).OrderBy(f => f.X).Last().X;

        LastX(large).Should().BeGreaterThan(LastX(small),
            "a larger tab-size pushes the post-tab content further right");
    }

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#text-align-property")]
    [DataRow("start", true, DisplayName = "An RTL line starts on the right")]
    [DataRow("end", false, DisplayName = "An RTL line ends on the left")]
    [DataRow("right", true, DisplayName = "Physical right is independent of direction")]
    [DataRow("left", false, DisplayName = "Physical left is independent of direction")]
    public void Logical_alignment_uses_the_inherited_paragraph_direction(string alignment, bool alignRight)
    {
        var root = Layout($"<body dir='rtl'><div style='width:100px;text-align:{alignment}'>abc</div></body>",
            new Size(200, 100));
        var word = Fragments(root).Single(fragment => fragment.Text == "abc");

        (alignRight ? word.X + word.Width : word.X).Should().BeApproximately(alignRight ? 100 : 0, 0.01);
    }

    // ---- overflow-wrap / word-break --------------------------------------

    [TestMethod]
    public void OverflowWrap_anywhere_breaks_a_long_token()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"overflow-wrap:anywhere\">aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa</p></body>",
            new Size(40, 600));

        LineCount(Fragments(root)).Should().BeGreaterThan(1, "an unbreakable token must break under overflow-wrap:anywhere");
    }

    [TestMethod]
    public void WordBreak_break_all_breaks_a_long_token()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"word-break:break-all\">aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa</p></body>",
            new Size(40, 600));

        LineCount(Fragments(root)).Should().BeGreaterThan(1);
    }

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#valdef-line-break-anywhere")]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#valdef-word-break-break-all")]
    [DataRow("word-break:break-all", "A AAA", 20, "A A|AA", DisplayName = "Use remaining line space for part of a word")]
    [DataRow("word-break:break-all", "AAA B", 20, "AA|A B", DisplayName = "Keep the last letter with its first preserved space")]
    [DataRow("line-break:anywhere", "AB).C", 13, "AB|).|C", DisplayName = "Permit breaks next to trailing punctuation")]
    [DataRow("line-break:anywhere", "A<span>BCD</span>", 20, "ABC|D", DisplayName = "Fill a line through an inline boundary")]
    [DataRow("line-break:anywhere", "AAA B", 20, "AAA| B", DisplayName = "Permit a break before the first preserved space")]
    [DataRow("line-break:anywhere", "A\u0301B", 8, "A\u0301|B", DisplayName = "Keep a combining mark with its letter")]
    public void Character_wrapping_uses_the_available_line_space(string style, string content, int width, string expected)
    {
        var root = Layout($"<div style='font-size:10px;width:{width}px;{style};white-space:break-spaces'>{content}</div>",
            new Size(200, 200));

        var lines = Fragments(root).GroupBy(fragment => fragment.Y)
            .Select(line => string.Concat(line.Select(fragment => fragment.Text)));
        lines.Should().Equal(expected.Split('|'));
    }

    [TestMethod]
    public void Default_does_not_break_a_long_token()
    {
        // Initial overflow-wrap:normal / word-break:normal keeps the token whole
        // even when it overflows (it overflows the line rather than breaking).
        var root = Layout(
            "<body style=\"margin:0\"><p>aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa</p></body>",
            new Size(40, 600));

        LineCount(Fragments(root)).Should().Be(1);
    }

    // ---- line breaking ----------------------------------------------------

    private static List<string> LineTexts(IEnumerable<TextFragment> frags)
        => [.. frags.GroupBy(f => Math.Round(f.Y, 2))
            .OrderBy(g => g.Key)
            .Select(g => string.Concat(g.OrderBy(f => f.X).Select(f => f.Text)).Trim())];

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#line-break-details", section: "5.1")]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#HY")]
    public void Soft_wrap_breaks_after_a_hyphen_between_letters()
    {
        // DefaultTextMeasurer at 16px: "well-" ≈ 41px, "known" ≈ 47px and
        // "co-op" ≈ 41px, so each fits a 60px line but no two of them do.
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"width:60px\">well-known co-op</p></body>",
            new Size(600, 600));

        LineTexts(Fragments(root)).Should().Equal("well-", "known", "co-op");
    }

    [TestMethod]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#LB25", section: "LB25")]
    public void Soft_wrap_keeps_a_minus_sign_with_its_digits()
    {
        // HY × NU holds for "-12" after a space. As in browsers, a hyphen
        // between a letter and a digit ("ab-12") still allows a break.
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"width:20px\">ab-12 x -12</p></body>",
            new Size(600, 600));

        LineTexts(Fragments(root)).Should().Equal("ab-", "12", "x", "-12");
    }

    // ---- CJK line breaking -------------------------------------------------
    //
    // DefaultTextMeasurer gives every CJK character 0.5em, so at 16px each is
    // 8px and a 40px line holds exactly five of them.

    private static List<double> LineExtents(IEnumerable<TextFragment> frags)
        => [.. frags.Where(f => !string.IsNullOrWhiteSpace(f.Text))
            .GroupBy(f => Math.Round(f.Y, 2))
            .OrderBy(g => g.Key)
            .Select(g => g.Max(f => f.X + f.Width) - g.Min(f => f.X))];

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#line-break-details", section: "5.1")]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#ID", section: "ID")]
    public void Soft_wrap_breaks_between_ideographs_without_spaces()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"width:40px\">一二三四五六七八九十百千万億兆</p></body>",
            new Size(600, 600));

        var frags = Fragments(root);
        LineTexts(frags).Should().Equal("一二三四五", "六七八九十", "百千万億兆");
        LineExtents(frags).Should().AllSatisfy(w => w.Should().BeLessThanOrEqualTo(40.01));
    }

    [TestMethod]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#ID", section: "ID")]
    public void Soft_wrap_between_supplementary_ideographs_keeps_surrogate_pairs_whole()
    {
        // The measurer counts UTF-16 units, so each U+2000B is 16px here.
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"width:40px\">𠀋𠀋𠀋𠀋𠀋</p></body>",
            new Size(600, 600));

        var frags = Fragments(root);
        LineTexts(frags).Should().Equal("𠀋𠀋", "𠀋𠀋", "𠀋");
        frags.Should().AllSatisfy(f => char.IsLowSurrogate(f.Text[0]).Should().BeFalse());
    }

    [TestMethod]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#ID", section: "ID")]
    public void Soft_wrap_breaks_between_kana()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"width:40px\">あいうえおカキクケコさしすせそ</p></body>",
            new Size(600, 600));

        var frags = Fragments(root);
        LineTexts(frags).Should().Equal("あいうえお", "カキクケコ", "さしすせそ");
        LineExtents(frags).Should().AllSatisfy(w => w.Should().BeLessThanOrEqualTo(40.01));
    }

    [TestMethod]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#ID", section: "ID")]
    public void Soft_wrap_breaks_between_hangul_syllables_under_word_break_normal()
    {
        // UAX #14 gives Hangul syllables classes H2/H3, which break like ID.
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"width:40px\">가나다라마바사아자차</p></body>",
            new Size(600, 600));

        LineTexts(Fragments(root)).Should().Equal("가나다라마", "바사아자차");
    }

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#line-break-details", section: "5.1")]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#LB13", section: "LB13")]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#LB21", section: "LB21")]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#LB1", section: "LB1")]
    [DataRow("一二三四五。六七", "。")]
    [DataRow("一二三四五、六七", "、")]
    [DataRow("一二三四五」六七", "」")]
    [DataRow("一二三四五）六七", "）")]
    [DataRow("アイウエオーカキ", "ー")]
    [DataRow("あいうえおっかき", "っ")]
    [DataRow("一二三四五！六七", "！")]
    public void No_line_starts_with_a_closing_or_small_kana_character(string text, string forbiddenStart)
    {
        // The sixth character is the first one that does not fit, so a break
        // before it would start a line with a character UAX #14 forbids there.
        // The fifth character moves down with it instead.
        var root = Layout(
            $"<body style=\"margin:0\"><p style=\"width:40px\">{text}</p></body>",
            new Size(600, 600));

        var lines = LineTexts(Fragments(root));
        lines.Should().Equal(text[..4], text[4..]);
        lines.Should().NotContain(l => l.StartsWith(forbiddenStart, StringComparison.Ordinal));
    }

    [TestMethod]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#LB14", section: "LB14")]
    [DataRow("一二三四「五六」", "「")]
    [DataRow("一二三四（五六）", "（")]
    public void No_line_ends_with_an_opening_bracket(string text, string forbiddenEnd)
    {
        var root = Layout(
            $"<body style=\"margin:0\"><p style=\"width:40px\">{text}</p></body>",
            new Size(600, 600));

        var lines = LineTexts(Fragments(root));
        lines.Should().Equal(text[..4], text[4..]);
        lines.Should().NotContain(l => l.EndsWith(forbiddenEnd, StringComparison.Ordinal));
    }

    [TestMethod]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#LB31", section: "LB31")]
    public void Soft_wrap_breaks_between_closing_and_opening_corner_brackets()
    {
        // 「はい」 is 32px and 「いいえ」 is 40px, so they cannot share a line.
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"width:40px\">「はい」「いいえ」</p></body>",
            new Size(600, 600));

        LineTexts(Fragments(root)).Should().Equal("「はい」", "「いいえ」");
    }

    [TestMethod]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#AL", section: "AL")]
    public void Latin_word_inside_cjk_text_stays_whole()
    {
        // "hello" is about 34px: it fits a line alone but not beside 日本語.
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"width:40px\">日本語hello世界</p></body>",
            new Size(600, 600));

        LineTexts(Fragments(root)).Should().Equal("日本語", "hello", "世界");
    }

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#white-space-property", section: "3")]
    public void White_space_nowrap_keeps_cjk_text_on_one_line()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"width:40px; white-space:nowrap\">一二三四五六七八九十</p></body>",
            new Size(600, 600));

        LineCount(Fragments(root)).Should().Be(1);
    }

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#word-break-property", section: "5.2")]
    [DataRow("一二三四五六七八九十 百千", "一二三四五六七八九十", "百千")]
    [DataRow("コーヒーちょっと 百千", "コーヒーちょっと", "百千")]
    public void Word_break_keep_all_suppresses_breaks_between_ideographs(string text, string firstLine, string secondLine)
    {
        // Small kana and ー are letters, so keep-all keeps them in the word.
        var root = Layout(
            $"<body style=\"margin:0\"><p style=\"width:40px; word-break:keep-all\">{text}</p></body>",
            new Size(600, 600));

        LineTexts(Fragments(root)).Should().Equal(firstLine, secondLine);
    }

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#word-break-property", section: "5.2")]
    public void Word_break_keep_all_still_breaks_after_ideographic_punctuation()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"width:40px; word-break:keep-all\">一二三。四五六</p></body>",
            new Size(600, 600));

        LineTexts(Fragments(root)).Should().Equal("一二三。", "四五六");
    }

    // ---- line breaking across inline boxes -----------------------------------

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#line-break-details", section: "5.1")]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#LB13", section: "LB13")]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#LB28", section: "LB28")]
    [DataRow(",")]
    [DataRow(".")]
    [DataRow(")")]
    [DataRow("!")]
    [DataRow("cc")]
    public void No_break_between_inline_boxes_where_the_text_has_no_break(string next)
    {
        // "aa bb" is 37.76px and anything after it overflows the 40px line.
        // The boundary between the spans is not a wrap opportunity, so "bb"
        // moves down with the next box.
        var root = Layout(
            $"<body style=\"margin:0\"><p style=\"width:40px\">aa <span>bb</span><span>{next}</span></p></body>",
            new Size(600, 600));

        var frags = Fragments(root);
        LineTexts(frags).Should().Equal("aa", "bb" + next);
        frags.Single(f => f.Text == "bb").X.Should().BeApproximately(0, 0.01);
    }

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#line-break-details", section: "5.1")]
    public void Inline_box_start_edge_moves_down_with_the_word_held_by_the_next_box()
    {
        // "aa bb" with the padding is 41.76px and fits a 44px line; the comma
        // does not.
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"width:44px\">aa <b style=\"padding-left:4px\">bb</b><span>,</span></p></body>",
            new Size(600, 600));

        var frags = Fragments(root);
        LineTexts(frags).Should().Equal("aa", "bb,");
        frags.Single(f => f.Text == "bb").X.Should().BeApproximately(4, 0.01);
    }

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#line-break-details", section: "5.1")]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#LB13", section: "LB13")]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#LB21", section: "LB21")]
    [DataRow("。")]
    [DataRow("、")]
    [DataRow("」")]
    [DataRow("）")]
    [DataRow("！")]
    public void No_line_starts_with_closing_punctuation_from_its_own_inline_box(string punctuation)
    {
        var root = Layout(
            $"<body style=\"margin:0\"><p style=\"width:40px\">一二三四五<b>{punctuation}</b>六七</p></body>",
            new Size(600, 600));

        LineTexts(Fragments(root)).Should().Equal("一二三四", "五" + punctuation + "六七");
    }

    [TestMethod]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#ID", section: "ID")]
    public void Soft_wrap_breaks_between_ideographs_in_adjacent_inline_boxes()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"width:40px\">一二三四五<b>六</b></p></body>",
            new Size(600, 600));

        LineTexts(Fragments(root)).Should().Equal("一二三四五", "六");
    }

    [TestMethod]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#HY")]
    public void Soft_wrap_breaks_after_a_hyphen_that_ends_an_inline_box()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"width:60px\"><span>well-</span><span>known</span></p></body>",
            new Size(600, 600));

        LineTexts(Fragments(root)).Should().Equal("well-", "known");
    }

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#overflow-wrap-property", section: "5.5")]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#word-break-property", section: "5.2")]
    [DataRow("overflow-wrap:anywhere")]
    [DataRow("word-break:break-all")]
    public void Emergency_break_splits_a_word_across_inline_boxes(string property)
    {
        var root = Layout(
            $"<body style=\"margin:0\"><p style=\"width:40px; {property}\"><span>aaaa</span><span>bbbb</span><span>cccc</span></p></body>",
            new Size(600, 600));

        var frags = Fragments(root);
        LineTexts(frags).Should().Equal("aaaa", "bbbb", "cccc");
        LineExtents(frags).Should().AllSatisfy(w => w.Should().BeLessThanOrEqualTo(40.01));
    }

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#white-space-property", section: "3")]
    public void Word_held_by_the_next_box_does_not_break_a_nowrap_run()
    {
        // "xx aa bb" is 58.88px and fits the 60px line; the comma does not.
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"width:60px\">xx <span style=\"white-space:nowrap\">aa bb</span>,</p></body>",
            new Size(600, 600));

        LineTexts(Fragments(root)).Should().Equal("xx", "aa bb,");
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/text-level-semantics.html#the-wbr-element", section: "4.5.30")]
    public void Wbr_element_is_a_line_break_opportunity()
    {
        var root = Layout(
            "<body style=\"margin:0\"><p style=\"width:40px\">aaaa<wbr>bbbb</p></body>",
            new Size(600, 600));

        LineTexts(Fragments(root)).Should().Equal("aaaa", "bbbb");
    }

    private const string Decorated = "padding:0 10px; border-left:5px solid; border-right:3px solid";

    /// <summary>
    /// CSS Break 3 §5.4: a cloned inline box starts every line with its start
    /// padding and border, and keeps room on every line for its end edge. A
    /// sliced box starts only its first line with them.
    /// </summary>
    [TestMethod]
    [Spec("css-break-3", "https://www.w3.org/TR/css-break-3/#break-decoration", section: "5.4")]
    [DataRow("box-decoration-break:clone", 15d)]
    [DataRow("box-decoration-break:slice", 0d)]
    public void Cloned_inline_box_repeats_its_edges_on_every_line(string decoration, double continuationStart)
    {
        var root = Layout(
            $"<body style=\"margin:0\"><p style=\"width:80px\"><span style=\"{Decorated}; {decoration}\">aa bb cc dd ee ff</span></p></body>",
            new Size(600, 600));

        var lines = Fragments(root)
            .Where(f => !string.IsNullOrWhiteSpace(f.Text))
            .GroupBy(f => Math.Round(f.Y, 2))
            .OrderBy(g => g.Key)
            .ToList();
        lines.Count.Should().BeGreaterThan(1);
        lines[0].Min(f => f.X).Should().BeApproximately(15, 0.01);
        foreach (var line in lines.Skip(1))
        {
            line.Min(f => f.X).Should().BeApproximately(continuationStart, 0.01);
        }

        if (continuationStart > 0)
        {
            foreach (var line in lines)
            {
                line.Max(f => f.X + f.Width).Should().BeLessThanOrEqualTo(80 - 13 + 0.05, "each line keeps room for the end edge");
            }
        }
    }

    [TestMethod]
    [Spec("css-break-3", "https://www.w3.org/TR/css-break-3/#break-decoration", section: "5.4")]
    public void Cloned_inline_box_fragments_each_carry_both_edges()
    {
        var root = Layout(
            $"<body style=\"margin:0\"><p style=\"width:80px\"><span style=\"{Decorated}; box-decoration-break:clone\">aa bb cc dd ee ff</span></p></body>",
            new Size(600, 600));
        var span = Descendants(root).OfType<InlineBox>().Single(b => b.Element?.LocalName == "span");
        Starling.Layout.Inline.InlineBoxFragments.IsFragmented(span, out var metrics).Should().BeTrue();

        var fragments = new List<Starling.Layout.Inline.InlineBoxFragment>();
        Starling.Layout.Inline.InlineBoxFragments.Collect(span, metrics!, fragments);

        fragments.Count.Should().BeGreaterThan(1);
        fragments.Should().AllSatisfy(f =>
        {
            f.HasStartEdge.Should().BeTrue();
            f.HasEndEdge.Should().BeTrue();
            f.BorderBox.X.Should().BeApproximately(0, 0.01);
        });

        var rects = new List<Rect>();
        Starling.Layout.Inline.InlineBoxFragments.CollectBorderBoxes(span, metrics!, rects);
        rects.Should().Equal(fragments.Select(f => f.BorderBox));
    }

    private static IEnumerable<Box.Box> Descendants(Box.Box box)
    {
        yield return box;
        foreach (var child in box.Children)
        {
            foreach (var descendant in Descendants(child))
            {
                yield return descendant;
            }
        }
    }
}
