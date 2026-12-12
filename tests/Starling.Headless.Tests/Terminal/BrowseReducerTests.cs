// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Dom.Events;
using Starling.Headless.Browse;
using Starling.Headless.Browse.Terminal;
using static Starling.Headless.Tests.Terminal.TestKeys;
using MouseButton = Starling.Engine.MouseButton;

namespace Starling.Headless.Tests.Terminal;

[TestClass]
public sealed class BrowseReducerTests
{
    private const int Height = 4;

    private static (BrowseState State, BrowseEffect? Effect) Press(BrowseState state, params BrowseKey[] keys)
    {
        BrowseEffect? effect = null;
        foreach (var key in keys)
        {
            (state, effect) = BrowseReducer.Reduce(state, key, Height);
        }

        return (state, effect);
    }

    private static BrowseState Start(PageOutline? outline = null) => BrowseState.Create(outline ?? SampleOutlines.Page());

    [TestMethod]
    public void J_and_down_move_down_and_k_and_up_move_up()
    {
        var (state, effect) = Press(Start(), Char('j'), Named(NamedKey.Down), Char('j'), Named(NamedKey.Up));

        state.Cursor.Should().Be(2);
        effect.Should().BeNull();
        Press(state, Char('k')).State.Cursor.Should().Be(1);
    }

    [TestMethod]
    public void Cursor_stops_at_both_ends()
    {
        Press(Start(), Char('k')).State.Cursor.Should().Be(0);
        Press(Start(), Char('G'), Char('j')).State.Cursor.Should().Be(9);
    }

    [TestMethod]
    public void Moving_past_the_viewport_scrolls_to_keep_the_cursor_visible()
    {
        var (state, _) = Press(Start(), Char('j'), Char('j'), Char('j'), Char('j'), Char('j'));

        state.Cursor.Should().Be(5);
        state.Scroll.Should().Be(2);

        (state, _) = Press(state, Char('k'), Char('k'), Char('k'), Char('k'));
        state.Cursor.Should().Be(1);
        state.Scroll.Should().Be(1);
    }

    [TestMethod]
    public void Page_down_and_space_move_by_a_viewport_and_page_up_moves_back()
    {
        var outline = SampleOutlines.Numbered(20);

        var (state, _) = Press(Start(outline), Named(NamedKey.PageDown));
        state.Cursor.Should().Be(4);
        state.Scroll.Should().Be(4);

        (state, _) = Press(state, Char(' '));
        state.Cursor.Should().Be(8);
        state.Scroll.Should().Be(8);

        (state, _) = Press(state, Named(NamedKey.PageUp));
        state.Cursor.Should().Be(4);
        state.Scroll.Should().Be(4);
    }

    [TestMethod]
    public void Page_down_at_the_end_lands_on_the_last_row_with_a_full_viewport()
    {
        var (state, _) = Press(Start(SampleOutlines.Numbered(6)), Char(' '), Char(' '));

        state.Cursor.Should().Be(5);
        state.Scroll.Should().Be(2);
    }

    [TestMethod]
    public void G_and_end_jump_to_bottom_and_g_and_home_jump_to_top()
    {
        var (state, _) = Press(Start(), Char('G'));
        state.Cursor.Should().Be(9);
        state.Scroll.Should().Be(6);

        var top = Press(state, Char('g')).State;
        top.Cursor.Should().Be(0);
        top.Scroll.Should().Be(0);
        Press(Start(), Named(NamedKey.End)).State.Cursor.Should().Be(9);
        Press(state, Named(NamedKey.Home)).State.Cursor.Should().Be(0);
    }

    [TestMethod]
    public void Brackets_jump_between_headings_and_stay_put_past_the_last()
    {
        var (state, _) = Press(Start(), Char(']'));
        state.Cursor.Should().Be(3);

        (state, _) = Press(state, Char(']'), Char(']'));
        state.Cursor.Should().Be(9);

        (state, _) = Press(state, Char('['));
        state.Cursor.Should().Be(3);
    }

    [TestMethod]
    public void Tab_and_shift_tab_jump_between_actionable_rows()
    {
        var (state, _) = Press(Start(), Named(NamedKey.Tab));
        state.Cursor.Should().Be(2);

        (state, _) = Press(state, Named(NamedKey.Tab), Named(NamedKey.Tab));
        state.Cursor.Should().Be(5);

        (state, _) = Press(state, Named(NamedKey.ShiftTab));
        state.Cursor.Should().Be(4);
    }

