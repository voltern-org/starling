// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Starling.Common;
using Starling.Common.Image;
using Starling.Engine;

namespace Starling.Samples.MauiBrowser;

/// <summary>Navigation status shown by the chrome.</summary>
internal abstract record LoadStatus
{
    public sealed record Idle : LoadStatus;

    public sealed record Loading : LoadStatus;

    public sealed record Failed(string Message) : LoadStatus;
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
    private static readonly TimeSpan ActiveFrameInterval = TimeSpan.FromMilliseconds(33);
    private static readonly TimeSpan IdleFrameInterval = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource _life = new();
    private readonly List<PageInput> _input = [];
    private PageSession? _session;
    private Surface _surface = new(default, 1);
    private Surface _applied;
    private CancellationTokenSource? _navigation;
    private Task? _frames;
    private bool _hasPage;
    private bool _pumping;
    private bool _resizing;
    private byte[]? _shown;
    private TimeSpan _frameInterval = ActiveFrameInterval;

    public event EventHandler<PageState>? StateChanged;

    public event EventHandler<RenderedBitmap>? Rendered;

    public event EventHandler<LoadStatus>? StatusChanged;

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

    public void Send(PageInput input)
    {
        if (!_hasPage)
        {
            return;
        }
        // Moves and scrolls arrive faster than the engine handles them, so merge them while queued.
        var last = _input.Count > 0 ? _input[^1] : null;
        switch (input, last)
        {
            case (PageInput.Move, PageInput.Move):
                _input[^1] = input;
                break;
            case (PageInput.Scroll next, PageInput.Scroll queued):
                _input[^1] = queued with { DeltaX = queued.DeltaX + next.DeltaX, DeltaY = queued.DeltaY + next.DeltaY };
                break;
            default:
                _input.Add(input);
                break;
        }
        if (!_pumping)
        {
            _ = PumpInputAsync();
        }
    }

    private async Task PumpInputAsync()
    {
        _pumping = true;
        try
        {
            while (_input.Count > 0)
            {
                var input = _input[0];
                _input.RemoveAt(0);
                var ct = _life.Token;
                var result = await Run(s => input switch
                {
                    PageInput.Click c => s.ClickAsync(c.X, c.Y, ct),
                    PageInput.Move m => Ok(s.MoveAsync(m.X, m.Y, ct)),
                    PageInput.Scroll w => Ok(s.ScrollAsync(w.X, w.Y, w.DeltaX, w.DeltaY, ct)),
                    PageInput.Key k => Ok(s.PressKeyAsync(k.Value, k.Shift, k.Ctrl, k.Alt, ct: ct)),
                    _ => throw new UnreachableException(),
                });
                if (result.IsErr)
                {
                    StatusChanged?.Invoke(this, new LoadStatus.Failed(result.Error.Message));
                }
                else
                {
                    await PublishAsync(result.Value);
                }
            }
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _input.Clear();
            StatusChanged?.Invoke(this, new LoadStatus.Failed(ex.Message));
        }
        finally
        {
            _pumping = false;
        }
    }

    private static async Task<Result<PageState, RenderError>> Ok(Task<PageState> state)
        => Result<PageState, RenderError>.Ok(await state.ConfigureAwait(false));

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
            if (_session is null)
            {
                _applied = _surface;
                _session = new PageSession(new RenderOptions(_applied.Viewport, 16) { DeviceScaleFactor = _applied.Scale });
            }
            var result = await Run(s => load(s, navigation.Token));
            navigation.Token.ThrowIfCancellationRequested();
            if (result.IsErr)
            {
                StatusChanged?.Invoke(this, new LoadStatus.Failed(result.Error.Message));
                return;
            }
            var state = result.Value;
            _hasPage = true;
            state = await ApplySurfaceAsync() ?? state;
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
        var frame = await Run(s => s.RenderAsync(_life.Token));
        if (_shown is { } shown && shown.AsSpan().SequenceEqual(frame.Rgba))
        {
            _frameInterval = TimeSpan.FromTicks(Math.Min(_frameInterval.Ticks * 2, IdleFrameInterval.Ticks));
            return;
        }
        _shown = frame.Rgba;
        _frameInterval = ActiveFrameInterval;
        Rendered?.Invoke(this, frame);
    }

    // Timers, animation frames and late layout only reach the screen through this loop.
    // Each tick lays out and paints the whole viewport, so the loop slows down while frames repeat.
    private async Task FrameLoopAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_frameInterval, ct);
                var state = await Run(s => s.AdvanceAsync(ct: ct));
                await PublishAsync(state);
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

    private readonly record struct Surface(ViewportSize Viewport, double Scale);

    private Task<T> Run<T>(Func<PageSession, Task<T>> work)
    {
        var session = _session ?? throw new InvalidOperationException("No session has started.");
        return Task.Run(() => work(session));
    }

    public async ValueTask DisposeAsync()
    {
        await _life.CancelAsync();
        if (_frames is { } frames)
        {
            await frames;
        }
        if (_session is { } session)
        {
            await session.DisposeAsync();
        }
        _life.Dispose();
    }
}
