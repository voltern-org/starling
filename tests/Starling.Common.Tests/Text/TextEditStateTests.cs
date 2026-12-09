// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Text;

namespace Starling.Common.Tests.Text;

[TestClass]
public sealed class TextEditStateTests
{
    private const string Emoji = "\U0001F600";
    private const string Flag = "\U0001F1FA\U0001F1F8";
    private const string Family = "\U0001F468‍\U0001F469‍\U0001F467";
    private const string Accented = "é";

    private static void ShouldBe(TextEditState state, string text, int anchor, int focus)
    {
        state.Text.Should().Be(text);
        state.Anchor.Should().Be(anchor);
        state.Focus.Should().Be(focus);
    }

    private static TextEditState Caret(string text, int offset) => TextEditState.Create(text, offset, offset);

    [TestMethod]
    public void Create_clamps_offsets_into_the_text()
        => ShouldBe(TextEditState.Create("abc", -4, 9), "abc", 0, 3);

    [TestMethod]
    public void Insert_at_the_caret_puts_the_caret_after_the_text()
    {
        var change = Caret("ac", 1).Insert("b", maxLength: null)!;

        ShouldBe(change.Result, "abc", 2, 2);
        change.Inserted.Should().Be("b");
    }

    [TestMethod]
    public void Insert_replaces_a_backward_selection()
        => ShouldBe(TextEditState.Create("hello world", 11, 6).Insert("there", maxLength: null)!.Result, "hello there", 11, 11);

    [TestMethod]
    public void Inserting_nothing_at_a_caret_changes_nothing()
        => Caret("abc", 1).Insert(string.Empty, maxLength: null).Should().BeNull();

    [TestMethod]
    [DataRow(Emoji)]
    [DataRow(Accented)]
    [DataRow(Flag)]
    [DataRow(Family)]
    public void Delete_backward_removes_the_whole_cluster_before_the_caret(string cluster)
    {
        var text = "a" + cluster + "b";

        ShouldBe(Caret(text, 1 + cluster.Length).Delete(CaretMove.Left)!.Result, "ab", 1, 1);
    }

    [TestMethod]
    [DataRow(Emoji)]
    [DataRow(Accented)]
    [DataRow(Flag)]
    [DataRow(Family)]
    public void Delete_forward_removes_the_whole_cluster_after_the_caret(string cluster)
    {
        var text = "a" + cluster + "b";

        ShouldBe(Caret(text, 1).Delete(CaretMove.Right)!.Result, "ab", 1, 1);
    }

    [TestMethod]
    [DataRow(Emoji)]
    [DataRow(Family)]
    public void Character_moves_step_over_whole_clusters(string cluster)
    {
        var text = "a" + cluster + "b";

        ShouldBe(Caret(text, 1).Move(CaretMove.Right, extend: false), text, 1 + cluster.Length, 1 + cluster.Length);
        ShouldBe(Caret(text, 1 + cluster.Length).Move(CaretMove.Left, extend: false), text, 1, 1);
    }

    [TestMethod]
    public void Deleting_at_the_edge_of_the_text_changes_nothing()
    {
        Caret("abc", 0).Delete(CaretMove.Left).Should().BeNull();
        Caret("abc", 3).Delete(CaretMove.Right).Should().BeNull();
    }

    [TestMethod]
    public void Delete_removes_a_selection_whatever_the_move()
        => ShouldBe(TextEditState.Create("abcdef", 1, 4).Delete(CaretMove.WordStartForward)!.Result, "aef", 1, 1);

    [TestMethod]
    public void Delete_selection_removes_the_selection_and_ignores_a_caret()
    {
        ShouldBe(TextEditState.Create("abcdef", 4, 2).DeleteSelection()!.Result, "abef", 2, 2);
        Caret("abc", 1).DeleteSelection().Should().BeNull();
    }

    [TestMethod]
    public void Word_moves_treat_an_identifier_with_an_underscore_as_one_word()
    {
        const string text = "foo x_y bar";

        Caret(text, 0).Move(CaretMove.WordStartForward, extend: false).Focus.Should().Be(4);
        Caret(text, 4).Move(CaretMove.WordStartForward, extend: false).Focus.Should().Be(8);
        Caret(text, 0).Move(CaretMove.WordEndForward, extend: false).Focus.Should().Be(3);
        Caret(text, 3).Move(CaretMove.WordEndForward, extend: false).Focus.Should().Be(7);
        Caret(text, 11).Move(CaretMove.WordStartBackward, extend: false).Focus.Should().Be(8);
        Caret(text, 8).Move(CaretMove.WordStartBackward, extend: false).Focus.Should().Be(4);
    }

    [TestMethod]
    public void Word_deletes_remove_to_the_word_stop()
    {
        ShouldBe(Caret("foo x_y", 7).Delete(CaretMove.WordStartBackward)!.Result, "foo ", 4, 4);
        ShouldBe(Caret("foo x_y", 0).Delete(CaretMove.WordStartForward)!.Result, "x_y", 0, 0);
        ShouldBe(Caret("foo x_y bar", 3).Delete(CaretMove.WordEndForward)!.Result, "foo bar", 3, 3);
    }

