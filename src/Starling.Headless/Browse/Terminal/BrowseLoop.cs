// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Starling.Engine;

namespace Starling.Headless.Browse.Terminal;

internal abstract record TerminalInput
{
    private TerminalInput()
    {
    }

    internal sealed record Key(BrowseKey Value) : TerminalInput;

    internal sealed record Close : TerminalInput;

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
    private PageCursor _cursor;

    public void SetCursor(PageCursor cursor)
    {
        // Kitty OSC 22 supports a subset of CSS cursor names.
        cursor = cursor switch
        {
            PageCursor.ContextMenu or PageCursor.None => PageCursor.Default,
            PageCursor.ColResize => PageCursor.EwResize,
            PageCursor.RowResize => PageCursor.NsResize,
            PageCursor.AllScroll => PageCursor.Move,
            _ => cursor,
        };
        if (_cursor == cursor)
        {
            return;
        }

        var name = cursor == PageCursor.Default ? "" : JsonNamingPolicy.KebabCaseLower.ConvertName(cursor.ToString());
        Write("\u001B]22;" + name + "\u001B\\");
        _cursor = cursor;
    }

    // Null when the screen's lines are unknown.
    private IReadOnlyList<FrameLine>? _lines;
    private PlacedPicture? _shown;
    private PlacedPicture? _underlay;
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

        SetCursor(PageCursor.Default);
        _entered = false;
        Write((_shown is null ? "" : AnsiFrame.ClearPicturesSequence) + AnsiFrame.LeaveSequence + ProgramStatus.Clear);
        _shown = null;
        _underlay = null;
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
        // A terminal can remove the old picture as soon as the first chunk of its replacement arrives.
        var lines = AnsiFrame.Compose(frame, _lines);
        Write(draw.Length == 0 ? clear + lines : "\u001B[?2026h" + lines + draw + pointerOn + "\u001B[?2026l");
        _lines = frame;
        _shown = picture;
        if (picture is null)
        {
            _underlay = null;
        }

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
        // Replacing the strip uncovers the original image, not the previous frame.
        var background = _underlay ?? _shown;
        var clear = _underlay is null ? "" : AnsiFrame.ClearStrip;
        _underlay = null;
        if (!_shownLost && _transport is PictureTransport.Inline && background is not null
            && AnsiFrame.ComposeStrip(background, picture) is { } strip)
        {
            if (strip.Length == 0)
            {
                return clear;
            }

            _underlay = background;
            return strip;
        }

        if (_transport is PictureTransport.SharedMemory)
        {
            if (WriteSegment(picture.Picture.Rgba) is { } segment)
            {
                return clear + AnsiFrame.ComposeSharedPicture(picture, segment);
            }

            _transport = new PictureTransport.Inline();
        }

