// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Threading.Channels;

namespace Starling.Headless.Browse.Terminal;

internal abstract record TerminalInput
{
    private TerminalInput()
    {
    }

    internal sealed record Key(BrowseKey Value) : TerminalInput;

    internal sealed record Resized(TerminalSize Size) : TerminalInput;

    internal sealed record Pointer(PointerInput Value) : TerminalInput;

    /// <summary>Text the user pasted into the terminal, with LF line breaks.</summary>
    internal sealed record Paste(string Text) : TerminalInput;

    /// <summary>The terminal's answer to the Kitty graphics command for image <paramref name="ImageId"/>.</summary>
    internal sealed record GraphicsReply(int ImageId, bool Ok) : TerminalInput;
}

internal sealed record PlacedPicture(PagePicture Picture, PictureBox Box);

/// <summary>Writes frames to a terminal's output and tracks what it shows.</summary>
internal sealed class TerminalScreen(Stream output)
{
    // Names past this many are the oldest, which the terminal has read and removed.
    private const int MaxTrackedSegments = 64;

    private readonly Queue<string> _segments = new();
    private bool _entered;

    // Null when the screen's lines are unknown.
    private IReadOnlyList<FrameLine>? _lines;
    private PlacedPicture? _shown;
    private bool _shownLost;
    private PictureTransport _transport = new PictureTransport.Inline();

    private abstract record PictureTransport
    {
        private PictureTransport()
        {
        }

        internal sealed record Inline : PictureTransport;

        /// <summary>The terminal has been asked whether it can read <paramref name="Segment"/>.</summary>
        internal sealed record Asked(string Segment) : PictureTransport;

        internal sealed record SharedMemory : PictureTransport;
    }

    /// <summary>Switches to the alternate screen and hides the cursor.</summary>
    public void Enter()
    {
        _entered = true;
        _lines = null;
        Write(AnsiFrame.EnterSequence);
    }

    /// <summary>
    /// Asks the terminal whether it can read this process's shared memory.
    /// Pictures go through shared memory once it answers yes, in a
    /// <see cref="TerminalInput.GraphicsReply"/> passed to <see cref="Accept"/>.
    /// </summary>
    public void AskForSharedMemory()
    {
        if (!OperatingSystem.IsMacOS() || _transport is not PictureTransport.Inline)
        {
            return;
        }

        if (WriteSegment([0, 0, 0, 0]) is { } segment)
        {
            _transport = new PictureTransport.Asked(segment);
            Write(AnsiFrame.SharedMemoryQuery(segment));
        }
    }

    /// <summary>
    /// Takes the terminal's answer to a graphics command. A picture the terminal
    /// could not read from shared memory is sent again by the next <see cref="Draw"/>.
    /// </summary>
    public void Accept(TerminalInput.GraphicsReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        switch (_transport)
        {
            case PictureTransport.Asked when reply.ImageId == AnsiFrame.QueryImageId:
                _transport = reply.Ok ? new PictureTransport.SharedMemory() : new PictureTransport.Inline();
                break;
            case PictureTransport.SharedMemory when reply.ImageId == AnsiFrame.PictureImageId && !reply.Ok:
                // The terminal drops the picture it was showing when a new one fails.
                _transport = new PictureTransport.Inline();
                _shownLost = true;
                break;
        }
    }

    /// <summary>Undoes <see cref="Enter"/>. Does nothing to the screen when Enter was not called.</summary>
    public void Leave()
    {
        // The terminal leaves a segment it could not open or had not read yet.
        while (OperatingSystem.IsMacOS() && _segments.TryDequeue(out var segment))
        {
            SharedMemoryFrame.Unlink(segment);
        }

        _transport = new PictureTransport.Inline();
        if (!_entered)
        {
            return;
        }

        _entered = false;
        Write((_shown is null ? "" : AnsiFrame.ClearPicturesSequence) + AnsiFrame.LeaveSequence + ProgramStatus.Clear);
        _shown = null;
    }

