// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Diagnostics;
using Starling.Common.Image;
using Starling.Dom;
using Starling.Paint;

namespace Starling.Engine;

/// <summary>Set RenderOptions.Rendering to this renderer's Services before creating the page.</summary>
public interface ITextureRenderer<TView> : IRenderDevice<TView>
{
    RenderServices Services { get; }
}

/// <summary>Set RenderOptions.Rendering to this target's Services before creating the page.</summary>
public interface IRenderTarget
{
    RenderServices Services { get; }

    /// <summary>Permanent loss requires a replacement target. Must not block.</summary>
    bool IsLost { get; }

    /// <summary>Borrow the plan for a full replay directly to the target. Return false to decline.</summary>
    ValueTask<bool> RenderAsync(RenderPlan plan, CancellationToken cancellationToken);
}

public interface IPageOutput : IDisposable
{
    /// <summary>Returns false for unchanged, busy, superseded or declined frames.</summary>
    Task<bool> PresentIfChangedAsync(CancellationToken ct = default);

    /// <summary>Tests against this output's last acceptance. Does not consume changes.</summary>
    Task<bool> NeedsRenderAsync(CancellationToken ct = default);
}

public interface IFrameOutput<TView> : IPageOutput
{
    /// <summary>Accepts the current version. Dispose the returned reader after use.</summary>
    Task<IFrameLease<TView>> AcquireAsync(CancellationToken ct = default);

    /// <summary>Offers even an unchanged frame. Returning false leaves delivery pending.</summary>
    Task<bool> DeliverAsync(Func<IFrameLease<TView>, bool> accept, CancellationToken ct = default);
}

public sealed partial class PageSession
{
    private readonly Lock _bitmapLock = new();
    private IFrameOutput<BitmapView>? _capture;
    private IFrameOutput<BitmapView>? _bitmapOutput;
    private PageAudio? _audio;

    public IFrameOutput<BitmapView> BitmapOutput => BitmapSlot(ref _bitmapOutput);

    /// <summary>The audio of the shown page's media elements, for the host to play.</summary>
    public PageAudio Audio
    {
        get
        {
            lock (_bitmapLock)
            {
                return _audio ??= new PageAudio(AudioDocuments);
            }
        }
    }

    // The shown page's document and the documents of its frames, whose media elements all mix into Audio.
    private List<Document> AudioDocuments()
    {
        if (Volatile.Read(ref _page) is not { } page)
        {
            return [];
        }

        if (page.Images.Frames is not { } frames)
        {
            return [page.Document];
        }

        var documents = new List<Document> { page.Document };
        frames.AddDocuments(documents);
        return documents;
    }

    private IFrameOutput<BitmapView> BitmapSlot(ref IFrameOutput<BitmapView>? slot)
    {
        lock (_bitmapLock)
        {
            return slot ??= CreateBitmapOutput(static (_, _) => ValueTask.FromResult(true));
        }
    }

    public IFrameOutput<BitmapView> CreateBitmapOutput(Func<IFrameLease<BitmapView>, CancellationToken, ValueTask<bool>> present)
    {
        ArgumentNullException.ThrowIfNull(present);
        ObjectDisposedException.ThrowIf(_lifetime.IsCancellationRequested, this);
        return CreateOutput(_layout.Services.CreateBitmapDevice(), present);
    }

    internal IFrameOutput<BitmapView> CreateBrowserOutput(bool transparent)
        => CreateOutput(transparent ? _layout.Renderer.CreateTransparentBitmapDevice() : _layout.Services.CreateBitmapDevice(),
            static (_, _) => ValueTask.FromResult(true));

    /// <summary>Presentation makes the completed texture available to AcquireAsync.</summary>
    public IFrameOutput<TView> CreateTextureOutput<TView>(ITextureRenderer<TView> renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        CheckServices(renderer.Services, nameof(renderer));
        return CreateOutput(renderer, static (_, _) => ValueTask.FromResult(true));
    }

    public IPageOutput CreateTargetOutput(IRenderTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        CheckServices(target.Services, nameof(target));
        ObjectDisposedException.ThrowIf(_lifetime.IsCancellationRequested, this);
        return new TargetOutput(this, target);
    }

    private void CheckServices(RenderServices services, string parameterName)
    {
        if (!ReferenceEquals(services, _layout.Services))
        {
            throw new ArgumentException("Set RenderOptions.Rendering to the output's Services before creating the page.", parameterName);
        }
    }

