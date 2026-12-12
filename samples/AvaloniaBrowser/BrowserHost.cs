// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Avalonia.Threading;
using Starling.Common.Image;
using Starling.Dom.Events;
using Starling.Engine;
using Starling.Mcp;
using Starling.Mcp.Browser;
using Starling.Net.Http.Cookies;

namespace Starling.Samples.AvaloniaBrowser;

/// <summary>One host event for the page. Points are viewport CSS pixels, y down.</summary>
internal abstract record PageInput
{
    public sealed record Navigate(string Url) : PageInput;

    public sealed record OpenTab(TabNavigation Request) : PageInput;

    public sealed record Visibility(PageVisibility State) : PageInput;

    public sealed record Back : PageInput;

    public sealed record Forward : PageInput;

    public sealed record Reload : PageInput;

    public sealed record Resize(ViewportSize Size) : PageInput;

    /// <summary>Device pixels per CSS pixel.</summary>
    public sealed record DeviceScale(double Scale) : PageInput;

    public sealed record PointerDown(double X, double Y, MouseButton Button, EventModifiers Modifiers) : PageInput;

    public sealed record PointerUp(double X, double Y, MouseButton Button, EventModifiers Modifiers) : PageInput;

    public sealed record PointerMove(double X, double Y) : PageInput;

    /// <summary>The platform took the pointer away during a press.</summary>
    public sealed record PointerCancel : PageInput;

    /// <summary>Positive deltas move the content up and left, as DOM wheel deltas do.</summary>
    public sealed record Scroll(double X, double Y, double DeltaX, double DeltaY) : PageInput;

    public sealed record Text(string Value) : PageInput;

    /// <summary>A UI Events key value such as <c>Enter</c>, or one character.</summary>
    public sealed record Key(string Value, EventModifiers Modifiers) : PageInput;

    /// <summary>The copy shortcut. The step reports the text when the page writes some to the session clipboard.</summary>
    public sealed record Copy : PageInput;

    /// <summary>The cut shortcut, reported as <see cref="Copy"/> is.</summary>
    public sealed record Cut : PageInput;

    /// <summary>The paste shortcut, after the session clipboard takes <paramref name="Value"/>. Null empties it.</summary>
    public sealed record Paste(string? Value) : PageInput;

    public bool IsLoad => this is Navigate or OpenTab or Back or Forward or Reload;
}

/// <summary>Navigation status shown by the chrome.</summary>
internal abstract record LoadStatus
{
    public sealed record Idle : LoadStatus;

    public sealed record Loading : LoadStatus;

    public sealed record Failed(string Message) : LoadStatus;
}

/// <summary>The page facts the chrome shows. <c>Url</c> is empty before the first load. <c>Loading</c> is true until
/// the shown page fires load or its load stops.</summary>
internal sealed record ShownState(string Url, string Title, bool CanGoBack, bool CanGoForward, bool Loading)
{
    public static ShownState NoPage { get; } = new("", "", false, false, false);
}

/// <summary>Whether agents can drive the page over the Model Context Protocol.</summary>
internal abstract record McpStatus
{
    public sealed record Off : McpStatus;

    public sealed record On : McpStatus;

    /// <summary>The server did not start and stays off.</summary>
    public sealed record Failed(string Message) : McpStatus;
}

/// <summary>Where the token that MCP clients send came from.</summary>
internal abstract record McpTokenSource
{
    /// <summary>The <c>STARLING_MCP_TOKEN</c> environment variable.</summary>
    public sealed record EnvironmentVariable : McpTokenSource;

    /// <summary>A random token made when the tab opened.</summary>
    public sealed record Generated : McpTokenSource;

    /// <summary>A random token that replaced the previous one at <paramref name="Time"/>.</summary>
    public sealed record Rolled(DateTimeOffset Time) : McpTokenSource;
}

/// <summary>
/// Drives one <see cref="PageSession"/> per tab. Create it, call it and handle its events on the UI thread.
/// </summary>
/// <remarks>
/// One step runs at a time on a pool thread, every 33 ms: the inputs that arrived since the last step, then one
/// frame of page work, then a paint when the page changed. Inputs that arrive during a slow step wait for the next
/// one, so nothing queues behind a blocking load.
/// </remarks>
internal sealed class BrowserHost : IAsyncDisposable
{
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(33);

    // A step slower than this blocks input long enough for the user to notice.
    private static readonly TimeSpan BusyDelay = TimeSpan.FromMilliseconds(150);

    // Copy, cut and paste shortcuts use Command on macOS and Control elsewhere.
    private static readonly bool s_commandIsMeta = OperatingSystem.IsMacOS();

