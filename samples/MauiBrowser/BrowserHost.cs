// SPDX-License-Identifier: Apache-2.0
using Starling.Common;
using Starling.Common.Image;
using Starling.Engine;
using Starling.Mcp;
using Starling.Mcp.Browser;

namespace Starling.Samples.MauiBrowser;

/// <summary>Navigation status shown by the chrome.</summary>
internal abstract record LoadStatus
{
    public sealed record Idle : LoadStatus;

    public sealed record Loading : LoadStatus;

    public sealed record Failed(string Message) : LoadStatus;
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

    /// <summary>A random token made when the app started.</summary>
    public sealed record Generated : McpTokenSource;

    /// <summary>A random token that replaced the previous one at <paramref name="Time"/>.</summary>
    public sealed record Rolled(DateTimeOffset Time) : McpTokenSource;
}

/// <summary>
/// Drives one <see cref="PageSession"/> for the UI. Call it and handle its events on the UI thread.
/// </summary>
/// <remarks>
/// PageSession runs layout and paint on the calling thread, so every call goes through Task.Run.
/// The session serializes its own operations; input is queued here so key order is kept.
/// </remarks>
internal sealed class BrowserHost : IAsyncDisposable
{
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(33);
    private static readonly string? s_requestedMcpUrl =
        Environment.GetEnvironmentVariable("STARLING_MCP_URL") is { Length: > 0 } url ? url : null;

    private const string McpTokenVariable = "STARLING_MCP_TOKEN";

    private readonly CancellationTokenSource _life = new();
    private readonly SemaphoreSlim _mcpChange = new(1, 1);
    private BrowserInputQueue? _input;
    private PageSession? _session;
    private IFrameOutput<BitmapView>? _output;
    private StarlingMcpServer? _mcp;
    private McpServerStatus? _stoppedMcpStatus;
    private Surface _surface = new(default, 1);
    private Surface _applied;
    private CancellationTokenSource? _navigation;
    private Task? _frames;
    private bool _hasPage;
    private bool _resizing;

    public event EventHandler<PageState>? StateChanged;

    public event Func<RenderedBitmap, bool>? Rendered;

    public event EventHandler<LoadStatus>? StatusChanged;

    public event EventHandler<McpStatus>? McpChanged;

    public BrowserHost()
    {
        if (Environment.GetEnvironmentVariable(McpTokenVariable) is { Length: > 0 } variable)
        {
            try
            {
                McpToken = new McpClientAccess.Bearer(variable);
                McpTokenSource = new McpTokenSource.EnvironmentVariable();
                return;
            }
            catch (ArgumentException)
            {
                McpTokenError = $"{McpTokenVariable} is not an RFC 6750 b64token";
            }
        }

        McpToken = McpClientAccess.Bearer.Generate();
        McpTokenSource = new McpTokenSource.Generated();
    }

    /// <summary>Where the Model Context Protocol server listens when it is on.</summary>
    public static string McpUrl { get; } = s_requestedMcpUrl ?? "http://127.0.0.1:3078/mcp";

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

    public Task NavigateAsync(string url) => LoadAsync((s, ct) => s.NavigateAsync(url, ct));

    public Task BackAsync() => LoadAsync((s, ct) => s.BackAsync(ct));

    public Task ForwardAsync() => LoadAsync((s, ct) => s.ForwardAsync(ct));

    public Task ReloadAsync() => LoadAsync((s, ct) => s.ReloadAsync(ct));

    public void Stop() => _navigation?.Cancel();

    /// <summary>Sets the viewport in CSS pixels. Sizes below one pixel are ignored.</summary>
    public Task ResizeAsync(double width, double height)
    {
        var size = new ViewportSize((int)Math.Floor(width), (int)Math.Floor(height));
        return size.Width < 1 || size.Height < 1 ? Task.CompletedTask : ShowOnAsync(_surface with { Viewport = size });
    }

    /// <summary>Sets device pixels per CSS pixel. Scales that are not finite and positive are ignored.</summary>
    public Task SetScaleAsync(double scale)
        => double.IsFinite(scale) && scale > 0 ? ShowOnAsync(_surface with { Scale = scale }) : Task.CompletedTask;

    private async Task ShowOnAsync(Surface surface)
    {
        if (surface == _surface)
        {
            return;
        }
        _surface = surface;
        if (_session is null && surface.Viewport.Width >= 1 && s_requestedMcpUrl is not null)
        {
            await StartMcpAsync();
            return;
        }
        if (!_hasPage || _resizing)
        {
            return;
        }
        _resizing = true;
        try
        {
            if (await ApplySurfaceAsync() is { } state)
            {
                await PublishAsync(state);
            }
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusChanged?.Invoke(this, new LoadStatus.Failed(ex.Message));
        }
        finally
        {
            _resizing = false;
        }
    }

    // Window drags produce many sizes. Each pass applies only the latest surface.
    private async Task<PageState?> ApplySurfaceAsync()
    {
        PageState? state = null;
        while (_applied != _surface)
        {
            var target = _surface;
            if (target.Scale != _applied.Scale)
            {
                state = await Run(s => s.SetDeviceScaleAsync(target.Scale, _life.Token));
            }
            if (target.Viewport != _applied.Viewport)
            {
                state = await Run(s => s.ResizeAsync(target.Viewport, _life.Token));
            }
            _applied = target;
        }
        return state;
    }