    /// <summary>The terminal may have dropped or rewrapped its lines, so the next <see cref="Draw"/> writes them all.</summary>
    public void Resized() => _lines = null;

    /// <summary>
    /// Makes the screen show the text frame, with <paramref name="picture"/> over its rows when there is one.
    /// Writes only the lines and the picture that differ from what the screen shows.
    /// </summary>
    public void Draw(IReadOnlyList<FrameLine> frame, PlacedPicture? picture)
    {
        // The terminal keeps a picture until told otherwise.
        // The toolbar needs clicks even when there is no picture.
        var clear = _shown is not null && picture is null
            ? AnsiFrame.ClearPicturesSequence + AnsiFrame.PointerOffSequence + AnsiFrame.ClickSequence
            : "";
        var draw = picture is null || (!_shownLost && Shows(picture)) ? "" : ComposePicture(picture);
        var pointerOn = _shown is null && picture is not null ? AnsiFrame.PointerOnSequence : "";
        Write(clear + AnsiFrame.Compose(frame, _lines) + draw + pointerOn);
        _lines = frame;
        _shown = picture;
        _shownLost = false;
    }

    private bool Shows(PlacedPicture picture) =>
        _shown is { } shown
        && shown.Box == picture.Box
        && shown.Picture.Width == picture.Picture.Width
        && shown.Picture.Height == picture.Picture.Height
        && shown.Picture.Rgba.AsSpan().SequenceEqual(picture.Picture.Rgba);

    private string ComposePicture(PlacedPicture picture)
    {
        if (_transport is PictureTransport.SharedMemory)
        {
            if (WriteSegment(picture.Picture.Rgba) is { } segment)
            {
                return AnsiFrame.ComposeSharedPicture(picture, segment);
            }

            _transport = new PictureTransport.Inline();
        }

        return AnsiFrame.ComposePicture(picture);
    }

    /// <summary>Returns null when this machine cannot make the segment.</summary>
    private string? WriteSegment(byte[] bytes)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }

        try
        {
            var segment = SharedMemoryFrame.Write(bytes);
            _segments.Enqueue(segment);
            if (_segments.Count > MaxTrackedSegments)
            {
                _segments.Dequeue();
            }

            return segment;
        }
        catch (Exception ex) when (ex is IOException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Asks the terminal to put <paramref name="text"/> on the system clipboard. A terminal that does not
    /// support it, or has it turned off, ignores the request.</summary>
    public void Copy(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Write(AnsiFrame.CopySequence(text));
    }

    /// <summary>Sends a Program Status Protocol report built by <see cref="ProgramStatus"/>.</summary>
    public void Report(string report) => Write(report);

    private void Write(string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        output.Write(Encoding.UTF8.GetBytes(text));
        output.Flush();
    }
}

internal static class AnsiFrame
{
    // Kitty graphics protocol. q=2 silences replies, which would arrive as key presses.
    public const string ClearPicturesSequence = "\u001B_Ga=d,d=A,q=2\u001B\\";
    private const int PictureChunkChars = 4096;

    public const int PictureImageId = 1;
    public const int QueryImageId = 2;

    // Bracketed paste (2004) marks pasted text, so a paste is not read as keys.
    public const string EnterSequence = "\u001B[?1049h\u001B[?7l\u001B[?25l\u001B[?2004h\u001B[2J" + ClickSequence;
    public const string LeaveSequence = PointerOffSequence + "\u001B[?2004l\u001B[0m\u001B[?25h\u001B[?7h\u001B[?1049l";

    // Press (1000), drag (1002) and any-motion (1003) tracking with SGR
    // coordinates (1006). A terminal without 1003 still reports clicks.
    public const string ClickSequence = "\u001B[?1000h\u001B[?1006h";
    public const string PointerOnSequence = ClickSequence + "\u001B[?1002h\u001B[?1003h";
    public const string PointerOffSequence = "\u001B[?1003l\u001B[?1002l\u001B[?1000l\u001B[?1006l";

