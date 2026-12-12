// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Dom.Events;
using Starling.Headless.Browse.Terminal;
using MouseButton = Starling.Engine.MouseButton;

namespace Starling.Headless.Tests.Terminal;

[TestClass]
public sealed class TerminalInputDecoderTests
{
    // Feeds text the way .NET delivers an escape sequence it does not know: one
    // character at a time, with the rest of the burst already waiting.
    private static List<TerminalInput> Feed(TerminalInputDecoder decoder, string text)
    {
        var inputs = new List<TerminalInput>();
        for (var i = 0; i < text.Length; i++)
        {
            var info = new ConsoleKeyInfo(text[i], 0, shift: false, alt: false, control: false);
            inputs.AddRange(decoder.Feed(info, moreQueued: i < text.Length - 1));
        }

        return inputs;
    }

    private static TerminalInput.Pointer Pointer(PointerInput pointer) => new(pointer);

    private static TerminalInput.Key Key(BrowseKey key) => new(key);

    [TestMethod]
    public void A_left_press_and_release_arrive_at_the_zero_based_cell()
    {
        var inputs = Feed(new TerminalInputDecoder(), "\u001B[<0;10;5M\u001B[<0;12;5m");

        inputs.Should().Equal(
            Pointer(new PointerInput.Press(new ScreenCell(9, 4), MouseButton.Primary, EventModifiers.None)),
            Pointer(new PointerInput.Release(new ScreenCell(11, 4), MouseButton.Primary, EventModifiers.None)));
    }

    [TestMethod]
    public void A_press_carries_the_shift_alt_and_control_bits()
    {
        var inputs = Feed(new TerminalInputDecoder(), "\u001B[<4;1;2M\u001B[<24;1;2M");

        inputs.Should().Equal(
            Pointer(new PointerInput.Press(new ScreenCell(0, 1), MouseButton.Primary, EventModifiers.Shift)),
            Pointer(new PointerInput.Press(new ScreenCell(0, 1), MouseButton.Primary, EventModifiers.Alt | EventModifiers.Control)));
    }

    [TestMethod]
    public void Middle_button_reports_include_press_and_release_modifiers()
    {
        var inputs = Feed(new TerminalInputDecoder(), "\u001B[<17;1;2M\u001B[<9;1;2m");

        inputs.Should().Equal(
            Pointer(new PointerInput.Press(new ScreenCell(0, 1), MouseButton.Auxiliary, EventModifiers.Control)),
            Pointer(new PointerInput.Release(new ScreenCell(0, 1), MouseButton.Auxiliary, EventModifiers.Alt)));
    }

    [TestMethod]
    public void Motion_without_a_button_is_a_move_and_with_the_left_button_a_drag()
    {
        var inputs = Feed(new TerminalInputDecoder(), "\u001B[<35;12;7M\u001B[<32;3;4M\u001B[<34;3;4M");

        inputs.Should().Equal(
            Pointer(new PointerInput.Move(new ScreenCell(11, 6))),
            Pointer(new PointerInput.Drag(new ScreenCell(2, 3))),
            Pointer(new PointerInput.Move(new ScreenCell(2, 3))));
    }

    [TestMethod]
    public void A_bracketed_paste_is_one_input_with_its_line_breaks_as_line_feeds()
    {
        var inputs = Feed(new TerminalInputDecoder(), "j\u001B[200~one\r\ntwo\rq [x]~\u001B[201~k");

        inputs.Should().Equal(
            Key(new BrowseKey.Text('j')),
            new TerminalInput.Paste("one\ntwo\nq [x]~"),
            Key(new BrowseKey.Text('k')));
    }

    [TestMethod]
    public void Wheel_up_and_down_scroll_and_other_buttons_are_ignored()
    {
        var inputs = Feed(new TerminalInputDecoder(), "\u001B[<64;1;1M\u001B[<65;1;1M\u001B[<66;1;1M\u001B[<2;1;1M\u001B[<129;1;1M");

        inputs.Should().Equal(Pointer(new PointerInput.Wheel(-1)), Pointer(new PointerInput.Wheel(1)));
    }

    [TestMethod]
    public void Keys_around_a_report_still_arrive_as_keys()
    {
        var inputs = Feed(new TerminalInputDecoder(), "j\u001B[<0;1;2Mk");

        inputs.Should().Equal(
            Key(new BrowseKey.Text('j')),
            Pointer(new PointerInput.Press(new ScreenCell(0, 1), MouseButton.Primary, EventModifiers.None)),
            Key(new BrowseKey.Text('k')));
    }

    [TestMethod]
    public void A_lone_escape_is_a_key_press()
    {
        var decoder = new TerminalInputDecoder();
        var escape = new ConsoleKeyInfo('\u001B', ConsoleKey.Escape, shift: false, alt: false, control: false);

        decoder.Feed(escape, moreQueued: false).Should().Equal(Key(new BrowseKey.Named(NamedKey.Escape)));
    }

    [TestMethod]
    public void An_escape_followed_by_a_key_gives_both()
    {
        var inputs = Feed(new TerminalInputDecoder(), "\u001Bx");

        inputs.Should().Equal(Key(new BrowseKey.Named(NamedKey.Escape)), Key(new BrowseKey.Text('x')));
    }

    [TestMethod]
    public void Unknown_and_malformed_sequences_are_dropped_not_typed()
    {
        var inputs = Feed(new TerminalInputDecoder(), "\u001B[15~\u001B[<0;0;5M\u001B[<0;1Mz");

        inputs.Should().Equal(Key(new BrowseKey.Text('z')));
    }

    [TestMethod]
    public void A_graphics_reply_is_one_input_and_none_of_it_is_typed()
    {
        var inputs = Feed(new TerminalInputDecoder(), "\u001B_Gi=2;OK\u001B\\\u001B_Gi=1;EINVAL: invalid data\u001B\\q");

        inputs.Should().Equal(
            new TerminalInput.GraphicsReply(2, Ok: true),
            new TerminalInput.GraphicsReply(1, Ok: false),
            Key(new BrowseKey.Text('q')));
    }

    [TestMethod]
    public void A_graphics_reply_ends_at_a_backslash_whose_escape_the_console_dropped()
    {
        var inputs = Feed(new TerminalInputDecoder(), "\u001B_Gi=1;ENOENT: image not found\\j");

        inputs.Should().Equal(new TerminalInput.GraphicsReply(1, Ok: false), Key(new BrowseKey.Text('j')));
    }

    [TestMethod]
    public void A_graphics_reply_split_across_two_reads_is_still_one_input()
    {
        var decoder = new TerminalInputDecoder();

        var inputs = Feed(decoder, "\u001B_Gi=1;EINV");
        inputs.AddRange(Feed(decoder, "AL: x\\"));

        inputs.Should().Equal(new TerminalInput.GraphicsReply(1, Ok: false));
    }

    [TestMethod]
    public void A_mouse_report_after_a_graphics_reply_still_arrives()
    {
        var inputs = Feed(new TerminalInputDecoder(), "\u001B_Gi=1;ENOENT\u001B\\\u001B[<0;10;5M");

        inputs.Should().Equal(
            new TerminalInput.GraphicsReply(1, Ok: false),
            Pointer(new PointerInput.Press(new ScreenCell(9, 4), MouseButton.Primary, EventModifiers.None)));
    }
}
