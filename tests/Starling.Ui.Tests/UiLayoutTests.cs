// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Paint.DisplayList;

namespace Starling.Ui.Tests;

[TestClass]
public sealed class UiLayoutTests
{
    private static readonly FixedWidthMeasurer Measurer = new();

    // Title, a row with a filling field and a fitting button, and a 200-row list filling the rest.
    private static Widget.Column Bookmarks(int rows = 200) => W.Column(
        new Widget.Text("Bookmarks", TextRole.Title),
        W.Row(new Widget.TextField(new FieldKey("url"), "", "Address", ""), new Widget.Button(new ActionName("add"), "Add", ButtonRole.Primary)),
        W.Items(rows));

    [TestMethod]
    public void A_column_stacks_with_padding_and_gap_and_the_scroll_container_fills_the_rest()
    {
        var view = new UiView(Measurer, Bookmarks(), 300, 800);

        var list = view.BuildDisplayList(caretShown: true);

        var title = Items.Text(list, "Bookmarks");
        title.X.Should().Be(12);
        title.BaselineY.Should().Be(25);
        title.FontSize.Should().Be(15);

        // The row starts below the 20 px title line and the 8 px gap.
        view.FieldContentRect(new FieldKey("url")).Should().Be(new Rect(20, 46, 207, 18));

        // 776 px of inner height minus the 20 px title, the 30 px row and two gaps.
        list.Items.OfType<PushClip>().Single().Bounds.Should().Be(new Rect(12, 78, 276, 710));
    }

    [TestMethod]
    public void In_a_row_the_button_fits_its_label_and_the_field_takes_the_rest()
    {
        var view = new UiView(Measurer, Bookmarks(), 300, 800);

        var list = view.BuildDisplayList(caretShown: true);

        // "Add" is 21 px wide plus 12 px padding on each side, at the row's right end.
        list.Items.OfType<FillRoundedRect>().Should().Contain(r => r.Bounds == new Rect(243, 40, 45, 30) && r.Color == new CssColor(37, 99, 235));
        view.PointerDown(244, 41, clickCount: 1, extend: false).Should().Be(new UiAction.Pressed(new ActionName("add")));
        view.PointerDown(239, 50, clickCount: 1, extend: false).Should().BeNull();
        view.PointerDown(234, 50, clickCount: 1, extend: false).Should().Be(new UiAction.FieldFocused(new FieldKey("url")));
    }

    [TestMethod]
    public void Shorter_children_of_a_row_are_centered_vertically()
    {
        var view = new UiView(Measurer, W.Column(W.Row(W.Body("Name"), new Widget.Button(new ActionName("go"), "Go", ButtonRole.Normal))), 300, 100);

        var list = view.BuildDisplayList(caretShown: true);

        // The 18 px body line sits 6 px down in the 30 px row; its baseline is 11.4 px below the line top.
        Items.Text(list, "Name").BaselineY.Should().BeApproximately(12 + 6 + 11.4, 1e-9);
    }

    [TestMethod]
    public void A_section_draws_its_border_and_title_and_insets_its_children()
    {
        var view = new UiView(Measurer, W.Column(W.Section("Settings", new Widget.Button(new ActionName("save"), "Save", ButtonRole.Normal))), 300, 400);

        var list = view.BuildDisplayList(caretShown: true);

        // Padding 10, title 20, gap 8, button 30, padding 10.
        list.Items.OfType<StrokeRoundedRect>().Should().Contain(r => r.Bounds == new Rect(12, 12, 276, 78));
        Items.Text(list, "Settings").X.Should().Be(22);
        list.Items.OfType<FillRoundedRect>().Should().Contain(r => r.Bounds == new Rect(22, 50, 52, 30));
    }

    [TestMethod]
    public void Two_scroll_containers_in_a_column_share_the_leftover_height()
    {
        var view = new UiView(Measurer, W.Column(W.Items(50), W.Items(50)), 300, 424);

        var clips = view.BuildDisplayList(caretShown: true).Items.OfType<PushClip>().Select(c => c.Bounds).ToList();

        clips.Should().Equal(new Rect(12, 12, 276, 196), new Rect(12, 216, 276, 196));
    }