    /// <summary>
    /// Builds the bytes that turn a screen showing <paramref name="shown"/> into
    /// one showing <paramref name="frame"/>: the lines that differ, each
    /// overwritten in place, so the terminal never shows a blank frame. Every
    /// line is written when <paramref name="shown"/> is null or has another
    /// line count. Each line is erased before it is written: erasing after a
    /// full-width line would also erase the last column, where the cursor stops.
    /// </summary>
    public static string Compose(IReadOnlyList<FrameLine> frame, IReadOnlyList<FrameLine>? shown)
    {
        if (shown?.Count != frame.Count)
        {
            shown = null;
        }

        var builder = new StringBuilder();
        for (var i = 0; i < frame.Count; i++)
        {
            var line = frame[i];
            if (shown is not null && shown[i] == line)
            {
                continue;
            }

            builder.Append(CultureInfo.InvariantCulture, $"\u001B[{i + 1};1H\u001B[K");
            if (line.Style is LineStyle.Toolbar or LineStyle.Address)
            {
                var split = Math.Min(Toolbar.ButtonsWidth, line.Text.Length);
                builder.Append(line.Text.AsSpan(0, split))
                    .Append(line.Style == LineStyle.Address ? "\u001B[1;7m" : "\u001B[7m")
                    .Append(line.Text.AsSpan(split)).Append("\u001B[0m");
            }
            else if (line.Style == LineStyle.Reverse)
            {
                builder.Append("\u001B[7m").Append(line.Text).Append("\u001B[0m");
            }
            else
            {
                builder.Append(line.Text);
            }
        }

        return builder.ToString();
    }

    /// <summary>Builds the OSC 52 request that sets the system clipboard to <paramref name="text"/>.</summary>
    public static string CopySequence(string text) => "\u001B]52;c;" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "\u001B\\";

    /// <summary>
    /// Builds the question whether the terminal can read the four-byte shared
    /// memory object <paramref name="segment"/>. The terminal answers for
    /// <see cref="QueryImageId"/>, or not at all when it has no Kitty graphics.
    /// </summary>
    public static string SharedMemoryQuery(string segment) =>
        string.Create(CultureInfo.InvariantCulture, $"\u001B_Ga=q,t=s,f=32,s=1,v=1,i={QueryImageId};{Base64(segment)}\u001B\\");

    /// <summary>
    /// Builds the bytes that draw <paramref name="picture"/> from the shared
    /// memory object <paramref name="segment"/>, which holds its pixels. q=1
    /// makes the terminal answer only when it cannot draw the picture.
    /// </summary>
    public static string ComposeSharedPicture(PlacedPicture picture, string segment) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"\u001B[{PictureBox.TopRow + 1};1H\u001B_Ga=T,t=s,f=32,s={picture.Picture.Width},v={picture.Picture.Height},i={PictureImageId},q=1,C=1,c={picture.Box.Columns},r={picture.Box.Rows};{Base64(segment)}\u001B\\");

    private static string Base64(string text) => Convert.ToBase64String(Encoding.ASCII.GetBytes(text));

    // Fastest: the terminal is usually on this machine, where encoding time
    // costs more than the extra bytes.
    private static byte[] Deflate(byte[] bytes)
    {
        using var deflated = new MemoryStream();
        using (var zlib = new ZLibStream(deflated, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(bytes);
        }

        return deflated.ToArray();
    }

    /// <summary>
    /// Builds the bytes that draw <paramref name="picture"/> from the second
    /// screen line, with its pixels in the command. Sending the same image id
    /// again replaces the last picture.
    /// </summary>
    public static string ComposePicture(PlacedPicture picture)
    {
        var data = Convert.ToBase64String(Deflate(picture.Picture.Rgba));
        var builder = new StringBuilder(data.Length + 256)
            .Append(CultureInfo.InvariantCulture, $"\u001B[{PictureBox.TopRow + 1};1H");
        for (var offset = 0; offset < data.Length; offset += PictureChunkChars)
        {
            var length = Math.Min(PictureChunkChars, data.Length - offset);
            builder.Append("\u001B_G");
            if (offset == 0)
            {
                // C=1 leaves the cursor in place, so the picture cannot scroll the screen.
                builder.Append(CultureInfo.InvariantCulture,
                    $"a=T,f=32,o=z,s={picture.Picture.Width},v={picture.Picture.Height},i={PictureImageId},q=2,C=1,c={picture.Box.Columns},r={picture.Box.Rows},");
            }

            builder.Append(offset + length < data.Length ? "m=1;" : "m=0;")
                .Append(data, offset, length)
                .Append("\u001B\\");
        }

        return builder.ToString();
    }
}