    [TestMethod]
    public void Enter_on_link_button_or_checkbox_emits_activate_for_that_row()
    {
        foreach (var row in new[] { 2, 5, 6, 7 })
        {
            var state = Start().WithCursor(row, Height);

            var (after, effect) = Press(state, Named(NamedKey.Enter));

            effect.Should().Be(new BrowseEffect.Activate(row));
            after.Mode.Should().Be(BrowseMode.Browsing.Instance);
        }
    }

    [TestMethod]
    public void Enter_on_plain_text_does_nothing()
    {
        var (state, effect) = Press(Start().WithCursor(1, Height), Named(NamedKey.Enter));

        effect.Should().BeNull();
        state.Mode.Should().BeOfType<BrowseMode.Browsing>();
    }

    [TestMethod]
    public void Enter_on_field_edits_its_value_and_enter_commits_set_text()
    {
        var (state, effect) = Press(Start().WithCursor(4, Height), Named(NamedKey.Enter));
        effect.Should().BeNull();
        state.Mode.Should().Be(new BrowseMode.EditingField(4, "a@b.test"));

        (state, effect) = Press(state, Named(NamedKey.Backspace), Named(NamedKey.Backspace), Char('x'), Char('y'));
        state.Mode.Should().Be(new BrowseMode.EditingField(4, "a@b.texy"));

        (state, effect) = Press(state, Named(NamedKey.Enter));
        effect.Should().Be(new BrowseEffect.SetText(4, "a@b.texy"));
        state.Mode.Should().BeOfType<BrowseMode.Browsing>();
    }

    [TestMethod]
    public void Edit_mode_types_command_letters_as_text()
    {
        var (state, effect) = Press(Start().WithCursor(4, Height), Named(NamedKey.Enter), Char('q'), Char('j'), Char(' '));

        effect.Should().BeNull();
        state.Mode.Should().Be(new BrowseMode.EditingField(4, "a@b.testqj "));
        state.Cursor.Should().Be(4);
    }

    [TestMethod]
    public void Escape_cancels_editing_without_an_effect()
    {
        var (state, effect) = Press(Start().WithCursor(4, Height), Named(NamedKey.Enter), Char('z'), Named(NamedKey.Escape));

        effect.Should().BeNull();
        state.Mode.Should().BeOfType<BrowseMode.Browsing>();
    }

    [TestMethod]
    public void Backspace_removes_a_whole_surrogate_pair()
    {
        var (state, _) = Press(Start(), Char('o'), Char('a'), Char('\uD83D'), Char('\uDE00'), Named(NamedKey.Backspace));

        state.Mode.Should().Be(new BrowseMode.EnteringUrl("a"));
    }

    [TestMethod]
    public void O_opens_url_prompt_and_enter_emits_open_url()
    {
        var (state, effect) = Press(Start(), Char('o'));
        state.Mode.Should().Be(new BrowseMode.EnteringUrl(""));

        foreach (var c in " https://x.test/ ")
        {
            (state, effect) = Press(state, Char(c));
        }

        (state, effect) = Press(state, Named(NamedKey.Enter));
        effect.Should().Be(new BrowseEffect.OpenUrl("https://x.test/"));
        state.Mode.Should().BeOfType<BrowseMode.Browsing>();
    }

    [TestMethod]
    public void Enter_on_blank_url_returns_to_browsing_without_an_effect()
    {
        var (state, effect) = Press(Start(), Char('o'), Char(' '), Named(NamedKey.Enter));

        effect.Should().BeNull();
        state.Mode.Should().BeOfType<BrowseMode.Browsing>();
    }

    [TestMethod]
    public void Command_keys_emit_their_effects()
    {
        Press(Start(), Char('b')).Effect.Should().BeOfType<BrowseEffect.Back>();
        Press(Start(), Char('f')).Effect.Should().BeOfType<BrowseEffect.Forward>();
        Press(Start(), Char('r')).Effect.Should().BeOfType<BrowseEffect.Reload>();
        Press(Start(), Char('q')).Effect.Should().BeOfType<BrowseEffect.Quit>();
    }

