// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Engine;
using Starling.Engine.Accessibility;
using Starling.Headless.Browse;
using Starling.Headless.Browse.Terminal;
using static Starling.Headless.Tests.Terminal.SampleOutlines;

namespace Starling.Headless.Tests.Terminal;

[TestClass]
public sealed class OutlineRendererTests
{
    private static string[] Text(IReadOnlyList<FrameLine> frame) => [.. frame.Select(static l => l.Text)];

    [TestMethod]
    public void Renders_title_rows_and_status_with_markers()
    {
        var state = BrowseState.Create(Page()).WithStatus("Ready");

        var frame = OutlineRenderer.Render(state, new TerminalSize(60, 12, new CellSize.Unknown()));

        Text(frame).Should().Equal(
            " ←  →  ↻  https://example.test/".PadRight(46) + "Example  EXIT ",
            "> # Welcome",
            "    Intro text",
            "    [link] About us",
            "  ## Sign up",
            "    [field] Email: a@b.test",
            "    [x] Subscribe",
            "    ( ) Weekly",
            "    [button] Send",
            "  Fine print",
            "  ### Footer",
            "Ready");
    }

    [TestMethod]
    public void Only_the_selected_row_is_reverse_video()
    {
        var state = BrowseState.Create(Page()).WithCursor(2, 4);

        var frame = OutlineRenderer.Render(state, new TerminalSize(40, 6, new CellSize.Unknown()));

        frame.Select(static l => l.Style).Should().Equal(
            LineStyle.Toolbar, LineStyle.Plain, LineStyle.Plain, LineStyle.Reverse, LineStyle.Plain, LineStyle.Plain);
        frame[3].Text.Should().Be(">   [link] About us");
    }

    [TestMethod]
    public void Shows_only_the_scrolled_window_and_pads_past_the_end()
    {
        var scrolled = BrowseState.Create(Page()).WithCursor(9, 4);
        Text(OutlineRenderer.Render(scrolled, new TerminalSize(40, 6, new CellSize.Unknown())))[1..5].Should().Equal(
            "    ( ) Weekly",
            "    [button] Send",
            "  Fine print",
            "> ### Footer");

        var shortPage = BrowseState.Create(Numbered(2));
        Text(OutlineRenderer.Render(shortPage, new TerminalSize(40, 6, new CellSize.Unknown()))).Should().Equal(
            " ←  →  ↻  https://example.test/".PadRight(34) + " EXIT ", "> Row 0", "  Row 1", "", "", "");
    }

    [TestMethod]
    public void Truncates_by_text_elements_without_splitting_surrogate_pairs()
    {
        var outline = new PageOutline("", "u", [Row(AccessibilityRole.Paragraph, "ab😀cdef")], HttpStatus: null);

        var frame = OutlineRenderer.Render(BrowseState.Create(outline), new TerminalSize(5, 3, new CellSize.Unknown()));

        frame[1].Text.Should().Be("> ab😀");
    }

    [TestMethod]
    public void Control_characters_in_page_text_become_spaces()
    {
        var outline = new PageOutline("T\u001B[2J", "u", [Row(AccessibilityRole.Link, "a\nb\u009Bc", RowKind.Link.Instance)], HttpStatus: null);

        var lines = Text(OutlineRenderer.Render(BrowseState.Create(outline), new TerminalSize(40, 3, new CellSize.Unknown())));

        lines[0].Should().Be(" ←  →  ↻  u".PadRight(28) + "T [2J  EXIT ");
        lines[1].Should().Be("> [link] a b c");
    }

    [TestMethod]
    public void Field_prompt_shows_label_and_buffer_tail()
    {
        var editing = BrowseState.Create(Page()).WithCursor(4, 4).WithMode(new BrowseMode.EditingField(4, "hello"));
        OutlineRenderer.Render(editing, new TerminalSize(40, 6, new CellSize.Unknown()))[^1].Text.Should().Be("Email: hello");

        var url = BrowseState.Create(Page()).WithMode(new BrowseMode.EnteringUrl("https://long.example.test/path"));
        OutlineRenderer.Render(url, new TerminalSize(18, 6, new CellSize.Unknown()))[0].Text.Should().Be(" ←  →  ↻  h▏ EXIT ");
    }