internal sealed class BrowseLoop
{
    public const string LoadingStatus = "Loading…";
    public const string CopiedStatus = "Copied";

    private readonly Channel<TerminalInput> _inputs = Channel.CreateUnbounded<TerminalInput>();
    private readonly Lock _loadLock = new();
    private CancellationTokenSource? _load;
    private bool _toolbarPress;

    // Stop must reach the driver while the loop is awaiting it. Keep the rest of
    // the gesture out of the page, even if the pointer leaves the toolbar.
    public void Post(TerminalInput input)
    {
        if (input is TerminalInput.Pointer pointer)
        {
            switch (pointer.Value)
            {
                case PointerInput.Press press:
                    _toolbarPress = press.Cell.Row == 0;
                    break;
                case PointerInput.Release when _toolbarPress:
                    _toolbarPress = false;
                    return;
                case PointerInput.Drag when _toolbarPress:
                    return;
            }
        }

        if (input is TerminalInput.Key { Value: BrowseKey.Named { Key: NamedKey.Escape } }
            or TerminalInput.Pointer { Value: PointerInput.Press { Cell.Row: 0, Cell.Column: >= Toolbar.ReloadColumn and < Toolbar.ButtonsWidth } })
        {
            lock (_loadLock)
            {
                if (_load is not null)
                {
                    _load.Cancel();
                    return;
                }
            }
        }

        _inputs.Writer.TryWrite(input);
    }

    public void Complete() => _inputs.Writer.TryComplete();