    private static readonly string? s_requestedMcpUrl =
        Environment.GetEnvironmentVariable("STARLING_MCP_URL") is { Length: > 0 } url ? url : null;

    private const string McpTokenVariable = "STARLING_MCP_TOKEN";

    private readonly PageSession _session;
    private readonly CancellationTokenSource _life = new();
    private readonly SemaphoreSlim _mcpChange = new(1, 1);
    private readonly List<PageInput> _pending = [];
    private readonly DispatcherTimer _busy;
    private readonly Task _pump;
    private LoadInProgress? _load;
    private StarlingMcpServer? _mcp;
    private McpServerStatus? _stoppedMcpStatus;
    private ShownState _state = ShownState.NoPage;
    private PageCursor _cursor = PageCursor.Default;
    private RenderedBitmap? _frame;
    private double _scale = 1;
    private int _loadsInFlight;
    private bool _stepping;
    private string _lastReport = "";

    public event Action<LoadStatus>? StatusChanged;

    public event Action<ShownState>? StateChanged;

    /// <summary>Copy the frame before returning. The next step can reuse it. A null frame clears the view.</summary>
    public event Action<RenderedBitmap?, double>? Rendered;

    public event Action<PageCursor>? CursorChanged;

    /// <summary>True while a step has run longer than 150 ms, false when it returns. Covers loads that start inside
    /// the engine, such as a link click, as well as host loads.</summary>
    public event Action<bool>? BusyChanged;

    /// <summary>Text the page put on the session clipboard for a copy or cut, for the system clipboard.</summary>
    public event Action<string>? Copied;

    public event Action<McpStatus>? McpChanged;

    public BrowserHost(CookieJar cookies, Action<TabNavigation> openTab)
    {
        _session = new PageSession(new RenderOptions(new ViewportSize(1024, 768), 16)
        {
            Cookies = cookies,
            OpenTab = request => Dispatcher.UIThread.Post(() =>
            {
                if (!_life.IsCancellationRequested)
                {
                    openTab(request);
                }
            }),
        });
        // The engine paints the first frame of a load with scripts on its own thread, before the load returns.
        _session.LoadFrame = frame =>
        {
            var scale = Volatile.Read(ref _scale);
            Dispatcher.UIThread.Post(() =>
            {
                // A frame that arrives after its step returned would cover the step's own frame.
                if (_stepping && !_life.IsCancellationRequested)
                {
                    Rendered?.Invoke(frame, scale);
                }
            });
        };
        _busy = new DispatcherTimer { Interval = BusyDelay };
        _busy.Tick += (_, _) =>
        {
            _busy.Stop();
            BusyChanged?.Invoke(true);
        };

        (McpToken, McpTokenSource, McpTokenError) = InitialToken();
        _pump = PumpAsync(_life.Token);
    }

    /// <summary>Where the Model Context Protocol server listens when it is on.</summary>
    public static string McpUrl { get; } = s_requestedMcpUrl ?? "http://127.0.0.1:3078/mcp";

    /// <summary>True when <c>STARLING_MCP_URL</c> asks for the server to start with the app.</summary>
    public static bool StartsMcp => s_requestedMcpUrl is not null;

    /// <summary>The token a client sends while the server does not allow anonymous clients.</summary>
    public McpClientAccess.Bearer McpToken { get; private set; }

    public McpTokenSource McpTokenSource { get; private set; }

    /// <summary>Why <c>STARLING_MCP_TOKEN</c> was set but not used, or null. A generated token replaces it.</summary>
    public string? McpTokenError { get; }

    /// <summary>True when the server serves any process on the machine, not only clients that send
    /// <see cref="McpToken"/>.</summary>
    public bool McpAllowsAnonymous { get; private set; }

    public bool IsMcpOn => _mcp is not null;

    private McpClientAccess McpAccess => McpAllowsAnonymous ? McpClientAccess.Anonymous.Instance : McpToken;

    /// <summary>Queues an input for the next step. A burst of moves, resizes, scale changes or scrolls costs one
    /// engine call.</summary>
    public void Send(PageInput input)
    {
        if (_life.IsCancellationRequested)
        {
            return;
        }
        if (input.IsLoad)
        {
            _loadsInFlight++;
            StatusChanged?.Invoke(new LoadStatus.Loading());
        }

        switch (_pending.Count > 0 ? _pending[^1] : null, input)
        {
            case (PageInput.PointerMove, PageInput.PointerMove):
            case (PageInput.Resize, PageInput.Resize):
            case (PageInput.DeviceScale, PageInput.DeviceScale):
                _pending[^1] = input;
                break;
            case (PageInput.Scroll previous, PageInput.Scroll next):
                _pending[^1] = previous with { DeltaX = previous.DeltaX + next.DeltaX, DeltaY = previous.DeltaY + next.DeltaY };
                break;
            default:
                _pending.Add(input);
                break;
        }
    }