    [TestMethod]
    public void Navigation_on_an_empty_outline_is_a_no_op()
    {
        var empty = Start(new PageOutline("", "https://x.test/", [], HttpStatus: null));
        BrowseKey[] keys =
        [
            Char('j'), Char('k'), Char('G'), Char('g'), Char(' '), Named(NamedKey.PageUp),
            Char(']'), Char('['), Named(NamedKey.Tab), Named(NamedKey.ShiftTab), Named(NamedKey.Enter),
        ];

        var (state, effect) = Press(empty, keys);

        effect.Should().BeNull();
        state.Cursor.Should().Be(0);
        state.Scroll.Should().Be(0);
        state.Mode.Should().BeOfType<BrowseMode.Browsing>();
    }

    [TestMethod]
    public void New_outline_keeps_the_cursor_index_clamped_or_resets_to_top()
    {
        var state = Start().WithCursor(8, Height);

        var shorter = state.WithOutline(SampleOutlines.Numbered(5), toTop: false, Height);
        shorter.Cursor.Should().Be(4);
        shorter.Scroll.Should().Be(1);

        var same = state.WithOutline(SampleOutlines.Page(), toTop: false, Height);
        same.Cursor.Should().Be(8);

        var navigated = state.WithOutline(SampleOutlines.Page("https://other.test/"), toTop: true, Height);
        navigated.Cursor.Should().Be(0);
        navigated.Scroll.Should().Be(0);
    }

    [TestMethod]
    public void V_opens_the_picture_at_the_cursor_row_and_v_again_returns_to_the_outline()
    {
        var (picture, effect) = Press(Start(), Char('j'), Char('v'));

        picture.View.Should().Be(BrowseView.Picture);
        effect.Should().Be(new BrowseEffect.ScrollPicture(new PictureScroll.ToRow(1)));

        var (outline, none) = Press(picture, Char('v'));
        outline.View.Should().Be(BrowseView.Outline);
        none.Should().BeNull();
    }

    [TestMethod]
    public void Movement_keys_scroll_the_page_in_the_picture_view()
    {
        var picture = Press(Start(), Char('v')).State;

        Press(picture, Char('j')).Effect.Should().Be(new BrowseEffect.ScrollPicture(new PictureScroll.Lines(1)));
        Press(picture, Named(NamedKey.Up)).Effect.Should().Be(new BrowseEffect.ScrollPicture(new PictureScroll.Lines(-1)));
        Press(picture, Char(' ')).Effect.Should().Be(new BrowseEffect.ScrollPicture(new PictureScroll.Pages(1)));
        Press(picture, Named(NamedKey.PageUp)).Effect.Should().Be(new BrowseEffect.ScrollPicture(new PictureScroll.Pages(-1)));
        Press(picture, Char('g')).Effect.Should().Be(new BrowseEffect.ScrollPicture(new PictureScroll.Top()));
        Press(picture, Char('G')).Effect.Should().Be(new BrowseEffect.ScrollPicture(new PictureScroll.Bottom()));
        Press(picture, Char('j')).State.Cursor.Should().Be(0);
    }

    [TestMethod]
    public void Tab_in_the_picture_view_selects_the_next_control_and_scrolls_to_it()
    {
        var (state, effect) = Press(Start(), Char('v'), Named(NamedKey.Tab));

        state.Cursor.Should().Be(2);
        effect.Should().Be(new BrowseEffect.ScrollPicture(new PictureScroll.ToRow(2)));
        Press(state, Named(NamedKey.Enter)).Effect.Should().Be(new BrowseEffect.Activate(2));
    }

    private static readonly PlacedPicture Shown = new(new PagePicture([1], 1280, 800, 1), new PictureBox(160, 50));

