// SPDX-License-Identifier: Apache-2.0
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Starling.Headless.Browse;
using Starling.Headless.Browse.Terminal;

namespace Starling.Headless.Tests.Terminal;

[TestClass]
public sealed partial class TerminalScreenTests
{
    private static readonly IReadOnlyList<FrameLine> Frame = [new FrameLine("title", LineStyle.Plain)];

    private readonly MemoryStream _output = new();

    private static PlacedPicture Picture(int seed)
    {
        var rgba = new byte[8 * 4 * 4];
        new Random(seed).NextBytes(rgba);
        return new PlacedPicture(new PagePicture(rgba, 8, 4, 1), new PictureBox(4, 2));
    }

    // Returns what the screen wrote since the last call.
    private string Written()
    {
        var text = Encoding.UTF8.GetString(_output.ToArray());
        _output.SetLength(0);
        return text;
    }

    private static string? SharedSegment(string written) =>
        SharedPicture().Match(written) is { Success: true } match
            ? Encoding.ASCII.GetString(Convert.FromBase64String(match.Groups[1].Value))
            : null;

    private static byte[]? InlinePixels(string written)
    {
        if (InlinePicture().Match(written) is not { Success: true } match)
        {
            return null;
        }

        using var zlib = new ZLibStream(new MemoryStream(Convert.FromBase64String(match.Groups[1].Value)), CompressionMode.Decompress);
        using var pixels = new MemoryStream();
        zlib.CopyTo(pixels);
        return pixels.ToArray();
    }