    [TestMethod]
    public void Text_that_overflows_is_cut_at_a_glyph_and_ends_with_an_ellipsis()
    {
        var source = string.Concat(Enumerable.Repeat("abcdefghij", 6));
        var view = new UiView(Measurer, W.Column(W.Body(source)), 300, 100);

        var texts = Items.Texts(view.BuildDisplayList(caretShown: true));

        // 276 px wide, less 7 px for the ellipsis, holds 38 characters.
        texts.Should().HaveCount(2);
        texts[0].Text.Should().Be(source[..38]);
        texts[0].Shaped!.Advance.Should().Be(38 * 7);
        texts[1].Text.Should().Be("…");
        texts[1].X.Should().Be(12 + (38 * 7));
    }

    [TestMethod]
    public void Text_that_fits_is_drawn_whole_without_an_ellipsis()
    {
        var view = new UiView(Measurer, W.Column(W.Body("Short")), 300, 100);

        Items.Texts(view.BuildDisplayList(caretShown: true)).Select(t => t.Text).Should().Equal("Short");
    }

    [TestMethod]
    public void A_run_that_cannot_be_cut_by_character_is_clipped_to_its_line_instead()
    {
        var source = string.Concat(Enumerable.Repeat("abcdefghij", 6));
        var view = new UiView(DefaultTextMeasurer.Instance, W.Column(W.Body(source)), 300, 100);

        var items = view.BuildDisplayList(caretShown: true).Items;

        var draw = items.OfType<DrawText>().Single();
        draw.Text.Should().Be(source);
        var index = items.ToList().IndexOf(draw);
        items[index - 1].Should().BeOfType<PushClip>().Which.Bounds.Width.Should().Be(276);
        items[index + 1].Should().BeOfType<PopClip>();
    }

    [TestMethod]
    public void Changing_the_size_lays_the_view_out_again()
    {
        var view = new UiView(Measurer, Bookmarks(), 300, 800);
        view.BuildDisplayList(caretShown: true);

        view.Resize(400, 500);

        view.FieldContentRect(new FieldKey("url")).Should().Be(new Rect(20, 46, 307, 18));
        view.BuildDisplayList(caretShown: true).Items.OfType<PushClip>().Single().Bounds.Should().Be(new Rect(12, 78, 376, 410));
    }

    [TestMethod]
    public void A_widget_without_a_named_role_cannot_be_built()
    {
        var text = () => new Widget.Text("T", TextRole.Unknown);
        var button = () => new Widget.Button(new ActionName("a"), "A", (ButtonRole)99);

        text.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("role");
        button.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("role");
    }

    [TestMethod]
    public void A_key_or_an_action_name_without_a_value_cannot_be_built()
    {
        var fieldKey = () => new FieldKey(null!);
        var itemKey = () => new ItemKey(null!);
        var actionName = () => new ActionName(null!);

        fieldKey.Should().Throw<ArgumentNullException>();
        itemKey.Should().Throw<ArgumentNullException>();
        actionName.Should().Throw<ArgumentNullException>();
    }

    [TestMethod]
    public void Button_roles_and_text_roles_paint_differently()
    {
        var view = new UiView(
            Measurer,
            W.Column(
                new Widget.Button(new ActionName("a"), "A", ButtonRole.Normal),
                new Widget.Button(new ActionName("b"), "B", ButtonRole.Primary),
                new Widget.Button(new ActionName("c"), "C", ButtonRole.Destructive),
                new Widget.Text("T", TextRole.Title),
                new Widget.Text("Y", TextRole.Body),
                new Widget.Text("Z", TextRole.Caption)),
            300,
            400);

        var list = view.BuildDisplayList(caretShown: true);

        var fills = list.Items.OfType<FillRoundedRect>().Select(r => r.Color).ToList();
        fills.Should().Equal(new CssColor(243, 244, 246), new CssColor(37, 99, 235), new CssColor(220, 38, 38));
        list.Items.OfType<StrokeRoundedRect>().Should().ContainSingle();
        Items.Text(list, "A").Color.Should().NotBe(Items.Text(list, "B").Color);
        Items.Text(list, "T").FontSize.Should().Be(15);
        Items.Text(list, "Y").FontSize.Should().Be(13);
        Items.Text(list, "Z").FontSize.Should().Be(11);
        Items.Text(list, "Z").Color.Should().NotBe(Items.Text(list, "Y").Color);
    }

