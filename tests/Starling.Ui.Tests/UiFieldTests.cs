// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Text;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Paint;
using Starling.Paint.DisplayList;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Ui.Tests;

[TestClass]
public sealed class UiFieldTests
{
    // A lone field's content rectangle is (20, 18, 260, 18), and each character is 7 px wide.
    private const double Left = 20;
    private const double Top = 18;
    private const double Y = 25;

    private static readonly FixedWidthMeasurer Measurer = new();
    private static readonly CssColor CaretColor = new(17, 24, 39);
    private static readonly CssColor SelectionColor = new(191, 219, 254);

    private static Widget.Column Tree(string value) => W.Column(new Widget.TextField(new FieldKey("q"), "", "Find", value));

    private static UiView Field(string value, ITextMeasurer? measurer = null) => new(measurer ?? Measurer, Tree(value), 300, 200);

    // Focus by keyboard selects the value; the caret then goes to its end.
    private static UiView Focused(string value, ITextMeasurer? measurer = null)
    {
        var view = Field(value, measurer);
        view.MoveFocus(FocusDirection.Forward);
        view.MoveCaret(CaretMove.LineEnd, extend: false);

        return view;
    }

    private static double X(int offset) => Left + (offset * FixedWidthMeasurer.Advance);

    private static Rect? Caret(PaintList list) =>
        list.Items.OfType<FillRect>().Where(r => r.Color == CaretColor).Select(r => (Rect?)r.Bounds).SingleOrDefault();

    private static Rect? Caret(UiView view) => Caret(view.BuildDisplayList(caretShown: true));

    private static Rect? Selection(UiView view) =>
        view.BuildDisplayList(caretShown: true).Items.OfType<FillRect>().Where(r => r.Color == SelectionColor).Select(r => (Rect?)r.Bounds).SingleOrDefault();

    private static Rect CaretAt(int offset) => new(X(offset), Top, 1, 18);

    private static Rect Selected(int start, int end) => new(X(start), Top, (end - start) * FixedWidthMeasurer.Advance, 18);

    private static UiAction? Press(UiView view, int offset, int clickCount = 1, bool extend = false) =>
        view.PointerDown(X(offset) + 1, Y, clickCount, extend);

    [TestMethod]
    public void Typing_returns_the_edited_value()
    {
        var view = Focused("ab");

        view.InsertText("c", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "abc"));
        view.InsertText("", replacement: null).Should().BeNull();