    private TerminalScreen ScreenWithSharedMemory()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("Shared memory pictures are sent on macOS only.");
        }

        var screen = new TerminalScreen(_output);
        screen.AskForSharedMemory();
        Query().IsMatch(Written()).Should().BeTrue();
        screen.Accept(new TerminalInput.GraphicsReply(AnsiFrame.QueryImageId, Ok: true));
        return screen;
    }

    [TestMethod]
    public void Pictures_go_in_the_command_until_the_terminal_says_it_can_read_shared_memory()
    {
        var screen = new TerminalScreen(_output);
        var picture = Picture(1);
        screen.AskForSharedMemory();
        Written();

        screen.Draw(Frame, picture);

        InlinePixels(Written()).Should().Equal(picture.Picture.Rgba);
        screen.Leave();
    }

    [TestMethod]
    public void A_terminal_that_cannot_read_the_asked_segment_keeps_getting_pictures_in_the_command()
    {
        var screen = new TerminalScreen(_output);
        var picture = Picture(1);
        screen.AskForSharedMemory();
        screen.Accept(new TerminalInput.GraphicsReply(AnsiFrame.QueryImageId, Ok: false));
        Written();

        screen.Draw(Frame, picture);

        InlinePixels(Written()).Should().Equal(picture.Picture.Rgba);
        screen.Leave();
    }

    [TestMethod]
    public void After_a_yes_each_picture_goes_in_its_own_segment_and_unread_segments_are_removed_on_leave()
    {
        var screen = ScreenWithSharedMemory();

        screen.Draw(Frame, Picture(1));
        var first = Written();
        screen.Draw(Frame, Picture(2));
        var second = Written();
        screen.Leave();

        first.Should().Contain("a=T,t=s,f=32,s=8,v=4,i=1,q=1,C=1,c=4,r=2;");
        InlinePixels(first).Should().BeNull();
        SharedSegment(first).Should().NotBeNull().And.NotBe(SharedSegment(second));
        SharedMemoryFrame.Unlink(SharedSegment(first)!).Should().BeFalse();
        SharedMemoryFrame.Unlink(SharedSegment(second)!).Should().BeFalse();
    }

    [TestMethod]
    public void A_segment_exists_until_it_is_read_or_the_screen_is_left()
    {
        var screen = ScreenWithSharedMemory();

        screen.Draw(Frame, Picture(1));
        var segment = SharedSegment(Written())!;

        // Unlinking is what the terminal does after it reads the segment.
        SharedMemoryFrame.Unlink(segment).Should().BeTrue();
        screen.Leave();
    }

    [TestMethod]
    public void A_picture_the_terminal_could_not_read_is_sent_again_in_the_command_and_later_ones_too()
    {
        var screen = ScreenWithSharedMemory();
        var picture = Picture(1);
        var next = Picture(2);
        screen.Draw(Frame, picture);
        Written();

        screen.Accept(new TerminalInput.GraphicsReply(AnsiFrame.PictureImageId, Ok: false));
        screen.Draw(Frame, picture);
        var resent = Written();
        screen.Draw(Frame, next);
        var later = Written();
        screen.Leave();

        InlinePixels(resent).Should().Equal(picture.Picture.Rgba);
        InlinePixels(later).Should().Equal(next.Picture.Rgba);
    }

    [TestMethod]
    public void A_failed_picture_sent_in_the_command_is_not_sent_again()
    {
        var screen = new TerminalScreen(_output);
        var picture = Picture(1);
        screen.Draw(Frame, picture);
        Written();

        screen.Accept(new TerminalInput.GraphicsReply(AnsiFrame.PictureImageId, Ok: false));
        screen.Draw(Frame, picture);

        InlinePixels(Written()).Should().BeNull();
    }

    [TestMethod]
    public void A_frame_with_one_changed_line_writes_only_that_line()
    {
        var screen = new TerminalScreen(_output);
        screen.Draw([new("top", LineStyle.Plain), new("old", LineStyle.Plain), new("end", LineStyle.Plain)], null);
        Written();

        screen.Draw([new("top", LineStyle.Plain), new("new", LineStyle.Reverse), new("end", LineStyle.Plain)], null);

        Written().Should().Be("\u001B[2;1H\u001B[K\u001B[7mnew\u001B[0m");
    }

    [TestMethod]
    public void Replacing_a_picture_is_one_synchronized_terminal_update()
    {
        var screen = new TerminalScreen(_output);
        screen.Draw(Frame, Picture(1));
        Written();

        var next = Picture(2);
        screen.Draw(Frame, next);

        var update = Written();
        update.Should().StartWith("\u001B[?2026h").And.EndWith("\u001B[?2026l");
        InlinePixels(update).Should().Equal(next.Picture.Rgba);
    }

    [TestMethod]
    public void Local_changes_replace_one_strip_and_reverting_reveals_the_original_picture()
    {
        var screen = new TerminalScreen(_output);
        var original = Picture(1);
        Array.Fill(original.Picture.Rgba, byte.MaxValue);
        screen.Draw(Frame, original);
        Written();

        foreach (var row in new[] { 1, 0 })
        {
            var changed = Picture(1);
            Array.Fill(changed.Picture.Rgba, byte.MaxValue);
            var start = row * 64;
            changed.Picture.Rgba[start + 4] = 0;
            screen.Draw(Frame, changed);
            var update = Written();
            update.Should().Contain($"\u001B[{row + 2};1H\u001B_Ga=T,f=32,o=z,s=8,v=2,i=3,q=2,C=1,c=4,r=1,");
            InlinePixels(update).Should().Equal(changed.Picture.Rgba[start..(start + 64)]);
        }

        screen.Draw(Frame, original);
        Written().Should().Be("\u001B[?2026h\u001B_Ga=d,d=I,i=3,q=2\u001B\\\u001B[?2026l");
    }

    [TestMethod]
    public void A_transparent_change_removes_the_strip_and_replaces_the_whole_picture()
    {
        var screen = new TerminalScreen(_output);
        screen.Draw(Frame, Picture(1));
        Written();
        var opaque = Picture(1);
        Array.Fill(opaque.Picture.Rgba, byte.MaxValue, 0, 64);
        screen.Draw(Frame, opaque);
        Written().Should().Contain("i=3,");

        var transparent = Picture(1);
        transparent.Picture.Rgba[3] = 128;
        screen.Draw(Frame, transparent);
        var update = Written();
        update.Should().Contain("a=d,d=I,i=3").And.Contain("v=4,i=1,");
        InlinePixels(update).Should().Equal(transparent.Picture.Rgba);
    }

    [TestMethod]
    public void A_frame_and_picture_already_on_screen_write_nothing()
    {
        var screen = new TerminalScreen(_output);
        screen.Draw(Frame, Picture(1));
        Written();

        screen.Draw(Frame, Picture(1));

        Written().Should().BeEmpty();
    }

    [TestMethod]
    public void A_resized_terminal_gets_every_line_again()
    {
        var screen = new TerminalScreen(_output);
        screen.Draw(Frame, null);
        Written();

        screen.Resized();
        screen.Draw(Frame, null);

        Written().Should().Be("\u001B[1;1H\u001B[Ktitle");
    }

    [GeneratedRegex(@"\x1B_Ga=q,t=s,f=32,s=1,v=1,i=2;[A-Za-z0-9+/=]+\x1B\\")]
    private static partial Regex Query();

    [GeneratedRegex(@"\x1B_Ga=T,t=s,[^;]*;([A-Za-z0-9+/=]+)\x1B\\")]
    private static partial Regex SharedPicture();

    [GeneratedRegex(@"\x1B_Ga=T,f=32,o=z,[^;]*m=0;([A-Za-z0-9+/=]+)\x1B\\")]
    private static partial Regex InlinePicture();
}
