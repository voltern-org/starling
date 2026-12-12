// SPDX-License-Identifier: Apache-2.0
using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Starling.Dom.Events;
using Starling.Headless.Browse.Terminal;
using Starling.Spec;
using static Starling.Headless.Tests.Terminal.TestKeys;
using MouseButton = Starling.Engine.MouseButton;

namespace Starling.Headless.Tests.Terminal;

[TestClass]
public sealed class BrowseLoopTests
{
    // A block link and a field at the top, so screen cells over the picture land on them.
    private const string HomePage = """
        <!doctype html><title>Home</title>
        <style>body { margin: 0 } a, input { display: block; height: 64px; width: 400px }</style>
        <a href="about.html">About us</a>
        <input name="email" aria-label="Email" value="a@b.test">
        <h1>Welcome</h1>
        <p>Intro text</p>
        <p>Fine print</p>
        <h3>Footer</h3>
        """;

    private const string AboutPage = "<!doctype html><title>About</title><h1>About Starling</h1>";

    private static readonly TerminalSize Wide = new(160, 12, new CellSize.Unknown());

    [TestMethod]
    [DataRow("")]
    [DataRow("<script>document.title = 'Home'</script>")]
    public async Task Blank_target_opens_a_second_tab_with_its_own_history(string script)
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", $"<title>Home</title><base target=_blank><a href='about.html'>About</a>{script}");
        var about = run.Page("about.html", AboutPage);
        run.Keys(Named(NamedKey.Enter), Char('b'), Char('q'), Char('y'));

        await run.RunAsync(home, BrowseView.Outline, CancellationToken.None);