    [TestMethod]
    public void Unchecked_checkbox_checked_radio_and_unnamed_fallbacks()
    {
        OutlineRenderer.FormatRow(Row(AccessibilityRole.CheckBox, "A", new RowKind.Toggle(false))).Should().Be("[ ] A");
        OutlineRenderer.FormatRow(Row(AccessibilityRole.RadioButton, "B", new RowKind.Toggle(true))).Should().Be("(*) B");
        OutlineRenderer.FormatRow(Row(AccessibilityRole.Heading, "H", new RowKind.Heading(6), depth: 2)).Should().Be("    ###### H");
        OutlineRenderer.FormatRow(Row(AccessibilityRole.Generic, "Clickable", RowKind.Button.Instance)).Should().Be("[button] Clickable");
        OutlineRenderer.FormatRow(Row(AccessibilityRole.TextField, "Q", new RowKind.Field(""))).Should().Be("[field] Q: ");
    }

    [TestMethod]
    public void Frame_never_has_more_lines_than_the_terminal()
    {
        var frame = OutlineRenderer.Render(BrowseState.Create(Page()), new TerminalSize(0, 1, new CellSize.Unknown()));

        frame.Should().HaveCount(1);
        frame.Should().OnlyContain(static l => l.Text.Length == 0);
    }

    [TestMethod]
    public void Ansi_frame_marks_the_reverse_line_and_ends_without_a_newline()
    {
        FrameLine[] frame = [new("top", LineStyle.Plain), new("> sel", LineStyle.Reverse), new("end", LineStyle.Plain)];

        var ansi = AnsiFrame.Compose(frame, shown: null);

        ansi.Should().Be("\u001B[1;1H\u001B[Ktop\u001B[2;1H\u001B[K\u001B[7m> sel\u001B[0m\u001B[3;1H\u001B[Kend");
    }

    [TestMethod]
    public void Picture_view_leaves_the_rows_blank_and_names_the_selected_row_on_the_bottom_line()
    {
        var state = BrowseState.Create(SampleOutlines.Page()).WithCursor(2, 6).WithView(BrowseView.Picture);

        var frame = OutlineRenderer.Render(state, new TerminalSize(40, 8, new CellSize.Unknown()));

        frame.Skip(1).Take(6).Should().OnlyContain(static line => line.Text.Length == 0);
        frame[^1].Text.Should().Be("[link] About us");
        OutlineRenderer.Render(state.WithStatus("Row 2 is disabled."), new TerminalSize(40, 8, new CellSize.Unknown()))[^1].Text
            .Should().Be("Row 2 is disabled.");
    }

    [TestMethod]
    public void Picture_box_keeps_the_picture_shape_inside_the_rows_between_title_and_status()
    {
        // 1280x800 on cells twice as tall as wide: 16 columns per 5 rows.
        PictureBox.Fit(new TerminalSize(160, 60, new CellSize.Unknown()), 1280, 800).Should().Be(new PictureBox(160, 50));
        PictureBox.Fit(new TerminalSize(160, 27, new CellSize.Unknown()), 1280, 800).Should().Be(new PictureBox(80, 25));
        PictureBox.Fit(new TerminalSize(160, 2, new CellSize.Unknown()), 1280, 800).Should().BeNull();
    }

    [TestMethod]
    public void An_unknown_cell_size_gives_an_unscaled_frame_of_8_by_16_pixels_per_cell_that_fills_the_picture_area()
    {
        foreach (var (columns, rows) in new[] { (160, 60), (80, 24), (237, 71), (1, 3) })
        {
            var size = new TerminalSize(columns, rows, new CellSize.Unknown());
            var frame = PictureBox.Frame(size);

            frame.Scale.Should().Be(1);
            (frame.PictureWidth, frame.PictureHeight).Should().Be((frame.Viewport.Width, frame.Viewport.Height));
            PictureBox.Fit(size, frame.PictureWidth, frame.PictureHeight).Should().Be(new PictureBox(columns, rows - 2));
        }

        PictureBox.Frame(new TerminalSize(160, 60, new CellSize.Unknown())).Viewport.Should().Be(new ViewportSize(1280, 928));
        PictureBox.Frame(new TerminalSize(0, 1, new CellSize.Unknown())).Viewport.Should().Be(new ViewportSize(8, 16));
    }

