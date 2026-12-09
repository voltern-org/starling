// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint.DisplayList;

namespace Starling.Ui.Tests;

[TestClass]
public sealed class UiInputTests
{
    private static readonly FixedWidthMeasurer Measurer = new();
    private static readonly CssColor FocusColor = new(37, 99, 235);

    // The list's scrollport is (12, 78, 276, 710) and each row is 36 px tall.
    private static Widget.Column Bookmarks(int rows = 200) => W.Column(
        new Widget.Text("Bookmarks", TextRole.Title),
        W.Row(new Widget.TextField(new FieldKey("url"), "", "Address", ""), new Widget.Button(new ActionName("add"), "Add", ButtonRole.Primary)),
        W.Items(rows));

    private static List<Rect> FocusRings(UiView view) =>
        [.. view.BuildDisplayList(caretShown: true).Items.OfType<StrokeRoundedRect>().Where(r => r.Color == FocusColor).Select(r => r.Bounds)];

    [TestMethod]
    public void Only_rows_inside_the_scrollport_are_emitted()
    {
        var small = new UiView(Measurer, Bookmarks(200), 300, 800);
        var large = new UiView(Measurer, Bookmarks(10_000), 300, 800);

        var expected = Enumerable.Range(0, 20).Select(i => $"Item {i}").ToList();
        Items.ItemTitles(small.BuildDisplayList(caretShown: true)).Should().Equal(expected);
        Items.ItemTitles(large.BuildDisplayList(caretShown: true)).Should().Equal(expected);
    }

    [TestMethod]
    public void The_wheel_scrolls_the_list_under_the_pointer()
    {
        var view = new UiView(Measurer, Bookmarks(), 300, 800);

        view.Wheel(100, 400, 360).Should().BeTrue();

        Items.ItemTitles(view.BuildDisplayList(caretShown: true)).Should().Equal(Enumerable.Range(10, 20).Select(i => $"Item {i}"));
    }

    [TestMethod]
    public void The_wheel_offset_clamps_at_both_ends()
    {
        var view = new UiView(Measurer, Bookmarks(), 300, 800);

        view.Wheel(100, 400, 1_000_000).Should().BeTrue();
        Items.ItemTitles(view.BuildDisplayList(caretShown: true)).Last().Should().Be("Item 199");
        view.Wheel(100, 400, 50).Should().BeFalse();

        view.Wheel(100, 400, -1_000_000).Should().BeTrue();
        Items.ItemTitles(view.BuildDisplayList(caretShown: true)).First().Should().Be("Item 0");
        view.Wheel(100, 400, -50).Should().BeFalse();
    }

    [TestMethod]
    public void The_wheel_outside_any_scroll_container_changes_nothing()
    {
        var view = new UiView(Measurer, Bookmarks(), 300, 800);

        view.Wheel(100, 20, 100).Should().BeFalse();

        Items.ItemTitles(view.BuildDisplayList(caretShown: true)).First().Should().Be("Item 0");
    }

    [TestMethod]
    public void A_press_after_scrolling_hits_the_row_now_under_the_pointer()
    {
        var view = new UiView(Measurer, Bookmarks(), 300, 800);
        view.Wheel(100, 400, 360);

        view.PointerDown(100, 80, clickCount: 1, extend: false).Should().Be(new UiAction.Pressed(new ActionName("open 10")));
        view.PointerDown(100, 78 + (36 * 3) + 1, clickCount: 1, extend: false).Should().Be(new UiAction.Pressed(new ActionName("open 13")));
    }

    [TestMethod]
    public void A_row_cut_off_by_the_scrollport_cannot_be_pressed_outside_it()
    {
        var view = new UiView(Measurer, Bookmarks(), 300, 800);

        // Row 10 now spans y 68 to 104, but the scrollport starts at 78.
        view.Wheel(100, 400, 370);

        view.PointerDown(100, 72, clickCount: 1, extend: false).Should().BeNull();
        view.PointerDown(100, 79, clickCount: 1, extend: false).Should().Be(new UiAction.Pressed(new ActionName("open 10")));
    }