        run.Screen.Lines[0].Should().Contain(about).And.Contain("2/2");
        run.Screen.Lines[1].Should().Be("> # About Starling");
    }

    [TestMethod]
    public async Task New_tab_accepts_an_address_and_switching_preserves_the_original_page()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        var about = run.Page("about.html", AboutPage);
        run.Keys(Char('j'), new BrowseKey.Chord('t', EventModifiers.Control)).Type(about)
            .Keys(Named(NamedKey.Enter), new BrowseKey.Chord('p', EventModifiers.Alt), Char('q'), Char('y'));

        await run.RunAsync(home, BrowseView.Outline, CancellationToken.None);

        run.Output.Should().Contain("About Starling");
        run.Screen.Lines[0].Should().Contain(home).And.Contain("1/2");
        run.Screen.Lines[2].Should().Be("> [field] Email: a@b.test");
    }

    [TestMethod]
    public async Task A_named_tab_is_reused_and_back_walks_only_its_history()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", "<a target=report href='a.html'>A</a><a target=report href='b.html'>B</a>");
        var first = run.Page("a.html", "<h1>First report</h1>");
        run.Page("b.html", "<h1>Second report</h1>");
        run.Keys(Named(NamedKey.Enter), new BrowseKey.Chord('n', EventModifiers.Alt), Char('j'), Named(NamedKey.Enter), Char('b'));

        var screen = await RunUntilQuitAsync(run, home);

        run.Output.Should().Contain("Second report");
        screen.Lines[0].Should().Contain(first).And.Contain("2/2");
        screen.Lines[1].Should().Be("> # First report");
    }

    [TestMethod]
    public async Task Toolbar_tabs_restore_the_picture_at_the_new_size_and_closing_the_last_tab_quits()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        var about = run.Page("about.html", AboutPage);
        run.Pointers(Press(152), Release(152)).Paste(about).Keys(Named(NamedKey.Enter))
            .Resize(new TerminalSize(100, 15, new CellSize.Unknown()))
            .Pointers(Press(82), Release(82), Press(86), Release(86), Press(89), Release(89), Press(97));

        var exit = await run.RunAsync(home, BrowseView.Picture, CancellationToken.None);

        exit.Should().Be(BrowseApp.ExitQuit);
        run.Output.Should().Contain("1/2").And.Contain("2/2");
        run.ScreenBeforeLeave.Lines[0].Should().Contain(home).And.NotContain("1/2");
        run.ScreenBeforeLeave.Picture.Should().Be(new ShownPicture(1, 100, 13));
        run.Output.Should().NotContain("close all tabs");
    }

    [TestMethod]
    public async Task Close_all_requires_confirmation_and_cancel_preserves_the_address_and_tabs()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        run.Pointers(Press(152), Release(152)).Type("draft").Pointers(Press(158), Release(158))
            .Keys(Named(NamedKey.Enter)).Type("-kept").Pointers(Press(158), Release(158))
            .Keys(Char('n'), new BrowseKey.Chord('p', EventModifiers.Alt), Char('q'), Char('y'));

        (await run.RunAsync(home, BrowseView.Outline, CancellationToken.None)).Should().Be(BrowseApp.ExitQuit);

        run.Output.Should().Contain("draft-kept").And.Contain("Do you want to close all tabs? [y/N]");
        run.ScreenBeforeLeave.Lines[0].Should().Contain(home).And.Contain("1/2");
        run.ScreenBeforeLeave.Lines[^1].Should().Be("Do you want to close all tabs? [y/N]");
    }

    [TestMethod]
    public async Task Opens_the_start_page_in_the_outline_and_quits_with_zero()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        run.Keys(Char('j'), Char('q'));

        var exit = await run.RunAsync(home, BrowseView.Outline, CancellationToken.None);

        exit.Should().Be(BrowseApp.ExitQuit);
        run.Output.IndexOf(BrowseLoop.LoadingStatus, StringComparison.Ordinal)
            .Should().BeLessThan(run.Output.IndexOf("Welcome", StringComparison.Ordinal));
        var screen = run.Screen;
        screen.Lines[0].Should().StartWith($" ←  →  ↻  {home} ").And.EndWith(" Home  +  EXIT ");
        screen.Lines.Skip(1).Take(6).Should().Equal(
            "  [link] About us",
            "> [field] Email: a@b.test",
            "  # Welcome",
            "  Intro text",
            "  Fine print",
            "  ### Footer");
        screen.InAlternateScreen.Should().BeFalse();
    }

    [TestMethod]
    public async Task Reports_working_while_a_page_loads_then_idle_and_clears_on_quit()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        run.Keys(Char('q'));

        await run.RunAsync(home, BrowseView.Outline, CancellationToken.None);

        run.Screen.StatusReports.Should().Equal(
            ProgramStatus.Working($"Loading {home}"),
            ProgramStatus.Idle,
            ProgramStatus.Clear);
    }

    [TestMethod]
    public async Task Enter_on_a_link_opens_its_page_and_back_and_forward_walk_history()
    {
        var followed = await HistoryAsync(Named(NamedKey.Enter));
        var back = await HistoryAsync(Named(NamedKey.Enter), Char('b'));
        var forward = await HistoryAsync(Named(NamedKey.Enter), Char('b'), Char('f'));

        followed.Lines[0].Should().Contain("/about.html ");
        followed.Lines[1].Should().Be("> # About Starling");
        back.Lines[0].Should().Contain("/home.html ");
        forward.Lines[0].Should().Contain("/about.html ");
    }

    private static async Task<ScreenReplay> HistoryAsync(params BrowseKey[] keys)
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        run.Page("about.html", AboutPage);
        return await RunUntilQuitAsync(run, home, keys);
    }

    [TestMethod]
    public async Task Editing_a_field_sets_its_value_on_the_page()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        run.Keys(Char('j'), Named(NamedKey.Enter), Named(NamedKey.Backspace)).Type("x").Keys(Named(NamedKey.Enter), Char('q'));

        await run.RunAsync(home, BrowseView.Outline, CancellationToken.None);

        run.Screen.Lines[2].Should().Be("> [field] Email: a@b.tesx");
    }

    [TestMethod]
    public async Task The_url_prompt_opens_the_typed_page()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        var about = run.Page("about.html", AboutPage);
        run.Keys(Char('o')).Type(about).Keys(Named(NamedKey.Enter), Char('q'));

        await run.RunAsync(home, BrowseView.Outline, CancellationToken.None);

        run.Screen.Lines[0].Should().Contain(about);
    }

    [TestMethod]
    public async Task A_new_page_starts_with_its_first_row_selected()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        var other = run.Page("other.html", HomePage.Replace("<title>Home</title>", "<title>Other</title>", StringComparison.Ordinal));
        run.Keys(Char('G'), Char('o')).Type(other).Keys(Named(NamedKey.Enter));

        var screen = await RunUntilQuitAsync(run, home);

        screen.Lines[0].Should().Contain(other);
        screen.Lines[1].Should().Be("> [link] About us");
    }

    [TestMethod]
    public async Task A_failed_load_shows_the_error_and_keeps_the_page()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        run.Keys(Char('o')).Type(home + ".missing").Keys(Named(NamedKey.Enter), Char('q'));

        await run.RunAsync(home, BrowseView.Outline, CancellationToken.None);

        var screen = run.Screen;
        screen.Lines[0].Should().Contain(home);
        screen.Lines[^1].Should().StartWith("File not found: ");
    }

    [TestMethod]
    public async Task A_failed_first_open_leaves_an_empty_page_that_ignores_navigation()
    {
        using var run = new BrowseRun(Wide);
        var missing = run.Page("home.html", HomePage) + ".missing";
        run.Keys(Char('j'), Named(NamedKey.Enter), Char(']'), Char('q'));

        var exit = await run.RunAsync(missing, BrowseView.Outline, CancellationToken.None);

        exit.Should().Be(BrowseApp.ExitQuit);
        run.Screen.Lines[0].Should().Contain(missing);
        run.Screen.Lines[^1].Should().StartWith("File not found: ");
    }

    [TestMethod]
    public async Task Reload_keeps_the_selected_row()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        run.Keys(Char('G'), Char('r'), Char('q'));

        await run.RunAsync(home, BrowseView.Outline, CancellationToken.None);

        run.Screen.Lines[6].Should().Be("> ### Footer");
    }

    [TestMethod]
    public async Task A_smaller_terminal_redraws_with_the_cursor_in_view()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        run.Keys(Char('G')).Resize(new TerminalSize(17, 4, new CellSize.Unknown())).Pointers(Press(14), Release(14));

        await run.RunAsync(home, BrowseView.Outline, CancellationToken.None);

        run.Screen.Lines.Take(4).Should().Equal(" ←  →  ↻  f EXIT ", "  Fine print", "> ### Footer", "");
    }

    [TestMethod]
    public async Task The_picture_view_draws_the_page_below_the_title_and_v_returns_to_the_outline()
    {
        using var run = new BrowseRun(new TerminalSize(160, 60, new CellSize.Unknown()));
        var home = run.Page("home.html", HomePage);
        var started = await RunUntilQuitAsync(run, home, BrowseView.Picture);

        started.Picture.Should().Be(new ShownPicture(1, 160, 58));
        started.ReportsPointer.Should().BeTrue();

        using var toggled = new BrowseRun(new TerminalSize(160, 60, new CellSize.Unknown()));
        var screen = await RunUntilQuitAsync(toggled, toggled.Page("home.html", HomePage), BrowseView.Picture, Char('v'));

        screen.LastPicture.Should().Be(new ShownPicture(1, 160, 58));
        screen.Picture.Should().BeNull();
        screen.ReportsPointer.Should().BeFalse();
        screen.Lines[1].Should().Be("> [link] About us");
    }

    [TestMethod]
    public async Task Picture_view_shows_the_first_layout_while_loading_then_the_changed_page()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", """
            <!doctype html><title>First</title><body style="background: red">
            <script>
              window.addEventListener('load', () => {
                document.body.style.background = 'blue';
                document.title = 'Loaded';
              });
            </script>
            """);

        var screen = await RunUntilQuitAsync(run, home, BrowseView.Picture);

        var output = run.Output;
        var idle = output.IndexOf(ProgramStatus.Idle, StringComparison.Ordinal);
        var loading = new ScreenReplay(output[..idle]);
        loading.Picture.Should().Be(new ShownPicture(1, Wide.Columns, Wide.Rows - 2));
        loading.Lines[0].Should().Contain($"■  {home}");
        loading.Lines[^1].Should().Be(BrowseLoop.LoadingStatus);
        new ScreenReplay(output[idle..]).LastPicture.Should().Be(loading.Picture);
        screen.Lines[0].Should().Contain("Loaded");
    }

    [TestMethod]
    public async Task The_picture_view_shows_no_picture_when_the_first_open_fails()
    {
        using var run = new BrowseRun(new TerminalSize(160, 60, new CellSize.Unknown()));
        var missing = run.Page("home.html", HomePage) + ".missing";

        var screen = await RunUntilQuitAsync(run, missing, BrowseView.Picture);

        screen.LastPicture.Should().BeNull();
        screen.ReportsPointer.Should().BeFalse();
        screen.Lines[^1].Should().StartWith("File not found: ");
    }

    [TestMethod]
    public async Task Tab_and_enter_in_the_picture_view_activate_the_selected_control()
    {
        using var run = new BrowseRun(new TerminalSize(160, 60, new CellSize.Unknown()));
        var home = run.Page("home.html", HomePage);
        run.Page("about.html", AboutPage);

        var screen = await RunUntilQuitAsync(run, home, BrowseView.Picture, Named(NamedKey.Tab), Named(NamedKey.ShiftTab), Named(NamedKey.Enter));

        screen.Lines[0].Should().Contain("/about.html ");
        screen.Picture.Should().Be(new ShownPicture(1, 160, 58));
    }

    [TestMethod]
    public async Task Enter_on_a_link_in_the_picture_view_keeps_the_picture_up_while_the_page_loads()
    {
        using var run = new BrowseRun(new TerminalSize(160, 60, new CellSize.Unknown()));
        var home = run.Page("home.html", HomePage);
        run.Page("about.html", AboutPage);

        var screen = await RunUntilQuitAsync(run, home, BrowseView.Picture, Named(NamedKey.Enter));

        screen.Lines[0].Should().Contain("/about.html ");
        var beforeLeave = run.Output[..run.Output.LastIndexOf(AnsiFrame.ClearPicturesSequence + AnsiFrame.LeaveSequence, StringComparison.Ordinal)];
        beforeLeave.Should().NotContain(AnsiFrame.ClearPicturesSequence);
    }

    [TestMethod]
    public async Task A_click_on_a_link_in_the_picture_opens_its_page()
    {
        using var run = new BrowseRun(new TerminalSize(160, 60, new CellSize.Unknown()));
        var home = run.Page("home.html", HomePage);
        run.Page("about.html", AboutPage);
        run.Pointers(new PointerInput.Press(new ScreenCell(2, 2), MouseButton.Primary, EventModifiers.None),
            new PointerInput.Release(new ScreenCell(2, 2), MouseButton.Primary, EventModifiers.None));

        var screen = await RunUntilQuitAsync(run, home, BrowseView.Picture);

        screen.Lines[0].Should().Contain("/about.html ");
        screen.Picture.Should().Be(new ShownPicture(1, 160, 58));
    }

    [TestMethod]
    public async Task Middle_click_leaves_the_original_picture_active_and_ignores_tab_controls()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        run.Page("about.html", AboutPage);
        run.Pointers(new PointerInput.Press(new ScreenCell(158, 0), MouseButton.Auxiliary, EventModifiers.None),
            new PointerInput.Release(new ScreenCell(158, 0), MouseButton.Auxiliary, EventModifiers.None),
            new PointerInput.Press(new ScreenCell(2, 2), MouseButton.Auxiliary, EventModifiers.None),
            new PointerInput.Release(new ScreenCell(2, 2), MouseButton.Auxiliary, EventModifiers.None));

        var screen = await RunUntilQuitAsync(run, home, BrowseView.Picture);

        screen.Lines[0].Should().Contain(home).And.Contain("1/2");
        screen.Picture.Should().Be(new ShownPicture(1, 160, 10));
    }

    [TestMethod]
    [DataRow(16, 0)]
    [DataRow(0, 16)]
    [DataRow(1, 1)]
    public async Task Modified_picture_click_loads_the_next_tab_without_switching(int down, int up)
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        var about = run.Page("about.html", AboutPage);
        run.Pointers(TerminalInputDecoder.ParseSgrMouse($"<{down};3;3", 'M')!,
            TerminalInputDecoder.ParseSgrMouse($"<{up};3;3", 'm')!);

        var screen = await RunUntilQuitAsync(run, home, BrowseView.Picture, new BrowseKey.Chord('n', EventModifiers.Alt), Char('v'));

        run.Output.Should().Contain("1/2");
        screen.Lines[0].Should().Contain(about).And.Contain("2/2");
        screen.Lines[1].Should().Be("> # About Starling");
    }

    [TestMethod]
    public async Task Background_failure_appears_when_switching_to_the_tab()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        run.Pointers(TerminalInputDecoder.ParseSgrMouse("<16;3;3", 'M')!, TerminalInputDecoder.ParseSgrMouse("<16;3;3", 'm')!);

        var screen = await RunUntilQuitAsync(run, home, BrowseView.Picture, new BrowseKey.Chord('w', EventModifiers.Control));

        run.Output.Should().Contain("1/2");
        screen.Lines[0].Should().Contain("about.html");
        screen.Lines[^1].Should().StartWith("File not found: ");
    }

    [TestMethod]
    public async Task A_click_on_a_link_in_a_picture_at_scale_2_opens_its_page()
    {
        // The cell centres on CSS y 40, inside the 64 pixel link. Read as CSS, its device y of 80 would hit the field below.
        using var run = new BrowseRun(new TerminalSize(160, 60, new CellSize.Pixels(16, 32)));
        var home = run.Page("home.html", HomePage);
        run.Page("about.html", AboutPage);
        run.Pointers(new PointerInput.Press(new ScreenCell(2, 3), MouseButton.Primary, EventModifiers.None),
            new PointerInput.Release(new ScreenCell(2, 3), MouseButton.Primary, EventModifiers.None));

        var screen = await RunUntilQuitAsync(run, home, BrowseView.Picture);

        screen.Lines[0].Should().Contain("/about.html ");
        screen.Picture.Should().Be(new ShownPicture(1, 160, 58));
    }

    [TestMethod]
    public async Task A_click_on_a_text_field_in_the_picture_types_into_the_page_until_escape()
    {
        using var run = new BrowseRun(new TerminalSize(160, 60, new CellSize.Unknown()));
        var home = run.Page("home.html", HomePage);
        run.Pointers(new PointerInput.Press(new ScreenCell(2, 6), MouseButton.Primary, EventModifiers.None),
            new PointerInput.Release(new ScreenCell(2, 6), MouseButton.Primary, EventModifiers.None))
            .Keys(Named(NamedKey.End)).Type("xq");

        var typing = await RunUntilQuitAsync(run, home, BrowseView.Picture, Named(NamedKey.Escape), Char('v'));

        typing.Lines[2].Should().EndWith("[field] Email: a@b.testxq");
    }

    [TestMethod]
    public async Task The_bottom_line_shows_typing_while_keys_go_to_the_page()
    {
        using var run = new BrowseRun(new TerminalSize(160, 60, new CellSize.Unknown()));
        var home = run.Page("home.html", HomePage);
        run.Keys(Char('i'), Char('q'));

        var screen = await RunUntilQuitAsync(run, home, BrowseView.Picture, Named(NamedKey.Escape));

        run.Output.Should().Contain(OutlineRenderer.TypingStatus);
        screen.Lines[^1].Should().NotBe(OutlineRenderer.TypingStatus);
    }

    [TestMethod]
    public async Task A_terminal_paste_goes_into_the_focused_field()
    {
        using var run = new BrowseRun(new TerminalSize(160, 60, new CellSize.Unknown()));
        var home = run.Page("home.html", HomePage);
        run.Pointers(new PointerInput.Press(new ScreenCell(2, 6), MouseButton.Primary, EventModifiers.None),
            new PointerInput.Release(new ScreenCell(2, 6), MouseButton.Primary, EventModifiers.None))
            .Keys(new BrowseKey.Chord('a', EventModifiers.Control)).Paste("me@example.test");

        var screen = await RunUntilQuitAsync(run, home, BrowseView.Picture, Named(NamedKey.Escape), Char('v'));

        screen.Lines[2].Should().EndWith("[field] Email: me@example.test");
    }

    [TestMethod]
    public async Task Copying_a_selection_sends_it_to_the_terminal_clipboard()
    {
        using var run = new BrowseRun(new TerminalSize(160, 60, new CellSize.Unknown()));
        var home = run.Page("home.html", """
            <!doctype html><title>Copy</title>
            <style>body { margin: 0; font: 16px/32px sans-serif } p { margin: 0; white-space: nowrap }</style>
            <p>Copy this line</p>
            """);
        run.Pointers(
            new PointerInput.Press(new ScreenCell(0, 1), MouseButton.Primary, EventModifiers.None),
            new PointerInput.Drag(new ScreenCell(80, 1)),
            new PointerInput.Release(new ScreenCell(80, 1), MouseButton.Primary, EventModifiers.None));

        var screen = await RunUntilQuitAsync(run, home, BrowseView.Picture, Char('y'));

        run.Output.Should().Contain(AnsiFrame.CopySequence("Copy this line"));
        screen.Lines[^1].Should().Be(BrowseLoop.CopiedStatus);
    }

    [TestMethod]
    [Spec("css-transitions-1", "https://www.w3.org/TR/css-transitions-1/#starting")]
    public async Task Hover_paints_intermediate_frames_and_finishes_without_more_input()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("animate.html", """
            <!doctype html><title>Start</title>
            <style>body{margin:0}div{height:80px;background:red;transition:background-color 400ms linear}
            div:hover{background:blue}</style><div></div>
            <script>document.addEventListener('transitionend', () => document.title = 'Finished')</script>
            """);
        run.Pointers(new PointerInput.Move(new ScreenCell(2, 1)));
        run.QuitWhenShown("Finished");

        await run.RunAsync(home, BrowseView.Picture, CancellationToken.None);

        run.Output.Should().Contain("Finished");
        run.Output.Split("a=T,", StringSplitOptions.None).Length.Should().BeGreaterThan(3);
    }

    [TestMethod]
    public async Task A_link_changes_the_terminal_pointer_until_exit_without_a_repaint()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        run.Pointers(new PointerInput.Move(new ScreenCell(2, 1)));
        await RunUntilQuitAsync(run, home, BrowseView.Picture);

        run.Screen.StatusReports.Where(static s => s.StartsWith("\u001B]22;", StringComparison.Ordinal))
            .Should().Equal("\u001B]22;pointer\u001B\\", "\u001B]22;\u001B\\");
    }

    [TestMethod]
    public async Task A_hover_that_changes_the_page_shows_in_the_outline()
    {
        using var run = new BrowseRun(new TerminalSize(160, 60, new CellSize.Unknown()));
        var home = run.Page("hover.html", """
            <!doctype html><title>Hover</title>
            <style>body { margin: 0 } #h { height: 64px; margin: 0 }</style>
            <p id="h">Point here</p>
            <script>
              document.getElementById('h').addEventListener('mouseover', function () {
                document.getElementById('h').textContent = 'Hovered';
              });
            </script>
            """);
        run.Pointers(new PointerInput.Move(new ScreenCell(2, 2)));

        var screen = await RunUntilQuitAsync(run, home, BrowseView.Picture, Char('v'));

        screen.Text.Should().Contain("Hovered");
    }

    [TestMethod]
    public async Task The_page_lays_out_at_the_terminal_size_and_follows_the_last_resize()
    {
        using var run = new BrowseRun(new TerminalSize(160, 60, new CellSize.Unknown()));
        var page = run.Page("width.html", """
            <!doctype html><title>Width</title>
            <p id="w">unset</p>
            <script>
              function show() { document.getElementById('w').textContent = 'width ' + innerWidth; }
              show();
              addEventListener('resize', show);
            </script>
            """);
        var started = await RunUntilQuitAsync(run, page, BrowseView.Picture, Char('v'));

        started.Lines[1].Should().Be("> width 1280");

        using var resized = new BrowseRun(new TerminalSize(160, 60, new CellSize.Unknown()));
        var again = resized.Page("width.html", File.ReadAllText(new Uri(page).LocalPath));
        resized.Resize(new TerminalSize(100, 30, new CellSize.Unknown())).Resize(new TerminalSize(80, 24, new CellSize.Unknown()));
        var screen = await RunUntilQuitAsync(resized, again, BrowseView.Picture, Char('v'));

        screen.LastPicture.Should().Be(new ShownPicture(1, 80, 22));
        screen.Lines[1].Should().Be("> width 640");
    }

    [TestMethod]
    public async Task Cancellation_while_waiting_for_keys_leaves_the_alternate_screen()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var act = () => run.RunAsync(home, BrowseView.Picture, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        run.Screen.InAlternateScreen.Should().BeFalse();
        run.Screen.Picture.Should().BeNull();
        run.Screen.ReportsPointer.Should().BeFalse();
    }

    [TestMethod]
    public async Task A_driver_failure_still_leaves_the_alternate_screen()
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        run.Driver.Dispose();

        var act = () => run.RunAsync(home, BrowseView.Outline, CancellationToken.None);

        await act.Should().ThrowAsync<ObjectDisposedException>();
        run.Screen.InAlternateScreen.Should().BeFalse();
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Toolbar_opens_a_pasted_url_and_walks_history(bool picture, bool forward)
    {
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        var about = run.Page("about.html", AboutPage);
        run.Pointers(Press(12), Release(12)).Paste(about).Keys(Named(NamedKey.Enter))
            .Pointers(Press(1), Release(1));
        if (forward)
        {
            run.Pointers(Press(4), Release(4));
        }

        run.Pointers(Press(7), Release(7));

        var screen = await RunUntilQuitAsync(run, home, picture ? BrowseView.Picture : BrowseView.Outline);

        screen.Lines[0].Should().Contain(forward ? about : home);
        var selected = forward ? "# About Starling" : "[link] About us";
        screen.Lines[^1].Should().Be(picture ? selected : "");
    }

    [TestMethod]
    public async Task Close_interrupts_a_pending_load_and_leaves_the_terminal()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var run = new BrowseRun(Wide);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = run.RunAsync($"http://{listener.LocalEndpoint}/", BrowseView.Picture, timeout.Token);
        using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
        run.Pointers(Press(Wide.Columns - 2));

        (await running).Should().Be(BrowseApp.ExitQuit);
        run.Output.Should().Contain(AnsiFrame.LeaveSequence);
    }

    [TestMethod]
    public async Task Refresh_retries_the_start_address_after_stop()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var run = new BrowseRun(Wide);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = run.RunAsync($"http://{listener.LocalEndpoint}/", BrowseView.Picture, timeout.Token);
        using var first = await listener.AcceptTcpClientAsync(timeout.Token);
        // Stop an in-flight request. An unused connection can serve the retry.
        using var request = new StreamReader(first.GetStream());
        (await request.ReadLineAsync(timeout.Token)).Should().StartWith("GET / ");
        run.Keys(Named(NamedKey.Escape), Char('r'));
        using var retry = await listener.AcceptTcpClientAsync(timeout.Token);
        using var retried = new StreamReader(retry.GetStream());
        (await retried.ReadLineAsync(timeout.Token)).Should().StartWith("GET / ");
        run.Pointers(Press(7), Release(7)).Keys(Char('q'));

        (await running).Should().Be(BrowseApp.ExitQuit);
        run.Screen.Lines[0].Should().StartWith($" ←  →  ↻  http://{listener.LocalEndpoint}/");
        run.Screen.Lines[^1].Should().Be("Stopped");
    }

    [TestMethod]
    public async Task Stop_interrupts_a_pending_request_and_keeps_the_previous_page()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var run = new BrowseRun(Wide);
        var home = run.Page("home.html", HomePage);
        var target = $"http://{listener.LocalEndpoint}/slow";
        run.Keys(Char('o')).Paste(target).Keys(Named(NamedKey.Enter));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = run.RunAsync(home, BrowseView.Outline, timeout.Token);
        using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
        run.Pointers(Press(7), Release(7)).Keys(Char('q'));

        (await running).Should().Be(BrowseApp.ExitQuit);
        run.Output.Should().Contain(" ←  →  ■ ").And.Contain(target);
        run.Screen.Lines[0].Should().Contain(home);
        run.Screen.Lines[1].Should().Be("> [link] About us");
        run.Screen.Lines[^1].Should().Be("Stopped");
    }

    private static PointerInput.Press Press(int column) => new(new ScreenCell(column, 0), MouseButton.Primary, EventModifiers.None);

    private static PointerInput.Release Release(int column) => new(new ScreenCell(column, 0), MouseButton.Primary, EventModifiers.None);

    private static async Task<ScreenReplay> RunUntilQuitAsync(BrowseRun run, string url, params BrowseKey[] keys) =>
        await RunUntilQuitAsync(run, url, BrowseView.Outline, keys);

    /// <summary>Returns the screen as it was just before the browser quit.</summary>
    private static async Task<ScreenReplay> RunUntilQuitAsync(BrowseRun run, string url, BrowseView view, params BrowseKey[] keys)
    {
        run.Keys(keys).Keys(Char('q'), Char('y'));
        await run.RunAsync(url, view, CancellationToken.None);
        return run.ScreenBeforeLeave;
    }
}