    /// <summary>
    /// Runs the browser until the user quits, then returns <see cref="BrowseApp.ExitQuit"/>.
    /// <paramref name="size"/> is the terminal size at the start; later sizes
    /// arrive as <see cref="TerminalInput.Resized"/>. Cancellation surfaces as
    /// <see cref="OperationCanceledException"/>. The screen is left on every
    /// exit path. The driver is not disposed.
    /// </summary>
    public async Task<int> RunAsync(
        PageDriver driver,
        TerminalScreen screen,
        TerminalSize size,
        string startUrl,
        BrowseView startView,
        CancellationToken ct)
    {
        try
        {
            var input = _inputs.Reader;
            screen.Enter();

            // On the alternate screen, so a terminal that prints the question loses it on leave.
            screen.AskForSharedMemory();
            var state = BrowseState.Create(new PageOutline("", startUrl, [], HttpStatus: null)).WithView(startView);
            await driver.ResizeAsync(PictureBox.Frame(size), ct).WaitAsync(ct);
            state = await RunEffectAsync(driver, screen, state, new BrowseEffect.OpenUrl(startUrl), placed: null, size, ct);
            var picture = await CurrentPictureAsync(driver, state, ct);
            var placed = Draw(screen, state, picture, size);
            TerminalInput? pending = null;

            while (true)
            {
                var next = pending ?? await input.ReadAsync(ct);
                (next, pending) = Coalesce(input, next);
                switch (next)
                {
                    case TerminalInput.Resized resized:
                        size = resized.Size;
                        screen.Resized();
                        state = state.WithCursor(state.Cursor, OutlineRenderer.ViewportHeight(size));
                        if (await driver.ResizeAsync(PictureBox.Frame(size), ct).WaitAsync(ct) is { } relaid)
                        {
                            state = Apply(state, relaid, toTop: false, size);
                            picture = await CurrentPictureAsync(driver, state, ct);
                        }

                        break;
                    case TerminalInput.Key key:
                        var height = OutlineRenderer.ViewportHeight(size);
                        var (reduced, effect) = BrowseReducer.Reduce(state, key.Value, height);
                        if (effect is BrowseEffect.PressKey first)
                        {
                            (reduced, var keys, pending) = TakeTyping(input, reduced, first.Key, height);
                            var typed = Apply(reduced, await driver.PressKeysAsync(keys, ct).WaitAsync(ct), toTop: false, size);
                            (state, picture) = (typed, await CurrentPictureAsync(driver, typed, ct));
                            break;
                        }

                        (state, picture, var quit) = await HandleAsync(driver, screen, reduced, effect, picture, placed, size, ct);
                        if (quit)
                        {
                            return BrowseApp.ExitQuit;
                        }

                        break;
                    case TerminalInput.Pointer pointer:
                        (reduced, effect) = BrowseReducer.ReducePointer(state, pointer.Value, placed);
                        (state, picture, _) = await HandleAsync(driver, screen, reduced, effect, picture, placed, size, ct);
                        break;
                    case TerminalInput.Paste paste:
                        (reduced, effect) = BrowseReducer.ReducePaste(state, paste.Text);
                        (state, picture, _) = await HandleAsync(driver, screen, reduced, effect, picture, placed, size, ct);
                        break;
                    case TerminalInput.GraphicsReply reply:
                        screen.Accept(reply);
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown input {next}.");
                }

                // The page may have written the clipboard from a key, a menu command or script.
                if (driver.TakeCopiedText() is { } copied)
                {
                    screen.Copy(copied);
                    state = state.WithStatus(CopiedStatus);
                }

                placed = Draw(screen, state, picture, size);
            }
        }
        finally
        {
            screen.Leave();
        }
    }

    private async Task<(BrowseState State, PagePicture? Picture, bool Quit)> HandleAsync(
        PageDriver driver,
        TerminalScreen screen,
        BrowseState next,
        BrowseEffect? effect,
        PagePicture? picture,
        PlacedPicture? placed,
        TerminalSize size,
        CancellationToken ct)
    {
        switch (effect)
        {
            case BrowseEffect.Quit:
                return (next, picture, true);
            case null:
                return (next, picture, false);
            case BrowseEffect.ScrollPicture scroll:
                return (next, await TakePictureAsync(driver, scroll.Scroll, ct), false);
            case BrowseEffect.Hover hover:
                if (await driver.HoverAsync(hover.Point, ct).WaitAsync(ct) is not { } changed)
                {
                    return (next, picture, false);
                }

                var hovered = Apply(next, changed, toTop: false, size);
                return (hovered, await CurrentPictureAsync(driver, hovered, ct), false);
            case BrowseEffect.Drag drag:
                // A drag moves the selection, which changes the picture even when the DOM stays the same.
                var dragged = await driver.HoverAsync(drag.Point, ct).WaitAsync(ct) is { } moved
                    ? Apply(next, moved, toTop: false, size)
                    : next;
                return (dragged, await CurrentPictureAsync(driver, dragged, ct), false);
            case BrowseEffect.Press press:
                var pressed = FollowFocus(next, await driver.PressAsync(press.Point, press.Modifiers, ct).WaitAsync(ct), size);
                return (pressed, await CurrentPictureAsync(driver, pressed, ct), false);
            case BrowseEffect.Paste or BrowseEffect.Copy or BrowseEffect.Focus:
                var edited = Apply(next, await Edit(driver, effect, ct).WaitAsync(ct), toTop: false, size);
                return (edited, await CurrentPictureAsync(driver, edited, ct), false);
            default:
                var driven = await RunEffectAsync(driver, screen, next, effect, placed, size, ct);
                return (driven, await CurrentPictureAsync(driver, driven, ct), false);
        }
    }