    [TestMethod]
    public void Pointer_on_the_picture_presses_releases_and_hovers_at_the_page_point_and_the_wheel_scrolls()
    {
        var picture = Start().WithView(BrowseView.Picture);

        BrowseReducer.ReducePointer(picture, new PointerInput.Press(new ScreenCell(0, 1), MouseButton.Primary, EventModifiers.Shift), Shown).Effect
            .Should().Be(new BrowseEffect.Press(new(4, 8, MouseButton.Primary, EventModifiers.Shift)));
        BrowseReducer.ReducePointer(picture, new PointerInput.Release(new ScreenCell(0, 1), MouseButton.Primary, EventModifiers.None), Shown).Effect
            .Should().Be(new BrowseEffect.Release(new(4, 8, MouseButton.Primary, EventModifiers.None)));
        BrowseReducer.ReducePointer(picture, new PointerInput.Move(new ScreenCell(0, 1)), Shown).Effect
            .Should().Be(new BrowseEffect.Hover(new ViewportPoint(4, 8)));
        BrowseReducer.ReducePointer(picture, new PointerInput.Wheel(3), Shown).Effect
            .Should().Be(new BrowseEffect.ScrollPicture(new PictureScroll.Lines(3)));
    }

    [TestMethod]
    public void Picture_releases_retain_control()
    {
        var picture = Start().WithView(BrowseView.Picture);
        var release = new PointerInput.Release(new ScreenCell(0, 1), MouseButton.Auxiliary, EventModifiers.Control);

        BrowseReducer.ReducePointer(picture, release, Shown).Effect
            .Should().Be(new BrowseEffect.Release(new(4, 8, MouseButton.Auxiliary, EventModifiers.Control)));
    }

    [TestMethod]
    public void Middle_press_reaches_the_picture_but_ignores_the_toolbar()
    {
        var picture = Start().WithView(BrowseView.Picture);
        var press = new PointerInput.Press(new ScreenCell(0, 1), MouseButton.Auxiliary, EventModifiers.Alt);

        BrowseReducer.ReducePointer(picture, press, Shown).Effect
            .Should().Be(new BrowseEffect.Press(new(4, 8, MouseButton.Auxiliary, EventModifiers.Alt)));
        BrowseReducer.ReducePointer(picture, press with { Cell = new ScreenCell(0, 0) }, Shown)
            .Should().Be(new BrowseTransition(picture, null));
    }

    [TestMethod]
    public void A_cell_on_a_scaled_picture_maps_to_the_page_point_under_its_centre()
    {
        var picture = Start().WithView(BrowseView.Picture);

        // 16x32 pixel cells at scale 2: cell (3, 1 below the title) centres on device (56, 48), CSS (28, 24).
        var retina = new PlacedPicture(new PagePicture([1], 2560, 1856, 2), new PictureBox(160, 58));
        var press = new PointerInput.Press(new ScreenCell(3, 2), MouseButton.Primary, EventModifiers.None);
        BrowseReducer.ReducePointer(picture, press, retina).Effect
            .Should().Be(new BrowseEffect.Press(new(28, 24, MouseButton.Primary, EventModifiers.None)));

        // 9x20 pixel cells at scale 1.125: cell (3, 1 below the title) centres on device (31.5, 30), CSS (28, 26.666...).
        var odd = new PlacedPicture(new PagePicture([1], 720, 440, 1.125), new PictureBox(80, 22));
        var click = BrowseReducer.ReducePointer(picture, press, odd).Effect
            .Should().BeOfType<BrowseEffect.Press>().Subject;
        click.Pointer.X.Should().BeApproximately(28, 1e-9);
        click.Pointer.Y.Should().BeApproximately(30 / 1.125, 1e-9);
    }

    [TestMethod]
    public void Pointer_does_nothing_off_the_picture_in_the_outline_or_while_typing()
    {
        var picture = Start().WithView(BrowseView.Picture);
        var click = new PointerInput.Press(new ScreenCell(0, Shown.Box.Rows + 1), MouseButton.Primary, EventModifiers.None);
        var inside = new PointerInput.Press(new ScreenCell(0, 1), MouseButton.Primary, EventModifiers.None);

        BrowseReducer.ReducePointer(picture, click, Shown).Effect.Should().BeNull();
        BrowseReducer.ReducePointer(picture, inside, null).Effect.Should().BeNull();
        BrowseReducer.ReducePointer(Start(), inside, Shown).Effect.Should().BeNull();
        var typing = picture.WithMode(new BrowseMode.EnteringUrl("ex"));
        BrowseReducer.ReducePointer(typing, inside, Shown).State.Mode.Should().Be(new BrowseMode.EnteringUrl("ex"));
        BrowseReducer.ReducePointer(typing, new PointerInput.Wheel(1), Shown).Effect.Should().BeNull();
    }