    [TestMethod]
    public void A_text_field_shows_its_label_and_placeholder_then_its_value()
    {
        var empty = new UiView(Measurer, W.Column(new Widget.TextField(new FieldKey("q"), "Search", "Type here", "")), 300, 200);
        var filled = new UiView(Measurer, W.Column(new Widget.TextField(new FieldKey("q"), "Search", "Type here", "cats")), 300, 200);

        var emptyTexts = Items.Texts(empty.BuildDisplayList(caretShown: true));
        var filledTexts = Items.Texts(filled.BuildDisplayList(caretShown: true));

        emptyTexts.Select(t => t.Text).Should().Equal("Search", "Type here");
        filledTexts.Select(t => t.Text).Should().Equal("Search", "cats");
        emptyTexts[1].Color.Should().NotBe(filledTexts[1].Color);

        // The label line is 16 px and the 30 px box starts 4 px below it.
        filled.FieldContentRect(new FieldKey("q")).Should().Be(new Rect(20, 38, 260, 18));
        filledTexts[1].X.Should().Be(20);
    }

    [TestMethod]
    public void A_list_item_with_a_detail_line_is_taller_and_draws_both_lines()
    {
        var view = new UiView(
            Measurer,
            W.Scroll(
                new Widget.ListItem(new ItemKey("a"), "Alpha") { Detail = "first" },
                new Widget.ListItem(new ItemKey("b"), "Beta")),
            300,
            400);

        var list = view.BuildDisplayList(caretShown: true);

        // Separators sit on each row's bottom edge: 52 px for the two-line row, then 36 px.
        list.Items.OfType<FillRect>().Skip(1).Select(r => r.Bounds.Y).Should().Equal(12 + 51, 12 + 52 + 35);
        Items.Text(list, "first").FontSize.Should().Be(11);
    }

    [TestMethod]
    public void An_error_widget_draws_its_message()
    {
        var view = new UiView(Measurer, W.Column(new Widget.Error("Failed to load")), 300, 100);

        var list = view.BuildDisplayList(caretShown: true);

        Items.Text(list, "Failed to load").X.Should().Be(22);
        list.Items.OfType<FillRoundedRect>().Single().Bounds.Should().Be(new Rect(12, 12, 276, 32));
    }

    [TestMethod]
    public void A_view_from_the_real_text_measurer_rasterizes_with_the_cut_text_inside_the_view()
    {
        var measurer = new Starling.Paint.ImageSharpTextMeasurer();
        var title = string.Concat(Enumerable.Repeat("Bookmark title that runs long ", 5));
        var view = new UiView(measurer, W.Column(W.Body(title), W.Items(5)), 200, 200);

        var list = view.BuildDisplayList(caretShown: true);
        using var bitmap = new Starling.Paint.Painter().PaintDisplayList(list, new Size(200, 200), scale: 1);

        Items.Texts(list).Should().Contain(t => t.Text == "…");
        var inkInsideTitle = 0;
        var inkPastPadding = 0;
        var rgba = bitmap.Rgba;
        for (var y = 12; y < 30; y++)
        {
            for (var x = 0; x < 200; x++)
            {
                var i = ((y * 200) + x) * 4;
                if (rgba[i] < 160)
                {
                    if (x < 188)
                    {
                        inkInsideTitle++;
                    }
                    else
                    {
                        inkPastPadding++;
                    }
                }
            }
        }

        inkInsideTitle.Should().BeGreaterThan(0);
        inkPastPadding.Should().Be(0);
    }
}