    [TestMethod]
    public void Pressing_a_row_without_an_action_clears_focus()
    {
        var view = new UiView(Measurer, W.Column(new Widget.TextField(new FieldKey("name"), "", "", ""), W.Items(5, actionable: false)), 300, 400);
        view.PointerDown(100, 20, clickCount: 1, extend: false).Should().Be(new UiAction.FieldFocused(new FieldKey("name")));
        view.FocusedFieldKey.Should().Be(new FieldKey("name"));

        view.PointerDown(100, 60, clickCount: 1, extend: false).Should().BeNull();

        view.FocusedFieldKey.Should().BeNull();
        FocusRings(view).Should().BeEmpty();
    }

    [TestMethod]
    public void Focus_moves_forward_in_tree_order_and_activates_the_button()
    {
        var view = new UiView(Measurer, Bookmarks(), 300, 800);

        view.MoveFocus(FocusDirection.Forward).Should().BeTrue();
        view.FocusedFieldKey.Should().Be(new FieldKey("url"));
        view.ActivateFocused().Should().BeNull();

        view.MoveFocus(FocusDirection.Forward).Should().BeTrue();
        view.FocusedFieldKey.Should().BeNull();
        view.ActivateFocused().Should().Be(new UiAction.Pressed(new ActionName("add")));
        FocusRings(view).Should().Equal(new Rect(241, 38, 49, 34));
    }

    [TestMethod]
    public void Focus_moving_backward_from_nothing_reaches_the_last_row_and_scrolls_it_into_view()
    {
        var view = new UiView(Measurer, Bookmarks(), 300, 800);

        view.MoveFocus(FocusDirection.Backward).Should().BeTrue();

        var titles = Items.ItemTitles(view.BuildDisplayList(caretShown: true));
        titles.Last().Should().Be("Item 199");
        view.ActivateFocused().Should().Be(new UiAction.Pressed(new ActionName("open 199")));

        // The ring sits inside the last row, whose bottom meets the scrollport's bottom at 788.
        FocusRings(view).Should().Equal(new Rect(13, 788 - 36 + 1, 274, 34));
    }

    [TestMethod]
    public void Focus_wraps_from_the_last_component_to_the_first()
    {
        var view = new UiView(Measurer, Bookmarks(3), 300, 800);
        view.MoveFocus(FocusDirection.Backward);

        view.MoveFocus(FocusDirection.Forward).Should().BeTrue();

        view.FocusedFieldKey.Should().Be(new FieldKey("url"));
    }

    [TestMethod]
    public void A_focus_move_without_a_named_direction_is_rejected_and_focus_stays()
    {
        var view = new UiView(Measurer, Bookmarks(3), 300, 800);
        view.MoveFocus(FocusDirection.Forward);

        var act = () => view.MoveFocus(FocusDirection.Unknown);

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("direction");
        view.FocusedFieldKey.Should().Be(new FieldKey("url"));
    }

    [TestMethod]
    public void A_pressed_row_draws_the_focus_ring_and_activates_again_by_keyboard()
    {
        var view = new UiView(Measurer, Bookmarks(), 300, 800);

        view.PointerDown(100, 78 + 36 + 1, clickCount: 1, extend: false).Should().Be(new UiAction.Pressed(new ActionName("open 1")));

        view.ActivateFocused().Should().Be(new UiAction.Pressed(new ActionName("open 1")));
        FocusRings(view).Should().ContainSingle();
    }

