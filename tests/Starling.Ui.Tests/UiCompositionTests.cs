// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Text;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint.DisplayList;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Ui.Tests;

[TestClass]
public sealed class UiCompositionTests
{
    // A lone field's content rectangle is (20, 18, 260, 18), and each character is 7 px wide.
    private const double Left = 20;
    private const double Top = 18;
    private const double Y = 25;

    private static readonly FixedWidthMeasurer Measurer = new();
    private static readonly CssColor CaretColor = new(17, 24, 39);
    private static readonly CssColor SelectionColor = new(191, 219, 254);

    private static Widget.Column Tree(string value) => W.Column(new Widget.TextField(new FieldKey("q"), "", "Find", value));

    // Focus by keyboard selects the value; the caret then goes to its end.
    private static UiView Focused(string value)
    {
        var view = new UiView(Measurer, Tree(value), 300, 200);
        view.MoveFocus(FocusDirection.Forward);
        view.MoveCaret(CaretMove.LineEnd, extend: false);

        return view;
    }

    private static double X(int offset) => Left + (offset * FixedWidthMeasurer.Advance);

    private static Rect CaretAt(int offset) => new(X(offset), Top, 1, 18);

    private static Rect Selected(int start, int end) => new(X(start), Top, (end - start) * FixedWidthMeasurer.Advance, 18);

    private static TextInputState Input(UiView view) => view.GetTextInputState()!;

    private static TextRange Caret(int offset) => new(offset, 0);

    private static string Shown(PaintList list) => Items.Texts(list).Single().Text;

    private static Rect? CaretRect(PaintList list) =>
        list.Items.OfType<FillRect>().Where(r => r.Color == CaretColor).Select(r => (Rect?)r.Bounds).SingleOrDefault();

    private static Rect? SelectionRect(PaintList list) =>
        list.Items.OfType<FillRect>().Where(r => r.Color == SelectionColor).Select(r => (Rect?)r.Bounds).SingleOrDefault();

    private static List<DrawTextDecoration> Underlines(PaintList list) => [.. list.Items.OfType<DrawTextDecoration>()];

    [TestMethod]
    public void A_composition_over_a_selection_commits_as_one_edit()
    {
        var view = Focused("one two");
        view.PointerDown(X(5) + 1, Y, clickCount: 2, extend: false);

        view.SetMarkedText("か", Caret(1), replacement: null);
        view.SetMarkedText("かん", Caret(2), replacement: null);

        Input(view).Should().Be(new TextInputState
        {
            FieldKey = new FieldKey("q"),
            Length = 6,
            Selection = Caret(6),
            Marked = new TextRange(4, 2),
            SelectionBounds = CaretAt(6),
        });
        Shown(view.BuildDisplayList(caretShown: true)).Should().Be("one かん");

        view.InsertText("漢", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "one 漢"));