        Items.Text(view.BuildDisplayList(caretShown: true), "abc").X.Should().Be(Left);
        Caret(view).Should().Be(CaretAt(3));
    }

    [TestMethod]
    public void Keyboard_focus_selects_the_value_so_typing_replaces_it()
    {
        var view = Field("old");
        view.MoveFocus(FocusDirection.Forward);

        Selection(view).Should().Be(Selected(0, 3));
        view.InsertText("new", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "new"));
    }

    [TestMethod]
    public void Pasted_line_breaks_become_spaces()
    {
        var view = Focused("");

        view.InsertText("a\r\nb\rc\nd", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "a b c d"));
    }

    [TestMethod]
    public void A_value_with_line_breaks_shows_on_one_line()
    {
        var view = Field("one\ntwo");
        Items.Texts(view.BuildDisplayList(caretShown: true)).Select(t => t.Text).Should().Equal("one two");

        view.MoveFocus(FocusDirection.Forward);
        view.MoveCaret(CaretMove.LineEnd, extend: false);
        view.InsertText("!", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "one two!"));
    }

    [TestMethod]
    [DataRow(CaretMove.Left, 5)]
    [DataRow(CaretMove.Right, 7)]
    [DataRow(CaretMove.LineStart, 0)]
    [DataRow(CaretMove.LineEnd, 11)]
    [DataRow(CaretMove.WordStartBackward, 4)]
    [DataRow(CaretMove.WordStartForward, 8)]
    [DataRow(CaretMove.WordEndForward, 7)]
    public void A_move_places_the_caret(CaretMove move, int expected)
    {
        var view = Focused("one two six");
        Press(view, 6);

        view.MoveCaret(move, extend: false).Should().BeTrue();

        Caret(view).Should().Be(CaretAt(expected));
        Selection(view).Should().BeNull();
    }

    [TestMethod]
    [DataRow(CaretMove.Left, 5)]
    [DataRow(CaretMove.Right, 7)]
    [DataRow(CaretMove.LineStart, 0)]
    [DataRow(CaretMove.LineEnd, 11)]
    [DataRow(CaretMove.WordStartBackward, 4)]
    [DataRow(CaretMove.WordStartForward, 8)]
    [DataRow(CaretMove.WordEndForward, 7)]
    public void An_extending_move_selects_from_the_anchor(CaretMove move, int expected)
    {
        var view = Focused("one two six");
        Press(view, 6);

        view.MoveCaret(move, extend: true).Should().BeTrue();

        Selection(view).Should().Be(Selected(Math.Min(6, expected), Math.Max(6, expected)));
        Caret(view).Should().BeNull();
    }

    [TestMethod]
    public void A_move_without_extend_collapses_a_selection_to_its_edge()
    {
        var view = Focused("one two");
        view.SelectAll();

        view.MoveCaret(CaretMove.Left, extend: false).Should().BeTrue();

        Caret(view).Should().Be(CaretAt(0));
    }

    [TestMethod]
    public void Backspace_and_delete_remove_whole_grapheme_clusters()
    {
        var accent = Focused("aé");
        accent.DeleteText(CaretMove.Left).Should().Be(new UiAction.Edited(new FieldKey("q"), "a"));

        var emoji = Focused("a\U0001F600b");
        Press(emoji, 1);
        emoji.DeleteText(CaretMove.Right).Should().Be(new UiAction.Edited(new FieldKey("q"), "ab"));
        emoji.DeleteText(CaretMove.Left).Should().Be(new UiAction.Edited(new FieldKey("q"), "b"));
        emoji.DeleteText(CaretMove.Left).Should().BeNull();
    }

    [TestMethod]
    public void Word_deletion_removes_to_the_word_boundary()
    {
        var view = Focused("one two");

        view.DeleteText(CaretMove.WordStartBackward).Should().Be(new UiAction.Edited(new FieldKey("q"), "one "));
        view.MoveCaret(CaretMove.LineStart, extend: false);
        view.DeleteText(CaretMove.WordStartForward).Should().Be(new UiAction.Edited(new FieldKey("q"), ""));
    }

    [TestMethod]
    public void Select_all_selects_the_value_and_a_deletion_empties_it()
    {
        var view = Focused("hello");

        view.SelectAll().Should().BeTrue();
        view.SelectAll().Should().BeFalse();
        Selection(view).Should().Be(Selected(0, 5));

        view.DeleteText(CaretMove.Left).Should().Be(new UiAction.Edited(new FieldKey("q"), ""));
    }

    [TestMethod]
    public void Submit_reports_the_focused_field()
    {
        var view = Focused("x");

        view.Submit().Should().Be(new UiAction.Submitted(new FieldKey("q")));
    }

    [TestMethod]
    public void Input_without_a_focused_field_does_nothing()
    {
        var view = new UiView(Measurer, W.Column(new Widget.TextField(new FieldKey("q"), "", "", "x"), new Widget.Button(new ActionName("go"), "Go", ButtonRole.Normal)), 300, 200);
        view.MoveFocus(FocusDirection.Backward);

        view.InsertText("a", replacement: null).Should().BeNull();
        view.DeleteText(CaretMove.Left).Should().BeNull();
        view.MoveCaret(CaretMove.Left, extend: false).Should().BeFalse();
        view.SelectAll().Should().BeFalse();
        view.Submit().Should().BeNull();
        view.PointerMove(30, Y).Should().BeFalse();
    }

    [TestMethod]
    public void The_caret_is_hidden_while_text_is_selected_or_when_the_host_hides_it()
    {
        var view = Focused("abc");
        Caret(view.BuildDisplayList(caretShown: false)).Should().BeNull();
        Caret(view.BuildDisplayList(caretShown: true)).Should().Be(CaretAt(3));

        view.MoveCaret(CaretMove.Left, extend: true);

        Caret(view.BuildDisplayList(caretShown: true)).Should().BeNull();
    }

    [TestMethod]
    public void A_long_value_scrolls_to_reveal_the_caret_and_back_at_line_start()
    {
        var value = new string('m', 50);
        var view = Focused(value);

        // 350 px of text in a 260 px box: the caret's right edge meets the box's right edge.
        var list = view.BuildDisplayList(caretShown: true);
        Items.Text(list, value).X.Should().Be(Left - 91);
        Caret(list).Should().Be(new Rect(Left + 259, Top, 1, 18));
        list.Items.OfType<PushClip>().Should().Contain(c => c.Bounds == new Rect(Left, Top, 260, 18));

        view.MoveCaret(CaretMove.LineStart, extend: false);

        list = view.BuildDisplayList(caretShown: true);
        Items.Text(list, value).X.Should().Be(Left);
        Caret(list).Should().Be(CaretAt(0));
    }

    [TestMethod]
    public void The_scroll_returns_to_zero_once_the_value_fits()
    {
        var view = Focused(new string('m', 50));
        view.BuildDisplayList(caretShown: true);

        for (var i = 0; i < 21; i++)
        {
            view.DeleteText(CaretMove.Left);
        }

        // 29 characters are 203 px, so the text fits and starts at the box's left edge.
        var list = view.BuildDisplayList(caretShown: true);
        Items.Texts(list).Single().X.Should().Be(Left);
        Caret(list).Should().Be(CaretAt(29));
    }

    [TestMethod]
    public void A_click_places_the_caret_at_the_nearest_boundary()
    {
        var view = Field("hello");

        Press(view, 2).Should().Be(new UiAction.FieldFocused(new FieldKey("q")));
        Caret(view).Should().Be(CaretAt(2));

        view.PointerDown(X(3) + 4, Y, clickCount: 1, extend: false);
        Caret(view).Should().Be(CaretAt(4));

        view.PointerDown(250, Y, clickCount: 1, extend: false);
        Caret(view).Should().Be(CaretAt(5));
    }

    [TestMethod]
    public void A_click_inside_a_cluster_lands_on_one_of_its_edges()
    {
        // The fake measurer maps each UTF-16 unit to a glyph, so the stops come from glyph positions.
        var view = Field("ae\u0301b");

        view.PointerDown(X(2), Y, clickCount: 1, extend: false);

        Caret(view).Should().BeOneOf(CaretAt(1), CaretAt(3));
    }

    [TestMethod]
    public void A_double_click_selects_the_word_and_a_triple_click_the_value()
    {
        var view = Field("one two three");

        Press(view, 5, clickCount: 2);
        Selection(view).Should().Be(Selected(4, 7));

        Press(view, 5, clickCount: 3);
        Selection(view).Should().Be(Selected(0, 13));

        Press(view, 5, clickCount: 2);
        view.InsertText("X", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "one X three"));
    }

    [TestMethod]
    public void A_drag_selects_from_the_press_to_the_pointer()
    {
        var view = Field("hello world");
        Press(view, 1);

        view.PointerMove(X(4) + 1, Y).Should().BeTrue();
        Selection(view).Should().Be(Selected(1, 4));

        view.PointerMove(X(4) + 2, Y).Should().BeFalse();
        view.PointerUp();
        view.PointerMove(X(8), Y).Should().BeFalse();
        Selection(view).Should().Be(Selected(1, 4));
    }

    [TestMethod]
    public void A_drag_after_a_double_click_extends_by_whole_words()
    {
        var view = Field("one two three");
        Press(view, 5, clickCount: 2);

        view.PointerMove(X(1), Y).Should().BeTrue();
        Selection(view).Should().Be(Selected(0, 7));

        view.PointerMove(X(10), Y).Should().BeTrue();
        Selection(view).Should().Be(Selected(4, 13));
    }

    [TestMethod]
    public void A_shift_press_extends_from_the_anchor()
    {
        var view = Field("hello world");
        Press(view, 2);

        Press(view, 8, extend: true);
        Selection(view).Should().Be(Selected(2, 8));

        Press(view, 1, extend: true);
        Selection(view).Should().Be(Selected(1, 2));
        view.InsertText("X", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "hXllo world"));
    }

    [TestMethod]
    public void A_shift_press_that_focuses_the_field_places_the_caret()
    {
        var view = Field("hello");

        Press(view, 3, extend: true);

        Caret(view).Should().Be(CaretAt(3));
    }

    [TestMethod]
    public void A_tree_that_echoes_the_edited_value_keeps_the_caret()
    {
        var view = Field("abc");
        Press(view, 1);
        view.InsertText("X", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "aXbc"));

        view.SetTree(Tree("aXbc"));

        Caret(view).Should().Be(CaretAt(2));
        view.InsertText("Y", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "aXYbc"));
    }

    [TestMethod]
    public void A_tree_with_a_different_value_replaces_the_text_and_clamps_the_caret()
    {
        var view = Focused("abcdef");

        view.SetTree(Tree("ab"));

        Caret(view).Should().Be(CaretAt(2));
        view.InsertText("Z", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "abZ"));
    }

    [TestMethod]
    public void A_caret_inside_a_new_surrogate_pair_moves_back_to_its_start()
    {
        var view = Field("abcd");
        Press(view, 2);

        view.SetTree(Tree("a\U0001F600"));

        view.InsertText("Z", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "aZ\U0001F600"));
    }

    [TestMethod]
    public void A_tree_without_the_field_drops_the_edit_state()
    {
        var view = Focused("abc");

        view.SetTree(W.Column(W.Body("gone")));

        view.InsertText("x", replacement: null).Should().BeNull();
        view.FocusedFieldKey.Should().BeNull();
    }

    [TestMethod]
    public void An_empty_focused_field_shows_its_placeholder_and_the_caret_at_its_start()
    {
        var view = Focused("a");
        view.DeleteText(CaretMove.Left);

        var list = view.BuildDisplayList(caretShown: true);
        Items.Text(list, "Find").X.Should().Be(Left);
        Caret(list).Should().Be(CaretAt(0));

        view.InsertText("b", replacement: null);
        Items.Texts(view.BuildDisplayList(caretShown: true)).Select(t => t.Text).Should().Equal("b");
    }

    [TestMethod]
    public void Losing_focus_drops_the_selection_and_scroll_but_keeps_the_edited_text()
    {
        var value = new string('m', 50);
        var view = new UiView(Measurer, W.Column(new Widget.TextField(new FieldKey("q"), "", "Find", value), W.Body("Notes")), 300, 200);
        view.MoveFocus(FocusDirection.Forward);
        view.MoveCaret(CaretMove.LineEnd, extend: false);
        view.InsertText("!", replacement: null);
        view.BuildDisplayList(caretShown: true);

        view.PointerDown(150, 60, clickCount: 1, extend: false).Should().BeNull();

        var list = view.BuildDisplayList(caretShown: true);
        Caret(list).Should().BeNull();
        list.Items.OfType<FillRect>().Should().NotContain(r => r.Color == SelectionColor);
        var shown = Items.Texts(list).First();
        shown.Text.Should().StartWith("mmm");
        shown.X.Should().Be(Left);

        view.MoveFocus(FocusDirection.Forward);
        view.InsertText("x", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "x"));
        view.MoveCaret(CaretMove.Left, extend: false);
        view.PointerDown(150, 60, clickCount: 1, extend: false);
        view.MoveFocus(FocusDirection.Forward);
        view.MoveCaret(CaretMove.LineEnd, extend: false);
        view.InsertText("y", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "xy"));
    }

    [TestMethod]
    public void After_focus_leaves_a_new_tree_value_wins()
    {
        var view = Focused("abc");
        view.InsertText("d", replacement: null);
        view.PointerDown(150, 150, clickCount: 1, extend: false);
        Items.Texts(view.BuildDisplayList(caretShown: true)).Select(t => t.Text).Should().Equal("abcd");

        view.SetTree(Tree("abc"));

        Items.Texts(view.BuildDisplayList(caretShown: true)).Select(t => t.Text).Should().Equal("abc");
    }

    [TestMethod]
    public void A_typed_trailing_space_moves_the_caret_with_the_real_measurer()
    {
        using var measurer = new ImageSharpTextMeasurer();
        var view = Focused("ab", measurer);
        var before = Caret(view)!.Value.X;

        view.InsertText(" ", replacement: null);
        var one = Caret(view)!.Value.X;
        view.InsertText(" ", replacement: null);
        var two = Caret(view)!.Value.X;

        one.Should().BeGreaterThan(before);
        two.Should().BeGreaterThan(one);
        (two - one).Should().BeApproximately(one - before, 0.01);
    }

    [TestMethod]
    [DataRow("a\U0001F600b")]
    [DataRow("étude")]
    [DataRow("x\U0001F1FA\U0001F1F8y")]
    [DataRow("a\U0001F468‍\U0001F469‍\U0001F467b c")]
    [DataRow("plain fi text")]
    public void Real_shaping_hit_tests_only_cluster_boundaries_and_caret_x_grows_with_the_offset(string value)
    {
        using var measurer = new ImageSharpTextMeasurer();
        var view = Field(value, measurer);

        for (var x = Left - 4; x < Left + 120; x += 0.5)
        {
            view.PointerDown(x, Y, clickCount: 1, extend: false);
            var edited = (UiAction.Edited)view.InsertText("|", replacement: null)!;
            var offset = edited.Value.IndexOf('|', StringComparison.Ordinal);

            GraphemeBreaks.IsBoundary(value, offset).Should().BeTrue($"a press at x {x} gave offset {offset}");
            view.DeleteText(CaretMove.Left);
        }

        view.MoveCaret(CaretMove.LineStart, extend: false);
        var previous = Caret(view)!.Value.X;
        var boundaries = 0;
        while (view.MoveCaret(CaretMove.Right, extend: false))
        {
            var caret = Caret(view)!.Value.X;
            caret.Should().BeGreaterThanOrEqualTo(previous);
            previous = caret;
            boundaries++;
        }

        var clusters = 0;
        for (var b = 0; b < value.Length; b = GraphemeBreaks.Next(value, b))
        {
            clusters++;
        }

        boundaries.Should().Be(clusters);
    }
}