    [TestMethod]
    public void Scroll_offset_and_focus_survive_a_new_tree_with_the_same_shape()
    {
        var view = new UiView(Measurer, Bookmarks(), 300, 800);
        view.Wheel(100, 400, 360);
        view.PointerDown(100, 78 + (36 * 2) + 1, clickCount: 1, extend: false);

        view.SetTree(Bookmarks());

        Items.ItemTitles(view.BuildDisplayList(caretShown: true)).First().Should().Be("Item 10");
        view.ActivateFocused().Should().Be(new UiAction.Pressed(new ActionName("open 12")));
    }

    [TestMethod]
    public void A_scroll_container_at_a_new_path_starts_at_the_top_but_focus_follows_the_key()
    {
        var view = new UiView(Measurer, Bookmarks(), 300, 800);
        view.Wheel(100, 400, 360);
        view.PointerDown(100, 78 + (36 * 2) + 1, clickCount: 1, extend: false);

        var moved = W.Column(new Widget.Text("Bookmarks", TextRole.Title), W.Body("Recent"), W.Body("Pinned"), W.Items(200));
        view.SetTree(moved);

        view.ActivateFocused().Should().Be(new UiAction.Pressed(new ActionName("open 12")));
        var titles = Items.ItemTitles(view.BuildDisplayList(caretShown: true));
        titles.First().Should().Be("Item 0");
    }

    [TestMethod]
    public void Focus_is_dropped_when_the_new_tree_lacks_the_component()
    {
        var view = new UiView(Measurer, Bookmarks(), 300, 800);
        view.PointerDown(100, 78 + (36 * 12) + 1, clickCount: 1, extend: false);

        view.SetTree(Bookmarks(5));

        view.ActivateFocused().Should().BeNull();
        FocusRings(view).Should().BeEmpty();
    }

    [TestMethod]
    public void A_field_scrolled_out_of_view_has_no_content_rectangle()
    {
        var fields = new Widget[30];
        for (var i = 0; i < fields.Length; i++)
        {
            fields[i] = new Widget.TextField(new FieldKey($"f{i}"), "", "", "");
        }

        var view = new UiView(Measurer, W.Scroll(fields), 300, 200);
        view.FieldContentRect(new FieldKey("f0")).Should().Be(new Rect(20, 18, 260, 18));

        view.Wheel(100, 100, 100);

        view.FieldContentRect(new FieldKey("f0")).Should().BeNull();
        view.FieldContentRect(new FieldKey("f3")).Should().Be(new Rect(20, 12 + (38 * 3) - 100 + 6, 260, 18));
        view.FieldContentRect(new FieldKey("missing")).Should().BeNull();
    }

    [TestMethod]
    public void A_tree_nested_too_deep_is_rejected_and_the_previous_tree_keeps_working()
    {
        var view = new UiView(Measurer, Bookmarks(), 300, 800);
        view.PointerDown(100, 78 + 36 + 1, clickCount: 1, extend: false);
        Widget deep = W.Body("leaf");
        for (var i = 0; i < 70; i++)
        {
            deep = W.Column(deep);
        }

        var rejected = () => view.SetTree(deep);

        rejected.Should().Throw<ArgumentException>();
        view.ActivateFocused().Should().Be(new UiAction.Pressed(new ActionName("open 1")));
        Items.ItemTitles(view.BuildDisplayList(caretShown: true)).First().Should().Be("Item 0");
        view.SetTree(W.Column(new Widget.Error("Plugin failed")));
        Items.Texts(view.BuildDisplayList(caretShown: true)).Select(t => t.Text).Should().Equal("Plugin failed");
    }

    [TestMethod]
    public void A_focused_button_inside_a_scroll_container_draws_its_ring_within_the_scrollport()
    {
        var view = new UiView(Measurer, W.Scroll(new Widget.Button(new ActionName("go"), "Go", ButtonRole.Normal)), 300, 200);

        view.MoveFocus(FocusDirection.Forward);

        // The button is 14 + 24 px wide at the scrollport's top-left corner; the ring is inset by 1 px.
        FocusRings(view).Should().Equal(new Rect(13, 13, 36, 28));
    }
}