    /// <summary>HTML "stop loading a navigable" for the load in progress, at any stage. Safe while a step blocks.</summary>
    public void Stop()
    {
        if (Volatile.Read(ref _load) is not { } load)
        {
            // The shown page's load after its first frame.
            _session.Stop();
            return;
        }

        load.Stopped = true;
        if (!_session.Stop())
        {
            // The load has not reached the session yet.
            load.Abandon.Cancel();
        }
    }

    private async Task PumpAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var started = Stopwatch.GetTimestamp();
                var inputs = _pending.ToArray();
                _pending.Clear();
                _busy.Start();
                _stepping = true;
                var result = await Task.Run(() => StepAsync(inputs, ct), ct);
                ct.ThrowIfCancellationRequested();
                _stepping = false;
                _busy.Stop();
                BusyChanged?.Invoke(false);
                Show(inputs, result);
                var left = FrameInterval - Stopwatch.GetElapsedTime(started);
                if (left > TimeSpan.Zero)
                {
                    await Task.Delay(left, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void Show(PageInput[] inputs, StepResult result)
    {
        Report(result.Errors);
        _loadsInFlight -= inputs.Count(input => input.IsLoad);
        if (_loadsInFlight == 0 && result.Load is { } outcome)
        {
            StatusChanged?.Invoke(outcome switch
            {
                LoadOutcome.Failed failed => new LoadStatus.Failed(failed.Message),
                _ => new LoadStatus.Idle(),
            });
        }
        if (result.State is { } state && state != _state)
        {
            _state = state;
            StateChanged?.Invoke(state);
        }
        if (result.Cursor is { } cursor && cursor != _cursor)
        {
            _cursor = cursor;
            CursorChanged?.Invoke(cursor);
        }
        if (result.Copied is { } text)
        {
            Copied?.Invoke(text);
        }
        if (result.Frame is { } frame)
        {
            Rendered?.Invoke(frame, result.Scale);
        }
        else if (result.Load is not (null or LoadOutcome.Loaded) && result.State?.Url.Length == 0)
        {
            // No page loaded, so nothing repaints over the load frame.
            Rendered?.Invoke(null, result.Scale);
        }
    }

    /// <summary>A step that keeps failing the same way prints once.</summary>
    private void Report(IReadOnlyList<string> errors)
    {
        var text = string.Concat(errors.Select(error => $"starling: {error}\n"));
        if (text.Length > 0 && text != _lastReport)
        {
            Console.Error.Write(text);
        }
        _lastReport = text;
    }

    // Runs on a pool thread. A failed input does not stop the rest.
    private async Task<StepResult> StepAsync(PageInput[] inputs, CancellationToken ct)
    {
        var errors = new List<string>();
        LoadOutcome? load = null;
        string? copied = null;
        foreach (var input in inputs)
        {
            if (input.IsLoad)
            {
                load = await LoadAsync(input, ct);
                continue;
            }

            long? changeCount = input is PageInput.Copy or PageInput.Cut ? _session.Clipboard.ChangeCount : null;
            try
            {
                await ApplyAsync(input, ct);
            }
            catch (NoPageLoadedException)
            {
            }
            catch (NoTextControlFocusedException) when (input is PageInput.Text)
            {
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"{input}: {ex.Message}");
            }

            // A page that cancels the copy and writes nothing leaves the count, so the system clipboard keeps its text.
            if (changeCount is { } before && _session.Clipboard.ChangeCount != before
                && _session.Clipboard.ReadText() is { } text)
            {
                copied = text;
            }
        }

        try
        {
            await _session.AdvanceAsync(ct);
        }
        catch (NoPageLoadedException)
        {
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errors.Add($"advance: {ex.Message}");
        }

        try
        {
            var state = await _session.GetStateAsync(ct);
            RenderedBitmap? frame = null;
            if (await _session.NeedsRenderAsync(ct))
            {
                if (_frame is null || await _session.GetFrameSizeAsync(ct) != new FramePixelSize(_frame.Width, _frame.Height))
                {
                    _frame = await _session.RenderAsync(ct);
                }
                else
                {
                    await _session.RenderIntoAsync(_frame, ct);
                }

                frame = _frame;
            }

            var shown = new ShownState(state.Url ?? "", state.Title ?? "", state.CanGoBack, state.CanGoForward, state.Loading);
            return new StepResult(frame, _scale, shown, state.Cursor, load, copied, errors);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errors.Add(ex.Message);
            return new StepResult(null, _scale, null, null, load, copied, errors);
        }
    }

    private async Task<LoadOutcome> LoadAsync(PageInput input, CancellationToken ct)
    {
        var current = new LoadInProgress();
        Volatile.Write(ref _load, current);
        using var stopOnClose = ct.Register(static load => ((LoadInProgress)load!).Abandon.Cancel(), current);
        try
        {
            var token = current.Abandon.Token;
            var result = await (input switch
            {
                PageInput.Navigate navigate => _session.NavigateAsync(navigate.Url, token),
                PageInput.OpenTab open => _session.OpenTabAsync(open.Request, token),
                PageInput.Back => _session.BackAsync(token),
                PageInput.Forward => _session.ForwardAsync(token),
                PageInput.Reload => _session.ReloadAsync(token),
                _ => throw new UnreachableException(),
            });
            return result.IsOk ? new LoadOutcome.Loaded()
                : current.Ended ? new LoadOutcome.Stopped()
                : new LoadOutcome.Failed(result.Error.Message);
        }
        catch (Exception) when (current.Ended && !ct.IsCancellationRequested)
        {
            return new LoadOutcome.Stopped();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new LoadOutcome.Failed(ex.GetBaseException().Message);
        }
        finally
        {
            Interlocked.CompareExchange(ref _load, null, current);
        }
    }

    private async Task ApplyAsync(PageInput input, CancellationToken ct)
    {
        var command = s_commandIsMeta ? EventModifiers.Meta : EventModifiers.Control;
        switch (input)
        {
            case PageInput.Visibility visibility:
                await _session.SetVisibilityAsync(visibility.State, ct);
                await _session.SetFocusAsync(visibility.State == PageVisibility.Visible ? PageFocus.Focused : PageFocus.Unfocused, ct);
                break;
            case PageInput.Resize resize:
                await _session.ResizeAsync(resize.Size, ct);
                break;
            case PageInput.DeviceScale scale:
                await _session.SetDeviceScaleAsync(scale.Scale, ct);
                Volatile.Write(ref _scale, scale.Scale);
                break;
            case PageInput.PointerDown down:
                await _session.MouseDownAsync(down.X, down.Y, down.Button, Has(down.Modifiers, EventModifiers.Shift),
                    Has(down.Modifiers, EventModifiers.Control), Has(down.Modifiers, EventModifiers.Alt),
                    Has(down.Modifiers, EventModifiers.Meta), ct);
                break;
            case PageInput.PointerUp up:
                var result = await _session.MouseUpAsync(up.X, up.Y, up.Button, Has(up.Modifiers, EventModifiers.Shift),
                    Has(up.Modifiers, EventModifiers.Control), Has(up.Modifiers, EventModifiers.Alt),
                    Has(up.Modifiers, EventModifiers.Meta), ct);
                if (result.IsErr)
                {
                    throw new InvalidOperationException(result.Error.Message);
                }
                break;
            case PageInput.PointerMove move:
                await _session.MoveAsync(move.X, move.Y, ct);
                break;
            case PageInput.PointerCancel:
                await _session.CancelPointerAsync(ct);
                break;
            case PageInput.Scroll scroll:
                await _session.ScrollAsync(scroll.X, scroll.Y, scroll.DeltaX, scroll.DeltaY, ct);
                break;
            case PageInput.Text text:
                await _session.TypeTextAsync(text.Value, ct);
                break;
            case PageInput.Key key:
                await PressAsync(key.Value, key.Modifiers, ct);
                break;
            case PageInput.Copy:
                await PressAsync("c", command, ct);
                break;
            case PageInput.Cut:
                await PressAsync("x", command, ct);
                break;
            case PageInput.Paste paste:
                if (paste.Value is { } value)
                {
                    _session.Clipboard.WriteText(value);
                }
                else
                {
                    _session.Clipboard.Write([]);
                }
                await PressAsync("v", command, ct);
                break;
            default:
                throw new UnreachableException();
        }
    }

    private Task<PageState> PressAsync(string key, EventModifiers modifiers, CancellationToken ct)
        => _session.PressKeyAsync(key, Has(modifiers, EventModifiers.Shift), Has(modifiers, EventModifiers.Control),
            Has(modifiers, EventModifiers.Alt), Has(modifiers, EventModifiers.Meta), ct);

    private static bool Has(EventModifiers modifiers, EventModifiers flag) => (modifiers & flag) != 0;

    /// <summary>Starts the Model Context Protocol server at <see cref="McpUrl"/> with the current access. Does
    /// nothing while it runs.</summary>
    public async Task StartMcpAsync()
    {
        // Starts and stops run one at a time, in the order they were asked for.
        await _mcpChange.WaitAsync(_life.Token);
        try
        {
            if (_mcp is not null)
            {
                return;
            }
            try
            {
                _mcp = await PageMcpServer.StartAsync(_session, new Uri(McpUrl), McpAccess, _life.Token);
            }
            catch (Exception ex) when (ex is UriFormatException or ArgumentException or System.Net.HttpListenerException
                or InvalidOperationException)
            {
                McpChanged?.Invoke(new McpStatus.Failed(ex.Message));
                return;
            }
            // The access can change while the server starts.
            _mcp.SetAccess(McpAccess);
            McpChanged?.Invoke(new McpStatus.On());
        }
        finally
        {
            _mcpChange.Release();
        }
    }

    public async Task StopMcpAsync()
    {
        await _mcpChange.WaitAsync(_life.Token);
        try
        {
            if (_mcp is not { } running)
            {
                return;
            }
            _stoppedMcpStatus = running.GetStatus();
            _mcp = null;
            await running.DisposeAsync();
            // Calls in flight end while the server stops.
            _stoppedMcpStatus = running.GetStatus();
            McpChanged?.Invoke(new McpStatus.Off());
        }
        finally
        {
            _mcpChange.Release();
        }
    }

    /// <summary>What the running server has served, or what the last server served until it stopped. Null before
    /// the first start.</summary>
    public McpServerStatus? GetMcpStatus() => _mcp?.GetStatus() ?? _stoppedMcpStatus;

    /// <summary>Serves any process on the machine, from the next request on.</summary>
    public void AllowAnonymousMcp()
    {
        McpAllowsAnonymous = true;
        _mcp?.SetAccess(McpAccess);
    }

    /// <summary>Serves only clients that send <see cref="McpToken"/>, from the next request on.</summary>
    public void RequireMcpToken()
    {
        McpAllowsAnonymous = false;
        _mcp?.SetAccess(McpAccess);
    }

    /// <summary>Replaces <see cref="McpToken"/> with a new random token. While the server requires a token, it
    /// refuses the old one from the next request on.</summary>
    public void RollMcpToken()
    {
        McpToken = McpClientAccess.Bearer.Generate();
        McpTokenSource = new McpTokenSource.Rolled(DateTimeOffset.UtcNow);
        _mcp?.SetAccess(McpAccess);
    }

    private static (McpClientAccess.Bearer Token, McpTokenSource Source, string? Error) InitialToken()
    {
        if (Environment.GetEnvironmentVariable(McpTokenVariable) is not { Length: > 0 } variable)
        {
            return (McpClientAccess.Bearer.Generate(), new McpTokenSource.Generated(), null);
        }
        try
        {
            return (new McpClientAccess.Bearer(variable), new McpTokenSource.EnvironmentVariable(), null);
        }
        catch (ArgumentException)
        {
            return (McpClientAccess.Bearer.Generate(), new McpTokenSource.Generated(),
                $"{McpTokenVariable} is not an RFC 6750 b64token");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _busy.Stop();
        await _life.CancelAsync();
        await _pump;
        await _mcpChange.WaitAsync(CancellationToken.None);
        if (_mcp is { } mcp)
        {
            await mcp.DisposeAsync();
        }
        await _session.DisposeAsync();
        _life.Dispose();
        _mcpChange.Dispose();
    }

    // Not disposed: a stop on the UI thread may still be cancelling it, and it owns no timer or wait handle.
    private sealed class LoadInProgress
    {
        public CancellationTokenSource Abandon { get; } = new();

        public volatile bool Stopped;

        public bool Ended => Stopped || Abandon.IsCancellationRequested;
    }

    private abstract record LoadOutcome
    {
        public sealed record Loaded : LoadOutcome;

        public sealed record Stopped : LoadOutcome;

        public sealed record Failed(string Message) : LoadOutcome;
    }

    /// <summary>What one step changed. <c>Frame</c> is null when the frame on screen is still current, and
    /// <c>State</c> and <c>Cursor</c> when the engine could not report them. <c>Load</c> is the outcome of the last
    /// load in the step, or null for none. <c>Copied</c> is the text the last copy or cut put on the session
    /// clipboard, or null.</summary>
    private sealed record StepResult(RenderedBitmap? Frame, double Scale, ShownState? State, PageCursor? Cursor,
        LoadOutcome? Load, string? Copied, IReadOnlyList<string> Errors);
}