    [TestMethod]
    public void A_release_or_drag_past_the_picture_acts_at_its_nearest_edge()
    {
        var picture = Start().WithView(BrowseView.Picture);

        // The 160 by 50 cell box shows 1280 by 800 pixels: 8 by 16 per cell, starting on screen row 1.
        BrowseReducer.ReducePointer(picture, new PointerInput.Release(new ScreenCell(200, 0), MouseButton.Primary, EventModifiers.None), Shown).Effect
            .Should().Be(new BrowseEffect.Release(new(1276, 8, MouseButton.Primary, EventModifiers.None)));
        BrowseReducer.ReducePointer(picture, new PointerInput.Drag(new ScreenCell(-1, 70)), Shown).Effect
            .Should().Be(new BrowseEffect.Drag(new ViewportPoint(4, 792)));
    }

    [TestMethod]
    public void A_press_on_the_picture_works_while_typing()
    {
        var typing = Start().WithView(BrowseView.Picture).WithMode(BrowseMode.Typing.Instance);

        BrowseReducer.ReducePointer(typing, new PointerInput.Press(new ScreenCell(0, 1), MouseButton.Primary, EventModifiers.None), Shown).Effect
            .Should().Be(new BrowseEffect.Press(new(4, 8, MouseButton.Primary, EventModifiers.None)));
    }

    [TestMethod]
    public void Typing_sends_keys_to_the_page_until_escape()
    {
        var typing = Start().WithView(BrowseView.Picture).WithMode(BrowseMode.Typing.Instance);

        Press(typing, Char('q')).Effect.Should().Be(Key("q"));
        Press(typing, Char('v')).State.View.Should().Be(BrowseView.Picture);
        Press(typing, new BrowseKey.Named(NamedKey.Left) { Modifiers = EventModifiers.Shift }).Effect
            .Should().Be(Key("ArrowLeft", EventModifiers.Shift));
        Press(typing, Named(NamedKey.ShiftTab)).Effect.Should().Be(Key("Tab", EventModifiers.Shift));
        Press(typing, Named(NamedKey.Delete)).Effect.Should().Be(Key("Delete"));
        Press(typing, new BrowseKey.Chord('a', EventModifiers.Control)).Effect.Should().Be(Key("a", EventModifiers.Control));

        var stopped = Press(typing, Named(NamedKey.Escape));
        stopped.Effect.Should().BeNull();
        stopped.State.Mode.Should().Be(BrowseMode.Browsing.Instance);
    }

    [TestMethod]
    public void Typing_sends_a_surrogate_pair_as_one_key()
    {
        var typing = Start().WithView(BrowseView.Picture).WithMode(BrowseMode.Typing.Instance);
        var emoji = char.ConvertFromUtf32(0x1F426);

        var high = Press(typing, Char(emoji[0]));
        var low = Press(high.State, Char(emoji[1]));

        high.Effect.Should().BeNull();
        low.Effect.Should().Be(Key(emoji));
        low.State.Mode.Should().Be(BrowseMode.Typing.Instance);
    }

    [TestMethod]
    public void The_picture_starts_typing_from_i_and_from_enter_on_a_field_and_copies_from_y()
    {
        var picture = Start().WithView(BrowseView.Picture);

        Press(picture, Char('i')).State.Mode.Should().Be(BrowseMode.Typing.Instance);
        Press(picture, Char('y')).Effect.Should().Be(new BrowseEffect.Copy());
        var field = Press(picture.WithCursor(4, 10), Named(NamedKey.Enter));
        field.State.Mode.Should().Be(BrowseMode.Typing.Instance);
        field.Effect.Should().Be(new BrowseEffect.Focus(4));

        Press(Start(), Char('i')).State.Mode.Should().Be(BrowseMode.Browsing.Instance, "the outline has no page to type into");
    }

    [TestMethod]
    public void A_paste_goes_to_the_page_while_typing_and_into_a_prompt_as_one_line()
    {
        var typing = Start().WithMode(BrowseMode.Typing.Instance);
        BrowseReducer.ReducePaste(typing, "a\nb").Effect.Should().Be(new BrowseEffect.Paste("a\nb"));

        var url = Start().WithMode(new BrowseMode.EnteringUrl("https://"));
        BrowseReducer.ReducePaste(url, "example.test/\npath").State.Mode
            .Should().Be(new BrowseMode.EnteringUrl("https://example.test/ path"));

        BrowseReducer.ReducePaste(Start(), "ignored").Effect.Should().BeNull();
    }