    /// <summary>
    /// Merges a run of waiting pointer moves, drags or size changes into the last one
    /// and wheel notches into one scroll, so a fast mouse or a window drag does
    /// not queue a picture per step. Returns the first input that does not
    /// merge as pending.
    /// </summary>
    private static (TerminalInput Input, TerminalInput? Pending) Coalesce(ChannelReader<TerminalInput> reader, TerminalInput input)
    {
        while (input is TerminalInput.Resized or TerminalInput.Pointer { Value: PointerInput.Move or PointerInput.Drag or PointerInput.Wheel }
            && reader.TryRead(out var next))
        {
            switch (input, next)
            {
                case (TerminalInput.Resized, TerminalInput.Resized):
                case (TerminalInput.Pointer { Value: PointerInput.Move }, TerminalInput.Pointer { Value: PointerInput.Move }):
                case (TerminalInput.Pointer { Value: PointerInput.Drag }, TerminalInput.Pointer { Value: PointerInput.Drag }):
                    input = next;
                    break;
                case (TerminalInput.Pointer { Value: PointerInput.Wheel a }, TerminalInput.Pointer { Value: PointerInput.Wheel b }):
                    input = new TerminalInput.Pointer(new PointerInput.Wheel(a.Lines + b.Lines));
                    break;
                default:
                    return (input, next);
            }
        }

        return (input, null);
    }

    /// <summary>
    /// Shows the result of a press or release on the page. Typing starts when
    /// focus landed on a text control or editing host, and stops when it left
    /// one. A new page starts in browsing.
    /// </summary>
    private static BrowseState FollowFocus(BrowseState state, DriveResult result, TerminalSize size)
    {
        var shown = Apply(state, result, toTop: false, size);
        return result is DriveResult.Loaded { TakesText: true } && shown.Outline.Url == state.Outline.Url
            ? shown.WithMode(shown.Mode as BrowseMode.Typing ?? BrowseMode.Typing.Instance)
            : shown.WithMode(BrowseMode.Browsing.Instance);
    }

    /// <summary>
    /// Reduces the keys already waiting behind the first typed key, while they
    /// type too, so a fast typist or a key repeat costs one settle. Returns the
    /// first input that does not type as pending.
    /// </summary>
    private static (BrowseState State, List<PageKey> Keys, TerminalInput? Pending) TakeTyping(
        ChannelReader<TerminalInput> reader,
        BrowseState state,
        PageKey first,
        int height)
    {
        List<PageKey> keys = [first];
        while (reader.TryRead(out var next))
        {
            if (next is not TerminalInput.Key key
                || BrowseReducer.Reduce(state, key.Value, height) is not { State.Mode: BrowseMode.Typing } typed
                || typed.Effect is not (BrowseEffect.PressKey or null))
            {
                return (state, keys, next);
            }

            state = typed.State;
            if (typed.Effect is BrowseEffect.PressKey press)
            {
                keys.Add(press.Key);
            }
        }

        return (state, keys, null);
    }

    private static Task<PagePicture?> TakePictureAsync(PageDriver driver, PictureScroll scroll, CancellationToken ct) =>
        driver.PictureAsync(scroll, ct).WaitAsync(ct);

    private static async Task<PagePicture?> CurrentPictureAsync(PageDriver driver, BrowseState state, CancellationToken ct) =>
        state.View == BrowseView.Picture
            ? await TakePictureAsync(driver, new PictureScroll.Stay(), ct)
            : null;