    /// <summary>The callback borrows a completed frame. Retain it before returning if the host still needs it.</summary>
    public IFrameOutput<TView> CreateOutput<TView>(IRenderDevice<TView> device, Func<IFrameLease<TView>, CancellationToken, ValueTask<bool>> present)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(present);
        ObjectDisposedException.ThrowIf(_lifetime.IsCancellationRequested, this);
        return new FrameOutput<TView>(this, device, present);
    }

    private sealed class TargetOutput(PageSession page, IRenderTarget target) : IPageOutput
    {
        private readonly CancellationTokenSource _stop = new();
        private int _busy;
        private long _accepted;

        public Task<bool> NeedsRenderAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
            return page.ReadAsync(() => page._page is not null && (target.IsLost || !page.IsCurrent(_accepted)), ct);
        }

        public async Task<bool> PresentIfChangedAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested || page._lifetime.IsCancellationRequested, this);
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Exchange(ref _busy, 1) != 0)
            {
                return false;
            }

            RetainedFrame? scene = null;
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token, page._lifetime.Token);
                var token = linked.Token;
                scene = await page.ReadAsync(() =>
                {
                    CheckTarget();
                    return page._page is null || page.IsCurrent(_accepted) ? null : page.FreezeScene(0, null).Retain();
                }, token).ConfigureAwait(false);
                if (scene is null)
                {
                    return false;
                }

                token.ThrowIfCancellationRequested();
                if (!await target.RenderAsync(scene.Plan, token).ConfigureAwait(false))
                {
                    return false;
                }

                return await page.ReadAsync(() =>
                {
                    CheckTarget();
                    if (!page.IsCurrent(scene.Revision))
                    {
                        return false;
                    }

                    _accepted = scene.Revision;
                    return true;
                }, token).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
                scene?.Release();
            }
        }

        private void CheckTarget()
        {
            if (target.IsLost)
            {
                throw new RenderDeviceLostException();
            }
        }

        public void Dispose() => _stop.Cancel();
    }

    private sealed class FrameOutput<TView> : IFrameOutput<TView>
    {
        private readonly PageSession _page;
        private readonly IRenderDevice<TView> _device;
        private readonly Func<IFrameLease<TView>, CancellationToken, ValueTask<bool>> _present;
        private readonly SemaphoreSlim _delivery = new(1, 1);
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationTokenRegistration _registration;
        private IFrameLease<TView>? _slot;
        private long _slotRevision;
        private long _accepted;

        public FrameOutput(PageSession page, IRenderDevice<TView> device, Func<IFrameLease<TView>, CancellationToken, ValueTask<bool>> present)
        {
            _page = page;
            _device = device;
            _present = present;
            _registration = page._lifetime.Token.UnsafeRegister(static state => ((FrameOutput<TView>)state!).Dispose(), this);
        }

        public Task<bool> NeedsRenderAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
            return _page.ReadAsync(() => _page._page is not null && (_device.IsLost || !_page.IsCurrent(Volatile.Read(ref _accepted))), ct);
        }

        public Task<bool> PresentIfChangedAsync(CancellationToken ct = default) => DeliverAsync(_present, true, ct);

        public Task<bool> DeliverAsync(Func<IFrameLease<TView>, bool> accept, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(accept);
            return DeliverAsync((lease, _) => ValueTask.FromResult(accept(lease)), false, ct);
        }

        public async Task<IFrameLease<TView>> AcquireAsync(CancellationToken ct = default)
        {
            IFrameLease<TView>? result = null;
            await DeliverAsync(lease =>
            {
                result = lease.Retain();
                return true;
            }, ct).ConfigureAwait(false);
            return result!;
        }

        private async Task<bool> DeliverAsync(Func<IFrameLease<TView>, CancellationToken, ValueTask<bool>> accept, bool changedOnly, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
            var token = linked.Token;
            if (!await _delivery.WaitAsync(changedOnly ? 0 : Timeout.Infinite, token).ConfigureAwait(false))
            {
                return false;
            }

            try
            {
                while (true)
                {
                    CheckDevice();
                    var scene = await _page.ReadAsync(() => changedOnly && (_page._page is null || _page.IsCurrent(_accepted))
                        ? null : _page.FreezeScene(_slotRevision, _slot?.Descriptor.Version).Retain(), token).ConfigureAwait(false);
                    if (scene is null)
                    {
                        return false;
                    }

                    try
                    {
                        if (_slot is null || _slotRevision != scene.Revision)
                        {
                            using var previous = _slot;
                            _slot = null;
                            IFrameLease<TView> next;
                            using (StarlingTelemetry.Span("paint", "submit"))
                            {
                                next = await _device.SubmitAsync(scene.Plan, previous, token).ConfigureAwait(false);
                            }

                            if (next.Descriptor.Extent != scene.Plan.Extent || next.Descriptor.Scale != scene.Plan.Scale)
                            {
                                next.Dispose();
                                throw new InvalidOperationException("The submitted frame does not match the planned geometry.");
                            }

                            _slot = next;
                            _slotRevision = scene.Revision;
                            if (!await _page.ReadAsync(() => _page.IsCurrent(scene.Revision), token).ConfigureAwait(false))
                            {
                                if (changedOnly)
                                {
                                    return false;
                                }

                                continue;
                            }
                        }

                        token.ThrowIfCancellationRequested();
                        CheckDevice();
                        try
                        {
                            using var reader = _slot.Retain();
                            if (!await accept(reader, token).ConfigureAwait(false))
                            {
                                return false;
                            }
                        }
                        catch
                        {
                            // A failed presenter may have lost its device. Never offer that slot again.
                            var failed = _slot;
                            _slot = null;
                            Volatile.Write(ref _accepted, 0);
                            failed.Dispose();
                            throw;
                        }

                        Volatile.Write(ref _accepted, scene.Revision);
                        return true;
                    }
                    finally
                    {
                        scene.Release();
                    }
                }
            }
            finally
            {
                _delivery.Release();
                if (_stop.IsCancellationRequested)
                {
                    ReleaseIdleSlot();
                }
            }
        }

        private void CheckDevice()
        {
            if (_device.IsLost)
            {
                _slot?.Dispose();
                _slot = null;
                throw new RenderDeviceLostException();
            }
        }

        public void Dispose()
        {
            _registration.Unregister();
            _stop.Cancel();
            ReleaseIdleSlot();
        }

        private void ReleaseIdleSlot()
        {
            if (_delivery.Wait(0))
            {
                var slot = _slot;
                _slot = null;
                _delivery.Release();
                slot?.Dispose();
            }
        }
    }
}