    private static BrowseEffect.PressKey Key(string key, EventModifiers modifiers = EventModifiers.None) =>
        new(new PageKey(key, modifiers));
}

[TestClass]
public sealed class KeyDecoderTests
{
    private static BrowseKey? Decode(char c, ConsoleKey key, bool shift = false) =>
        KeyDecoder.Decode(new ConsoleKeyInfo(c, key, shift, alt: false, control: false));

    [TestMethod]
    public void Named_keys_decode()
    {
        Decode('\0', ConsoleKey.DownArrow).Should().Be(new BrowseKey.Named(NamedKey.Down));
        Decode('\0', ConsoleKey.UpArrow).Should().Be(new BrowseKey.Named(NamedKey.Up));
        Decode('\0', ConsoleKey.PageDown).Should().Be(new BrowseKey.Named(NamedKey.PageDown));
        Decode('\0', ConsoleKey.PageUp).Should().Be(new BrowseKey.Named(NamedKey.PageUp));
        Decode('\0', ConsoleKey.Home).Should().Be(new BrowseKey.Named(NamedKey.Home));
        Decode('\0', ConsoleKey.End).Should().Be(new BrowseKey.Named(NamedKey.End));
        Decode('\r', ConsoleKey.Enter).Should().Be(new BrowseKey.Named(NamedKey.Enter));
        Decode('\u001B', ConsoleKey.Escape).Should().Be(new BrowseKey.Named(NamedKey.Escape));
        Decode('\b', ConsoleKey.Backspace).Should().Be(new BrowseKey.Named(NamedKey.Backspace));
        Decode('\t', ConsoleKey.Tab).Should().Be(new BrowseKey.Named(NamedKey.Tab));
        Decode('\t', ConsoleKey.Tab, shift: true).Should().Be(new BrowseKey.Named(NamedKey.ShiftTab));
    }

    [TestMethod]
    public void Raw_control_characters_decode_without_a_console_key()
    {
        Decode('\n', 0).Should().Be(new BrowseKey.Named(NamedKey.Enter));
        Decode('\u007F', 0).Should().Be(new BrowseKey.Named(NamedKey.Backspace));
    }

    [TestMethod]
    public void Printable_characters_keep_their_case()
    {
        Decode('g', ConsoleKey.G).Should().Be(new BrowseKey.Text('g'));
        Decode('G', ConsoleKey.G, shift: true).Should().Be(new BrowseKey.Text('G'));
        Decode(' ', ConsoleKey.Spacebar).Should().Be(new BrowseKey.Text(' '));
        Decode('é', 0).Should().Be(new BrowseKey.Text('é'));
    }

    [TestMethod]
    public void Modified_keys_decode_with_their_modifiers()
    {
        KeyDecoder.Decode(new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, shift: true, alt: false, control: false))
            .Should().Be(new BrowseKey.Named(NamedKey.Left) { Modifiers = EventModifiers.Shift });
        KeyDecoder.Decode(new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, shift: false, alt: false, control: true))
            .Should().Be(new BrowseKey.Named(NamedKey.Right) { Modifiers = EventModifiers.Control });
        KeyDecoder.Decode(new ConsoleKeyInfo('\0', ConsoleKey.Delete, shift: false, alt: false, control: false))
            .Should().Be(new BrowseKey.Named(NamedKey.Delete));
        KeyDecoder.Decode(new ConsoleKeyInfo('\u0016', ConsoleKey.V, shift: false, alt: false, control: true))
            .Should().Be(new BrowseKey.Chord('v', EventModifiers.Control));
        KeyDecoder.Decode(new ConsoleKeyInfo('b', ConsoleKey.B, shift: false, alt: true, control: false))
            .Should().Be(new BrowseKey.Chord('b', EventModifiers.Alt));
    }

    [TestMethod]
    public void Unused_keys_decode_to_null()
    {
        Decode('\0', ConsoleKey.F5).Should().BeNull();
        Decode('\u0001', ConsoleKey.A).Should().BeNull();
    }
}