    /// <summary>Returns where the picture went, or null when none is shown.</summary>
    private static PlacedPicture? Draw(TerminalScreen screen, BrowseState state, PagePicture? picture, TerminalSize size)
    {
        var placed = state.View == BrowseView.Picture
            && picture is not null
            && PictureBox.Fit(size, picture.Width, picture.Height) is { } box
                ? new PlacedPicture(picture, box)
                : null;
        screen.Draw(OutlineRenderer.Render(state, size), placed);
        return placed;
    }

    private async Task<BrowseState> RunEffectAsync(
        PageDriver driver,
        TerminalScreen screen,
        BrowseState state,
        BrowseEffect effect,
        PlacedPicture? placed,
        TerminalSize size,
        CancellationToken ct)
    {
        // A stopped or failed first load has an address but no history entry to reload.
        if (effect is BrowseEffect.Reload && !driver.HasPage)
        {
            effect = new BrowseEffect.OpenUrl(state.Outline.Url);
        }

        using var load = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_loadLock)
        {
            _load = load;
        }

        try
        {
            var url = (effect as BrowseEffect.OpenUrl)?.Url;
            screen.Draw(OutlineRenderer.Render(state.WithStatus(LoadingStatus), size, url ?? state.Outline.Url), placed);
            screen.Report(ProgramStatus.Working(url is null ? "Loading page" : $"Loading {url}"));

            // Stop waits for history rollback. Only process cancellation abandons the driver.
            var result = await Drive(driver, effect, load.Token).WaitAsync(ct);
            var shown = effect is BrowseEffect.Release
                ? FollowFocus(state, result, size)
                : Apply(state, result, toTop: effect is BrowseEffect.OpenUrl, size);
            return load.IsCancellationRequested ? shown.WithStatus("Stopped") : shown;
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return state.WithStatus("Stopped");
        }
        finally
        {
            lock (_loadLock)
            {
                _load = null;
            }

            screen.Report(ProgramStatus.Idle);
        }
    }

    /// <summary>Shows a driver result. A new URL starts at the top of the outline, in browsing.</summary>
    private static BrowseState Apply(BrowseState state, DriveResult result, bool toTop, TerminalSize size)
    {
        switch (result)
        {
            case DriveResult.Loaded loaded:
                var moved = loaded.Outline.Url != state.Outline.Url;
                var shown = state
                    .WithOutline(loaded.Outline, toTop: toTop || moved, OutlineRenderer.ViewportHeight(size))
                    .WithStatus(loaded.Outline.HttpStatus is >= 400 and var status ? $"HTTP {status}" : "");
                return moved ? shown.WithMode(BrowseMode.Browsing.Instance) : shown;
            case DriveResult.Failed failed:
                return state.WithStatus(failed.Message);
            default:
                throw new InvalidOperationException($"Unknown result {result}.");
        }
    }

    private static Task<DriveResult> Edit(PageDriver driver, BrowseEffect effect, CancellationToken ct) =>
        effect switch
        {
            BrowseEffect.Paste paste => driver.PasteAsync(paste.Text, ct),
            BrowseEffect.Copy => driver.CopyAsync(ct),
            BrowseEffect.Focus focus => driver.FocusAsync(focus.Row, ct),
            _ => throw new InvalidOperationException($"Effect {effect} is not an edit."),
        };

    private static Task<DriveResult> Drive(PageDriver driver, BrowseEffect effect, CancellationToken ct) =>
        effect switch
        {
            BrowseEffect.OpenUrl open => driver.OpenAsync(open.Url, ct),
            BrowseEffect.Release release => driver.ReleaseAsync(release.Point, ct),
            BrowseEffect.Activate activate => driver.ActivateAsync(activate.Row, ct),
            BrowseEffect.SetText set => driver.SetTextAsync(set.Row, set.Text, ct),
            BrowseEffect.Back => driver.BackAsync(ct),
            BrowseEffect.Forward => driver.ForwardAsync(ct),
            BrowseEffect.Reload => driver.ReloadAsync(ct),
            _ => throw new InvalidOperationException($"Effect {effect} is not a driver call."),
        };
}