        return clear + AnsiFrame.ComposePicture(picture);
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
    private const int StripImageId = 3;
    public static readonly string ClearStrip = FormattableString.Invariant($"\u001B_Ga=d,d=I,i={StripImageId},q=2\u001B\\");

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
                var end = Toolbar.HasQuit(line.Text.Length) ? line.Text.Length - Toolbar.QuitWidth : line.Text.Length;
                builder.Append(line.Text.AsSpan(0, split))
                    .Append(line.Style == LineStyle.Address ? "\u001B[1;7m" : "\u001B[7m")
                    .Append(line.Text.AsSpan(split, end - split)).Append("\u001B[0m")
                    .Append(line.Text.AsSpan(end));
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
    private static string Compress(ReadOnlySpan<byte> bytes)
    {
        using var deflated = new MemoryStream();
        using (var zlib = new ZLibStream(deflated, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(bytes);
        }

        return Convert.ToBase64String(deflated.GetBuffer(), 0, (int)deflated.Length);
    }

    // Null requires a new base image. An empty strip reveals the base unchanged.
    public static string? ComposeStrip(PlacedPicture background, PlacedPicture picture)
    {
        var rows = picture.Box.Rows;
        var image = picture.Picture;
        if (background.Box != picture.Box || background.Picture.Width != image.Width
            || background.Picture.Height != image.Height || image.Height % rows != 0)
        {
            return null;
        }

        var stride = image.Rgba.Length / rows;
        bool Matches(int row) => image.Rgba.AsSpan(row * stride, stride)
            .SequenceEqual(background.Picture.Rgba.AsSpan(row * stride, stride));

        var top = 0;
        while (top < rows && Matches(top))
        {
            top++;
        }

        if (top == rows)
        {
            return "";
        }

        var end = rows;
        while (end > top && Matches(end - 1))
        {
            end--;
        }

        // Rebase after large changes such as scrolling. Transparent pixels would blend twice.
        var count = end - top;
        if (count > rows / 2)
        {
            return null;
        }

        var pixels = image.Rgba.AsSpan(top * stride, count * stride);
        for (var alpha = 3; alpha < pixels.Length; alpha += 4)
        {
            if (pixels[alpha] != 255)
            {
                return null;
            }
        }

        return Inline(picture, pixels, top, count, StripImageId);
    }

    public static string ComposePicture(PlacedPicture picture) =>
        Inline(picture, picture.Picture.Rgba, 0, picture.Box.Rows, PictureImageId);

    private static string Inline(PlacedPicture picture, ReadOnlySpan<byte> pixels, int top, int rows, int imageId)
    {
        var data = Compress(pixels);
        var height = pixels.Length / (picture.Picture.Width * 4);
        var builder = new StringBuilder(data.Length + 256)
            .Append(CultureInfo.InvariantCulture, $"\u001B[{PictureBox.TopRow + top + 1};1H");
        for (var offset = 0; offset < data.Length; offset += PictureChunkChars)
        {
            var length = Math.Min(PictureChunkChars, data.Length - offset);
            builder.Append("\u001B_G");
            if (offset == 0)
            {
                // C=1 leaves the cursor in place, so the picture cannot scroll the screen.
                builder.Append(CultureInfo.InvariantCulture,
                    $"a=T,f=32,o=z,s={picture.Picture.Width},v={height},i={imageId},q=2,C=1,c={picture.Box.Columns},r={rows},");
            }

            builder.Append(offset + length < data.Length ? "m=1;" : "m=0;")
                .Append(data, offset, length)
                .Append("\u001B\\");
        }

        return builder.ToString();
    }
}

internal sealed class BrowseLoop(TerminalSize initialSize)
{
    public const string LoadingStatus = "Loading…";
    public const string CopiedStatus = "Copied";

    private readonly Channel<TerminalInput> _inputs = Channel.CreateUnbounded<TerminalInput>();
    private readonly Lock _loadLock = new();
    private CancellationTokenSource? _load;
    private volatile int _columns = initialSize.Columns;
    private readonly HashSet<Engine.MouseButton> _toolbarPresses = [];
    private string _tabControls = "";
    private bool _confirmClose;

    // Stop must reach the driver while the loop is awaiting it. Keep the rest of
    // the gesture out of the page, even if the pointer leaves the toolbar.
    public void Post(TerminalInput input)
    {
        if (input is TerminalInput.Resized resized)
        {
            _columns = resized.Size.Columns;
        }
        else if (input is TerminalInput.Pointer pointer)
        {
            switch (pointer.Value)
            {
                case PointerInput.Press { Cell.Row: 0 } press:
                    _toolbarPresses.Add(press.Button);
                    if (press.Button != Engine.MouseButton.Primary)
                    {
                        return;
                    }

                    var width = _columns;
                    if (Toolbar.HasQuit(width) && press.Cell.Column >= width - Toolbar.QuitWidth && press.Cell.Column < width)
                    {
                        input = new TerminalInput.Close();
                    }

                    break;
                case PointerInput.Press press:
                    _toolbarPresses.Remove(press.Button);
                    break;
                case PointerInput.Release release when _toolbarPresses.Remove(release.Button):
                case PointerInput.Drag when _toolbarPresses.Contains(Engine.MouseButton.Primary):
                    return;
            }
        }

        if (input is TerminalInput.Close or TerminalInput.Key { Value: BrowseKey.Named { Key: NamedKey.Escape } }
            or TerminalInput.Pointer { Value: PointerInput.Press { Cell.Row: 0, Cell.Column: >= Toolbar.ReloadColumn and < Toolbar.ButtonsWidth } })
        {
            lock (_loadLock)
            {
                if (_load is not null)
                {
                    _load.Cancel();
                    if (input is not TerminalInput.Close)
                    {
                        return;
                    }
                }
            }
        }

        _inputs.Writer.TryWrite(input);
    }

    public void Complete() => _inputs.Writer.TryComplete();