        Input(view).Marked.Should().BeNull();
        Input(view).Selection.Should().Be(Caret(5));
    }

    [TestMethod]
    public void Cancel_restores_the_value_and_the_selection_the_composition_began_over()
    {
        var view = Focused("one two");
        view.PointerDown(X(5) + 1, Y, clickCount: 2, extend: false);
        view.SetMarkedText("x", Caret(1), replacement: null);
        view.SetMarkedText("xy", Caret(2), replacement: null);

        view.SetMarkedText("", Caret(0), replacement: null);

        Input(view).Should().Be(new TextInputState
        {
            FieldKey = new FieldKey("q"),
            Length = 7,
            Selection = new TextRange(4, 3),
            Marked = null,
            SelectionBounds = Selected(4, 7),
        });
        var list = view.BuildDisplayList(caretShown: true);
        Shown(list).Should().Be("one two");
        SelectionRect(list).Should().Be(Selected(4, 7));
        view.InsertText("Z", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "one Z"));
    }

    [TestMethod]
    public void Empty_marked_text_without_a_composition_changes_nothing()
    {
        var view = Focused("ab");

        view.SetMarkedText("", Caret(0), new TextRange(0, 2));

        Input(view).Should().Be(new TextInputState { FieldKey = new FieldKey("q"), Length = 2, Selection = Caret(2), Marked = null, SelectionBounds = CaretAt(2) });
    }

    [TestMethod]
    public void Unmark_commits_the_marked_text_and_keeps_the_selection()
    {
        var view = Focused("ab");
        view.UnmarkText().Should().BeNull();
        view.SetMarkedText("cd", new TextRange(0, 1), replacement: null);

        view.UnmarkText().Should().Be(new UiAction.Edited(new FieldKey("q"), "abcd"));

        Input(view).Marked.Should().BeNull();
        Input(view).Selection.Should().Be(new TextRange(2, 1));
        view.UnmarkText().Should().BeNull();
    }

    [TestMethod]
    public void A_commit_that_restores_the_value_returns_no_edit()
    {
        var view = Focused("ab");
        view.MoveCaret(CaretMove.Left, extend: true);
        view.SetMarkedText("x", Caret(1), replacement: null);
        view.SetMarkedText("b", Caret(1), replacement: null);

        view.UnmarkText().Should().BeNull();
        view.MoveCaret(CaretMove.Left, extend: true);
        view.SetMarkedText("x", Caret(1), replacement: null);
        view.InsertText("b", replacement: null).Should().BeNull();
        Input(view).Should().Be(new TextInputState { FieldKey = new FieldKey("q"), Length = 2, Selection = Caret(2), Marked = null, SelectionBounds = CaretAt(2) });
    }

    [TestMethod]
    public void A_dead_key_composes_the_accent_then_the_next_key_replaces_it()
    {
        var view = Focused("caf");

        view.SetMarkedText("´", Caret(1), replacement: null);
        Input(view).Marked.Should().Be(new TextRange(3, 1));

        view.InsertText("é", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "café"));
        Input(view).Should().Be(new TextInputState { FieldKey = new FieldKey("q"), Length = 4, Selection = Caret(4), Marked = null, SelectionBounds = CaretAt(4) });
    }

    [TestMethod]
    public void A_korean_syllable_commits_as_the_next_one_starts()
    {
        var view = Focused("");
        view.SetMarkedText("ㅎ", Caret(1), replacement: null);
        view.SetMarkedText("하", Caret(1), replacement: null);
        view.SetMarkedText("한", Caret(1), replacement: null);

        view.InsertText("한", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "한"));
        view.SetMarkedText("ㄱ", Caret(1), replacement: null);

        Input(view).Should().Be(new TextInputState { FieldKey = new FieldKey("q"), Length = 2, Selection = Caret(2), Marked = new TextRange(1, 1), SelectionBounds = CaretAt(2) });
        view.UnmarkText().Should().Be(new UiAction.Edited(new FieldKey("q"), "한ㄱ"));
    }

    [TestMethod]
    public void The_accent_menu_replaces_the_letter_just_typed()
    {
        var view = Focused("caf");
        view.InsertText("e", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "cafe"));

        view.InsertText("é", new TextRange(3, 1)).Should().Be(new UiAction.Edited(new FieldKey("q"), "café"));

        Input(view).Selection.Should().Be(Caret(4));
    }

    [TestMethod]
    public void Emoji_and_joined_sequences_insert_whole()
    {
        var view = Focused("ab");
        view.MoveCaret(CaretMove.Left, extend: false);

        view.InsertText("\U0001F600", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "a\U0001F600b"));
        Input(view).Selection.Should().Be(Caret(3));

        var family = "\U0001F468‍\U0001F469‍\U0001F467";
        view.InsertText(family, replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "a\U0001F600" + family + "b"));
        Input(view).Selection.Should().Be(Caret(3 + family.Length));

        view.DeleteText(CaretMove.Left).Should().Be(new UiAction.Edited(new FieldKey("q"), "a\U0001F600b"));
    }

    [TestMethod]
    public void Host_offsets_inside_a_surrogate_pair_move_to_its_start()
    {
        var view = Focused("a\U0001F600b");

        view.InsertText("Z", new TextRange(0, 2)).Should().Be(new UiAction.Edited(new FieldKey("q"), "Z\U0001F600b"));

        view.SetMarkedText("x", Caret(0), new TextRange(2, 1));
        Input(view).Marked.Should().Be(new TextRange(1, 1));
        view.UnmarkText().Should().Be(new UiAction.Edited(new FieldKey("q"), "Zxb"));

        view.SetMarkedText("\U0001F600y", Caret(1), replacement: null);
        Input(view).Selection.Should().Be(Caret(1));
        Input(view).Marked.Should().Be(new TextRange(1, 3));
    }

    [TestMethod]
    [DataRow(5, 4, 5, 0)]
    [DataRow(-3, 2, 2, 2)]
    [DataRow(1, int.MaxValue, 3, 2)]
    [DataRow(1, -1, 3, 0)]
    public void The_marked_selection_is_clamped_into_the_marked_text(int start, int length, int expectedStart, int expectedLength)
    {
        var view = Focused("ab");

        view.SetMarkedText("xyz", new TextRange(start, length), replacement: null);

        Input(view).Selection.Should().Be(new TextRange(expectedStart, expectedLength));
        Input(view).Marked.Should().Be(new TextRange(2, 3));
    }

    [TestMethod]
    public void The_marked_text_is_underlined_with_the_caret_inside_it()
    {
        var view = Focused("ab");

        view.SetMarkedText("cde", Caret(1), replacement: null);

        var list = view.BuildDisplayList(caretShown: true);
        var text = Items.Text(list, "abcde");
        var underline = Underlines(list).Single();
        underline.X.Should().Be(X(2));
        underline.Width.Should().Be(21);
        underline.BaselineY.Should().Be(text.BaselineY);
        underline.Color.Should().Be(text.Color);
        underline.Lines.Should().Be(TextDecorationLines.Underline);
        underline.Style.Should().Be(TextDecorationStyleKind.Solid);
        underline.Thickness.Should().Be(1);
        CaretRect(list).Should().Be(CaretAt(3));

        view.SetMarkedText("cde", new TextRange(1, 2), replacement: null);
        list = view.BuildDisplayList(caretShown: true);
        SelectionRect(list).Should().Be(Selected(3, 5));
        CaretRect(list).Should().BeNull();
    }

    [TestMethod]
    public void The_underline_goes_after_a_commit_or_a_cancel()
    {
        var view = Focused("ab");
        view.SetMarkedText("c", Caret(1), replacement: null);
        view.InsertText("c", replacement: null);

        Underlines(view.BuildDisplayList(caretShown: true)).Should().BeEmpty();

        view.SetMarkedText("d", Caret(1), replacement: null);
        Underlines(view.BuildDisplayList(caretShown: true)).Should().ContainSingle();
        view.SetMarkedText("", Caret(0), replacement: null);

        var list = view.BuildDisplayList(caretShown: true);
        Underlines(list).Should().BeEmpty();
        Shown(list).Should().Be("abc");
    }

    [TestMethod]
    public void The_selection_bounds_follow_each_edit_before_a_paint()
    {
        var view = Focused("ab");
        Input(view).SelectionBounds.Should().Be(CaretAt(2));

        view.InsertText("c", replacement: null);
        Input(view).SelectionBounds.Should().Be(CaretAt(3));

        view.SetMarkedText("de", new TextRange(0, 1), replacement: null);
        Input(view).SelectionBounds.Should().Be(Selected(3, 4));
    }

    [TestMethod]
    public void The_selection_bounds_apply_the_scroll_of_a_long_value()
    {
        var value = new string('m', 50);
        var view = Focused(value);

        // 350 px of text in a 260 px box: the caret's right edge meets the box's right edge.
        Input(view).SelectionBounds.Should().Be(new Rect(Left + 259, Top, 1, 18));

        view.SetMarkedText("xy", Caret(2), replacement: null);
        Input(view).SelectionBounds.Should().Be(new Rect(Left + 259, Top, 1, 18));
        var list = view.BuildDisplayList(caretShown: true);
        CaretRect(list).Should().Be(new Rect(Left + 259, Top, 1, 18));
        Underlines(list).Single().X.Should().Be(Left + 259 - 14);

        view.SetMarkedText("xy", Caret(0), replacement: null);
        Input(view).SelectionBounds.Should().Be(new Rect(Left + 259 - 14, Top, 1, 18));

        view.SetMarkedText("", Caret(0), replacement: null);
        view.MoveCaret(CaretMove.LineStart, extend: false);
        Input(view).SelectionBounds.Should().Be(CaretAt(0));
    }

    [TestMethod]
    public void No_text_input_state_without_a_focused_field()
    {
        var view = new UiView(Measurer, W.Column(new Widget.TextField(new FieldKey("q"), "", "", "x"), new Widget.Button(new ActionName("go"), "Go", ButtonRole.Normal)), 300, 200);
        view.GetTextInputState().Should().BeNull();

        view.MoveFocus(FocusDirection.Backward);
        view.GetTextInputState().Should().BeNull();

        view.SetMarkedText("a", Caret(1), replacement: null);
        view.InsertText("a", replacement: null).Should().BeNull();
        view.UnmarkText().Should().BeNull();
    }

    [TestMethod]
    public void A_field_scrolled_out_of_view_has_no_selection_bounds()
    {
        Widget[] rows = [new Widget.TextField(new FieldKey("q"), "", "", "ab"), .. Enumerable.Range(0, 40).Select(i => W.Item(i))];
        var view = new UiView(Measurer, W.Column(new Widget.Scroll([.. rows])), 300, 200);
        view.MoveFocus(FocusDirection.Forward);
        view.SetMarkedText("c", Caret(1), replacement: null);

        view.Wheel(100, 100, 1000).Should().BeTrue();

        Input(view).Should().Be(new TextInputState { FieldKey = new FieldKey("q"), Length = 1, Selection = Caret(1), Marked = new TextRange(0, 1), SelectionBounds = null });
    }

    [TestMethod]
    public void A_tree_with_the_value_from_before_the_composition_keeps_it()
    {
        var view = Focused("ab");
        view.SetMarkedText("c", Caret(1), replacement: null);

        view.SetTree(Tree("ab"));

        Input(view).Should().Be(new TextInputState { FieldKey = new FieldKey("q"), Length = 3, Selection = Caret(3), Marked = new TextRange(2, 1), SelectionBounds = CaretAt(3) });
        Underlines(view.BuildDisplayList(caretShown: true)).Should().ContainSingle();
        view.InsertText("ç", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "abç"));
    }

    [TestMethod]
    public void A_tree_with_another_value_cancels_the_composition_and_takes_the_value()
    {
        var view = Focused("ab");
        view.SetMarkedText("c", Caret(1), replacement: null);

        view.SetTree(Tree("xyz"));

        Input(view).Should().Be(new TextInputState { FieldKey = new FieldKey("q"), Length = 3, Selection = Caret(2), Marked = null, SelectionBounds = CaretAt(2) });
        Underlines(view.BuildDisplayList(caretShown: true)).Should().BeEmpty();
        view.InsertText("!", replacement: null).Should().Be(new UiAction.Edited(new FieldKey("q"), "xy!z"));
    }

    [TestMethod]
    public void Focus_leaving_mid_composition_restores_the_value()
    {
        var view = new UiView(Measurer, W.Column(new Widget.TextField(new FieldKey("q"), "", "", "ab"), new Widget.Button(new ActionName("go"), "Go", ButtonRole.Normal)), 300, 200);
        view.MoveFocus(FocusDirection.Forward);
        view.SetMarkedText("cd", Caret(2), replacement: null);

        view.MoveFocus(FocusDirection.Forward).Should().BeTrue();

        Items.Texts(view.BuildDisplayList(caretShown: true)).Select(t => t.Text).Should().Contain("ab").And.NotContain("cd");
        view.MoveFocus(FocusDirection.Backward);
        Input(view).Should().Be(new TextInputState { FieldKey = new FieldKey("q"), Length = 2, Selection = new TextRange(0, 2), Marked = null, SelectionBounds = Selected(0, 2) });

        view.SetMarkedText("cd", Caret(2), replacement: null);
        view.PointerDown(150, 150, clickCount: 1, extend: false).Should().BeNull();
        view.GetTextInputState().Should().BeNull();
        Items.Texts(view.BuildDisplayList(caretShown: true)).Select(t => t.Text).Should().Contain("ab");

        view.MoveFocus(FocusDirection.Forward);
        view.SetMarkedText("cd", Caret(2), replacement: null);
        view.SetTree(W.Column(W.Body("gone")));
        view.GetTextInputState().Should().BeNull();
    }

    [TestMethod]
    public void A_press_in_the_composing_field_cancels_then_places_the_caret()
    {
        var view = Focused("ab");
        view.SetMarkedText("cd", Caret(2), replacement: null);

        view.PointerDown(X(1) + 1, Y, clickCount: 1, extend: false).Should().Be(new UiAction.FieldFocused(new FieldKey("q")));

        Input(view).Should().Be(new TextInputState { FieldKey = new FieldKey("q"), Length = 2, Selection = Caret(1), Marked = null, SelectionBounds = CaretAt(1) });
    }

    [TestMethod]
    public void Keys_and_submit_do_nothing_while_composing()
    {
        var view = Focused("ab");
        view.SetMarkedText("cd", Caret(1), replacement: null);
        var before = Input(view);

        view.MoveCaret(CaretMove.Left, extend: false).Should().BeFalse();
        view.MoveCaret(CaretMove.LineStart, extend: true).Should().BeFalse();
        view.DeleteText(CaretMove.Left).Should().BeNull();
        view.SelectAll().Should().BeFalse();
        view.Submit().Should().BeNull();

        Input(view).Should().Be(before);
    }
}
