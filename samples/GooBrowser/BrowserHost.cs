// SPDX-License-Identifier: Apache-2.0
using Starling.Common;
using Starling.Common.Diagnostics;
using Starling.Common.Image;
using Starling.Engine;

namespace Starling.Samples.GooBrowser;

/// <summary>Navigation status shown by the chrome.</summary>
internal abstract record LoadStatus
{
    public sealed record Idle : LoadStatus;

    public sealed record Loading : LoadStatus;

    public sealed record Failed(string Message) : LoadStatus;
}

/// <summary>A painted page. Scale is the device pixels per CSS pixel it was painted at.</summary>
internal readonly record struct PageFrame(BitmapView Bitmap, double Scale);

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

    private readonly CancellationTokenSource _life = new();
    private BrowserInputQueue? _input;
    private PageSession? _session;
    private IFrameOutput<BitmapView>? _output;
    private Surface _surface = new(default, 1);
    private Surface _applied;
    private CancellationTokenSource? _navigation;
    private Task? _frames;
    private bool _hasPage;
    private bool _resizing;

    public event EventHandler<PageState>? StateChanged;

    public event EventHandler<PageFrame>? Rendered;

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
            if (_session is null)
            {
                _applied = _surface;
                var ui = TaskScheduler.FromCurrentSynchronizationContext();
                _session = new PageSession(new RenderOptions(_applied.Viewport, 16) { DeviceScaleFactor = _applied.Scale });
                _output = _session.CreateBitmapOutput(async (frame, ct) => await Task.Factory.StartNew(() =>
                {
                    if (_life.IsCancellationRequested || Rendered is not { } present)
                    {
                        return false;
                    }

                    present(this, new PageFrame(frame.View, frame.Descriptor.Scale));
                    return true;
                }, ct, TaskCreationOptions.None, ui));
            }
            var result = await Run(s => load(s, navigation.Token));
            navigation.Token.ThrowIfCancellationRequested();
            if (result.IsErr)
            {
                StatusChanged?.Invoke(this, new LoadStatus.Failed(result.Error.Message));
                return;
            }
            var state = result.Value;
            _input ??= new BrowserInputQueue(_session, PublishAsync,
                message => StatusChanged?.Invoke(this, new LoadStatus.Failed(message)), _life.Token);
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
        using var span = StarlingTelemetry.Span("goo", "present");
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
                using (StarlingTelemetry.Span("goo", "advance"))
                {
                    state = await Run(s => s.AdvanceAsync(ct: ct));
                }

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
        if (_input is not null)
        {
            await _input.Drained;
        }
        if (_frames is { } frames)
        {
            await frames;
        }
        if (_session is { } session)
        {
            _output?.Dispose();
            await session.DisposeAsync();
        }
        _life.Dispose();
    }
}