    /// <summary>
    /// Runs the browser until the user quits, then returns <see cref="BrowseApp.ExitQuit"/>.
    /// Size changes arrive as <see cref="TerminalInput.Resized"/>. Cancellation surfaces as
    /// <see cref="OperationCanceledException"/>. The screen is left on every
    /// exit path. Closing the original tab disposes its driver.
    /// </summary>
    public async Task<int> RunAsync(
        PageDriver driver,
        TerminalScreen screen,
        string startUrl,
        BrowseView startView,
        CancellationToken ct)
    {
        try
        {
            var size = initialSize;
            var input = _inputs.Reader;
            screen.Enter();

            // On the alternate screen, so a terminal that prints the question loses it on leave.
            screen.AskForSharedMemory();
            var state = BrowseState.Create(new PageOutline("", startUrl, [], HttpStatus: null)).WithView(startView);
            using var tabs = new BrowseTabs(driver, state);
            _tabControls = tabs.Controls(size.Columns);
            await driver.ResizeAsync(PictureBox.Frame(size), ct).WaitAsync(ct);
            state = await RunEffectAsync(driver, screen, state, new BrowseEffect.OpenUrl(startUrl), placed: null, size, ct);
            var picture = await CurrentPictureAsync(driver, state, ct);
            var placed = Draw(screen, state, picture, size, loadingUrl: null);
            TerminalInput? pending = null;
            using var frames = new PeriodicTimer(PageDriver.FrameInterval);
            Task<bool>? tick = null;

            while (true)
            {
                // Keep one read outstanding. A slow paint drops missed ticks, never terminal input.
                if (pending is null)
                {
                    var read = input.ReadAsync(ct).AsTask();
                    while (placed is not null && state.Mode is BrowseMode.Browsing or BrowseMode.Typing && !read.IsCompleted)
                    {
                        tick ??= frames.WaitForNextTickAsync(ct).AsTask();
                        await Task.WhenAny(read, tick);
                        if (read.IsCompleted)
                        {
                            break;
                        }

                        await tick;
                        tick = null;
                        if (await driver.AdvanceAsync(ct) is { } frame)
                        {
                            state = Apply(state, frame.Result, toTop: false, size);
                            picture = frame.Picture;
                            placed = Draw(screen, state, picture, size, loadingUrl: null);
                            screen.SetCursor(driver.Cursor);
                        }
                    }

                    pending = await read;
                }

                var next = pending;
                (next, pending) = Coalesce(input, next);
                if (_confirmClose && next is not (TerminalInput.Resized or TerminalInput.GraphicsReply))
                {
                    if (next is TerminalInput.Key { Value: BrowseKey.Text('y' or 'Y') })
                    {
                        return BrowseApp.ExitQuit;
                    }

                    if (next is TerminalInput.Key { Value: BrowseKey.Text('n' or 'N') or BrowseKey.Named(NamedKey.Escape or NamedKey.Enter) })
                    {
                        _confirmClose = false;
                        placed = Draw(screen, state, picture, size, loadingUrl: null);
                    }

                    continue;
                }

                var command = tabs.Command(next, size.Columns);
                var quit = false;
                switch (next)
                {
                    case TerminalInput.Close:
                        quit = true;
                        break;
                    case var _ when command != TabCommand.None:
                        break;
                    case TerminalInput.Resized resized:
                        size = resized.Size;
                        _tabControls = tabs.Controls(size.Columns);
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
                        if (placed is not null && state.Mode is BrowseMode.Browsing or BrowseMode.Typing
                            && (reduced.View != BrowseView.Picture || reduced.Mode is BrowseMode.EnteringUrl)
                            && await driver.HoverAsync(null, ct).WaitAsync(ct) is { } left)
                        {
                            var mode = reduced.Mode;
                            reduced = Apply(reduced, left, toTop: false, size).WithMode(mode);
                            picture = await CurrentPictureAsync(driver, reduced, ct);
                        }

                        if (effect is BrowseEffect.PressKey first)
                        {
                            (reduced, var keys, pending) = TakeTyping(input, reduced, first.Key, height);
                            var typed = Apply(reduced, await driver.PressKeysAsync(keys, ct).WaitAsync(ct), toTop: false, size);
                            (state, picture) = (typed, await CurrentPictureAsync(driver, typed, ct));
                            break;
                        }

                        (state, picture, quit) = await HandleAsync(driver, screen, reduced, effect, picture, placed, size, ct);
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

                if (quit)
                {
                    if (!tabs.HasMultiple)
                    {
                        return BrowseApp.ExitQuit;
                    }

                    _confirmClose = true;
                    placed = Draw(screen, state, picture, size, loadingUrl: null);
                    continue;
                }

                // The page may have written the clipboard from a key, a menu command or script.
                if (driver.TakeCopiedText() is { } copied)
                {
                    screen.Copy(copied);
                    state = state.WithStatus(CopiedStatus);
                }

                var request = driver.TakeTabRequest();
                if (request is { Background: true })
                {
                    var background = tabs.AddBackground(request.Url, state.View);
                    _tabControls = tabs.Controls(size.Columns);
                    background.State = await RunEffectAsync(background.Driver, screen, background.State,
                        new BrowseEffect.OpenTab(request), null, size, ct);
                }
                else if (request is not null || command != TabCommand.None)
                {
                    if (!tabs.Change(request is null ? command : TabCommand.New, state, request))
                    {
                        return BrowseApp.ExitQuit;
                    }

                    driver = tabs.Driver;
                    state = tabs.State.WithCursor(tabs.State.Cursor, OutlineRenderer.ViewportHeight(size));
                    _tabControls = tabs.Controls(size.Columns);
                    if (await driver.ResizeAsync(PictureBox.Frame(size), ct).WaitAsync(ct) is { } resizedTab)
                    {
                        state = Apply(state, resizedTab, toTop: false, size);
                    }

                    if (request is not null)
                    {
                        state = await RunEffectAsync(driver, screen, state.WithMode(BrowseMode.Browsing.Instance),
                            new BrowseEffect.OpenTab(request), null, size, ct);
                    }

                    picture = await CurrentPictureAsync(driver, state, ct);
                }

                placed = Draw(screen, state, picture, size, loadingUrl: null);
                screen.SetCursor(placed is not null && state.Mode is BrowseMode.Browsing or BrowseMode.Typing
                    ? driver.Cursor : PageCursor.Default);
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
                var pressed = FollowFocus(next, await driver.PressAsync(press.Pointer, ct).WaitAsync(ct), size);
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
                || BrowseTabs.Shortcut(key.Value) != TabCommand.None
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
    private PlacedPicture? Draw(TerminalScreen screen, BrowseState state, PagePicture? picture, TerminalSize size, string? loadingUrl)
    {
        var placed = state.View == BrowseView.Picture
            && picture is not null
            && PictureBox.Fit(size, picture.Width, picture.Height) is { } box
                ? new PlacedPicture(picture, box)
                : null;
        screen.Draw(Render(state, size, loadingUrl), placed);
        return placed;
    }

    private IReadOnlyList<FrameLine> Render(BrowseState state, TerminalSize size, string? loadingUrl)
    {
        var toolbar = Toolbar.Render(state, Math.Max(0, size.Columns), loadingUrl, _tabControls);
        return OutlineRenderer.Render(state, size, toolbar, _confirmClose);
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
            var url = (effect as BrowseEffect.OpenUrl)?.Url ?? (effect as BrowseEffect.OpenTab)?.Request.Url;
            if (effect is not BrowseEffect.OpenTab { Request.Background: true })
            {
                var loading = state.WithStatus(LoadingStatus);
                screen.Draw(Render(loading, size, url ?? state.Outline.Url), placed);
                if (state.View == BrowseView.Picture)
                {
                    driver.LoadFrame = (address, picture) =>
                    {
                        // Process cancellation can leave the screen before the driver returns.
                        lock (_loadLock)
                        {
                            if (_load == load && !load.IsCancellationRequested)
                            {
                                Draw(screen, loading, picture, size, address);
                            }
                        }
                    };
                }
            }

            screen.Report(ProgramStatus.Working(url is null ? "Loading page" : $"Loading {url}"));

            // Stop waits for history rollback. Only process cancellation abandons the driver.
            var result = await Drive(driver, effect, load.Token).WaitAsync(ct);
            var shown = effect is BrowseEffect.Release
                ? FollowFocus(state, result, size)
                : Apply(state, result, toTop: url is not null, size);
            return load.IsCancellationRequested ? shown.WithStatus("Stopped") : shown;
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return state.WithStatus("Stopped");
        }
        finally
        {
            driver.LoadFrame = null;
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
            BrowseEffect.OpenTab tab => driver.OpenTabAsync(tab.Request, ct),
            BrowseEffect.Release release => driver.ReleaseAsync(release.Pointer, ct),
            BrowseEffect.Activate activate => driver.ActivateAsync(activate.Row, ct),
            BrowseEffect.SetText set => driver.SetTextAsync(set.Row, set.Text, ct),
            BrowseEffect.Back => driver.BackAsync(ct),
            BrowseEffect.Forward => driver.ForwardAsync(ct),
            BrowseEffect.Reload => driver.ReloadAsync(ct),
            _ => throw new InvalidOperationException($"Effect {effect} is not a driver call."),
        };
}