    public void Send(BrowserInput input) => _input?.Send(input);

    private async Task LoadAsync(Func<PageSession, CancellationToken, Task<Result<PageState, RenderError>>> load)
    {
        if (_surface.Viewport.Width < 1)
        {
            return;
        }
        _navigation?.Cancel();
        using var navigation = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _navigation = navigation;
        StatusChanged?.Invoke(this, new LoadStatus.Loading());
        try
        {
            EnsureSession();
            var result = await Run(s => load(s, navigation.Token));
            navigation.Token.ThrowIfCancellationRequested();
            if (result.IsErr)
            {
                StatusChanged?.Invoke(this, new LoadStatus.Failed(result.Error.Message));
                return;
            }
            var state = await ShowPageAsync(result.Value);
            StatusChanged?.Invoke(this, new LoadStatus.Idle());
            await PublishAsync(state);
            _frames ??= FrameLoopAsync(_life.Token);
        }
        catch (OperationCanceledException) when (navigation.IsCancellationRequested)
        {
            if (ReferenceEquals(_navigation, navigation) && !_life.IsCancellationRequested)
            {
                StatusChanged?.Invoke(this, new LoadStatus.Idle());
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusChanged?.Invoke(this, new LoadStatus.Failed(ex.Message));
        }
        finally
        {
            if (ReferenceEquals(_navigation, navigation))
            {
                _navigation = null;
            }
        }
    }

    private async Task PublishAsync(PageState state)
    {
        StateChanged?.Invoke(this, state);
        var ct = _life.Token;
        await Task.Run(() => _output!.PresentIfChangedAsync(ct), ct);
    }

    // Timers, animation frames and late layout only reach the screen through this loop. Each tick is a
    // rendering opportunity, so the rate stays steady and a tick that changes no pixels skips the paint.
    private async Task FrameLoopAsync(CancellationToken ct)
    {
        try
        {
            using var ticks = new PeriodicTimer(FrameInterval);
            while (true)
            {
                await ticks.WaitForNextTickAsync(ct);
                PageState state;
                try
                {
                    state = await Run(s => s.AdvanceAsync(ct: ct));
                }
                catch (NoPageLoadedException)
                {
                    // The loop runs before the first page when agents are served.
                    continue;
                }
                await PublishAsync(_hasPage ? state : await ShowPageAsync(state));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusChanged?.Invoke(this, new LoadStatus.Failed(ex.Message));
        }
    }

    /// <summary>Starts the Model Context Protocol server at <see cref="McpUrl"/> with the current access. Does
    /// nothing while it runs or before the page view has a size.</summary>
    public async Task StartMcpAsync()
    {
        // Starts and stops run one at a time, in the order they were asked for.
        await _mcpChange.WaitAsync(_life.Token);
        try
        {
            if (_mcp is not null || _surface.Viewport.Width < 1)
            {
                return;
            }
            // An agent can load the first page, so the session and the frame loop start before any page.
            var session = EnsureSession();
            try
            {
                _mcp = await PageMcpServer.StartAsync(session, new Uri(McpUrl), McpAccess, _life.Token);
            }
            catch (Exception ex) when (ex is UriFormatException or ArgumentException or System.Net.HttpListenerException)
            {
                McpChanged?.Invoke(this, new McpStatus.Failed(ex.Message));
                return;
            }
            // The access can change while the server starts.
            _mcp.SetAccess(McpAccess);
            _frames ??= FrameLoopAsync(_life.Token);
            McpChanged?.Invoke(this, new McpStatus.On());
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
            McpChanged?.Invoke(this, new McpStatus.Off());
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

    private PageSession EnsureSession()
    {
        if (_session is null)
        {
            _applied = _surface;
            _session = new PageSession(new RenderOptions(_applied.Viewport, 16) { DeviceScaleFactor = _applied.Scale });
            _output = _session.CreateBitmapOutput(async (frame, ct) =>
            {
                // Core Graphics can keep the array after presentation returns.
                using var bitmap = await frame.ExportAsync(ct);
                return await MainThread.InvokeOnMainThreadAsync(() =>
                    !ct.IsCancellationRequested && Rendered?.Invoke(bitmap) == true);
            });
        }
        return _session;
    }

    // The first page, from the address bar or from an agent, starts input and takes the current surface.
    private async Task<PageState> ShowPageAsync(PageState state)
    {
        _input ??= new BrowserInputQueue(EnsureSession(), PublishAsync,
            message => StatusChanged?.Invoke(this, new LoadStatus.Failed(message)), _life.Token);
        _hasPage = true;
        return await ApplySurfaceAsync() ?? state;
    }

    private readonly record struct Surface(ViewportSize Viewport, double Scale);

    private Task<T> Run<T>(Func<PageSession, Task<T>> work)
    {
        var session = _session ?? throw new InvalidOperationException("No session has started.");
        return Task.Run(() => work(session));
    }

    public async ValueTask DisposeAsync()
    {
        await _life.CancelAsync();
        if (_input is not null)
        {
            await _input.Drained;
        }
        if (_frames is { } frames)
        {
            await frames;
        }
        if (_mcp is { } mcp)
        {
            await mcp.DisposeAsync();
        }
        if (_session is { } session)
        {
            _output?.Dispose();
            await session.DisposeAsync();
        }
        _life.Dispose();
        _mcpChange.Dispose();
    }
}