    [TestMethod]
    public void A_known_cell_size_gives_a_picture_of_exactly_the_picture_area_in_device_pixels()
    {
        // 160 columns by 58 picture rows of 16x32 pixel cells: scale 2, cells exactly 1:2.
        var retina = PictureBox.Frame(new TerminalSize(160, 60, new CellSize.Pixels(16, 32)));

        retina.Scale.Should().Be(2);
        retina.Viewport.Should().Be(new ViewportSize(1280, 928));
        (retina.PictureWidth, retina.PictureHeight).Should().Be((2560, 1856));

        // 9x20 cells: scale 1.125. 22 rows of 20 pixels is 391.1 CSS pixels, so
        // the page lays out 392 high and the bitmap is cut to 440 device pixels.
        var odd = PictureBox.Frame(new TerminalSize(80, 24, new CellSize.Pixels(9, 20)));

        odd.Scale.Should().Be(1.125);
        odd.Viewport.Should().Be(new ViewportSize(640, 392));
        (odd.PictureWidth, odd.PictureHeight).Should().Be((720, 440));
    }

    [TestMethod]
    public void A_picture_of_the_frame_fills_the_picture_area_for_any_cell_size()
    {
        foreach (var cell in new[] { new CellSize.Pixels(16, 32), new CellSize.Pixels(9, 20), new CellSize.Pixels(17, 35), new CellSize.Pixels(7, 15) })
        {
            foreach (var (columns, rows) in new[] { (160, 60), (80, 24), (237, 71), (1, 3) })
            {
                var size = new TerminalSize(columns, rows, cell);
                var frame = PictureBox.Frame(size);

                (frame.PictureWidth, frame.PictureHeight).Should().Be((columns * cell.Width, (rows - 2) * cell.Height));
                frame.Viewport.Width.Should().Be(columns * 8);
                PictureBox.Fit(size, frame.PictureWidth, frame.PictureHeight).Should().Be(new PictureBox(columns, rows - 2));
            }
        }
    }

    [TestMethod]
    public void The_cell_size_is_the_window_pixels_per_cell_and_unknown_without_pixels()
    {
        CellSize.FromWindow(160, 60, 1440, 1200).Should().Be(new CellSize.Pixels(9, 20));
        CellSize.FromWindow(160, 60, 1447, 1210).Should().Be(new CellSize.Pixels(9, 20));
        CellSize.FromWindow(160, 60, 0, 0).Should().Be(new CellSize.Unknown());
        CellSize.FromWindow(160, 60, 1440, 0).Should().Be(new CellSize.Unknown());
    }

    [TestMethod]
    public void Point_at_maps_a_cell_centre_below_the_title_bar_onto_the_picture()
    {
        var box = new PictureBox(160, 50);

        box.PointAt(new ScreenCell(0, 1), 1280, 800).Should().Be(new PicturePoint(4, 8));
        box.PointAt(new ScreenCell(159, 50), 1280, 800).Should().Be(new PicturePoint(1276, 792));
        box.PointAt(new ScreenCell(0, 0), 1280, 800).Should().BeNull();
        box.PointAt(new ScreenCell(0, 51), 1280, 800).Should().BeNull();
        box.PointAt(new ScreenCell(160, 1), 1280, 800).Should().BeNull();
    }

    [TestMethod]
    public void Picture_bytes_carry_the_whole_frame_in_chunks_with_its_size_and_box_on_the_first()
    {
        var frame = new byte[40 * 20 * 4];
        new Random(1).NextBytes(frame);
        var text = AnsiFrame.ComposePicture(new PlacedPicture(new PagePicture(frame, 40, 20, 1), new PictureBox(80, 25)));

        var chunks = text.Split("\u001B_G", StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Select(static c => c[..c.IndexOf("\u001B\\", StringComparison.Ordinal)].Split(';')).ToArray();
        chunks[0][0].Should().Be("a=T,f=32,o=z,s=40,v=20,i=1,q=2,C=1,c=80,r=25,m=1");
        chunks[^1][0].Should().Be("m=0");
        chunks.Should().OnlyContain(static c => c[1].Length <= 4096);
        chunks.Should().HaveCountGreaterThan(1);
        using var zlib = new System.IO.Compression.ZLibStream(
            new MemoryStream(Convert.FromBase64String(string.Concat(chunks.Select(static c => c[1])))),
            System.IO.Compression.CompressionMode.Decompress);
        using var inflated = new MemoryStream();
        zlib.CopyTo(inflated);
        inflated.ToArray().Should().Equal(frame);
    }
}