    [TestMethod]
    public void Line_moves_stop_at_line_feeds()
    {
        const string text = "ab\ncd\nef";

        Caret(text, 4).Move(CaretMove.LineStart, extend: false).Focus.Should().Be(3);
        Caret(text, 4).Move(CaretMove.LineEnd, extend: false).Focus.Should().Be(5);
        Caret("abc", 1).Move(CaretMove.LineEnd, extend: false).Focus.Should().Be(3);
    }

    [TestMethod]
    public void Extended_moves_keep_the_anchor_and_cross_it()
    {
        var state = Caret("abc", 1).Move(CaretMove.Right, extend: true);
        ShouldBe(state, "abc", 1, 2);

        state = state.Move(CaretMove.Left, extend: true).Move(CaretMove.Left, extend: true);
        ShouldBe(state, "abc", 1, 0);

        ShouldBe(state.Move(CaretMove.LineEnd, extend: true), "abc", 1, 3);
    }

    [TestMethod]
    public void A_character_move_collapses_a_selection_to_the_side_it_points_at()
    {
        var selection = TextEditState.Create("abcdef", 4, 2);

        ShouldBe(selection.Move(CaretMove.Left, extend: false), "abcdef", 2, 2);
        ShouldBe(selection.Move(CaretMove.Right, extend: false), "abcdef", 4, 4);
    }

    [TestMethod]
    public void A_word_move_collapses_a_selection_from_its_focus()
        => ShouldBe(TextEditState.Create("ab cd ef", 0, 4).Move(CaretMove.WordStartForward, extend: false), "ab cd ef", 6, 6);

    [TestMethod]
    public void Select_all_selects_the_text_forward()
        => ShouldBe(Caret("abc", 1).SelectAll(), "abc", 0, 3);

    [TestMethod]
    public void The_length_limit_does_not_split_a_surrogate_pair()
    {
        var change = Caret("a", 1).Insert("x" + Emoji, maxLength: 3)!;

        ShouldBe(change.Result, "ax", 2, 2);
        change.Inserted.Should().Be("x");
    }

    [TestMethod]
    public void A_surrogate_pair_that_does_not_fit_inserts_nothing()
        => Caret("ab", 2).Insert(Emoji, maxLength: 3).Should().BeNull();

    [TestMethod]
    public void The_length_limit_counts_the_text_a_selection_frees()
        => ShouldBe(TextEditState.Create("abcd", 1, 3).Insert("xyz", maxLength: 4)!.Result, "axyd", 3, 3);

    [TestMethod]
    public void A_negative_length_limit_is_rejected()
    {
        var insert = () => Caret("a", 1).Insert("b", maxLength: -1);

        insert.Should().Throw<ArgumentOutOfRangeException>();
    }

    [TestMethod]
    public void Replace_all_replaces_the_text_within_the_limit()
    {
        ShouldBe(Caret("abc", 1).ReplaceAll("vwxyz", maxLength: 4)!.Result, "vwxy", 4, 4);
        Caret("abc", 1).ReplaceAll("abc", maxLength: null).Should().BeNull();
    }

    [TestMethod]
    public void Pasted_line_breaks_become_spaces_in_single_line_text()
    {
        var pasted = TextEditing.NormalizePaste("one\r\ntwo\rthree\n", singleLine: true);

        ShouldBe(Caret("", 0).Insert(pasted, maxLength: null)!.Result, "one two three ", 14, 14);
    }

    [TestMethod]
    public void Pasted_line_breaks_become_line_feeds_in_multi_line_text()
        => TextEditing.NormalizePaste("one\r\ntwo\rthree", singleLine: false).Should().Be("one\ntwo\nthree");

    [TestMethod]
    public void A_drag_keeps_the_pressed_unit_and_points_the_focus_at_the_unit_under_the_pointer()
    {
        ShouldBe(TextEditState.SelectUnits("foo bar baz", 4, 7, 8, 11), "foo bar baz", 4, 11);
        ShouldBe(TextEditState.SelectUnits("foo bar baz", 4, 7, 0, 3), "foo bar baz", 7, 0);
        ShouldBe(TextEditState.SelectUnits("foo bar baz", 4, 4, 4, 4), "foo bar baz", 4, 4);
    }

    [TestMethod]
    public void A_press_selects_the_word_or_line_around_it()
    {
        TextEditing.UnitAround("foo x_y bar", 5, SelectionUnit.Word).Should().Be((4, 7));
        TextEditing.UnitAround("ab\ncd\nef", 4, SelectionUnit.Paragraph).Should().Be((3, 5));
        TextEditing.UnitAround("abc", 2, SelectionUnit.Character).Should().Be((2, 2));
    }

    [TestMethod]
    public void A_press_without_a_named_unit_is_rejected()
    {
        var act = () => TextEditing.UnitAround("abc", 2, SelectionUnit.Unknown);

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("unit");
    }

    [TestMethod]
    public void Reveal_scrolls_the_least_distance_that_shows_the_range()
    {
        TextEditing.Reveal(0, 200, 202, 150).Should().Be(52);
        TextEditing.Reveal(52, 10, 12, 150).Should().Be(10);
        TextEditing.Reveal(20, 30, 40, 150).Should().Be(20);
        TextEditing.Reveal(0, 0, 300, 150).Should().Be(0);
    }
}
