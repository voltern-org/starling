// SPDX-License-Identifier: Apache-2.0
using Starling.Common;
using Starling.Common.Image;
using Starling.Engine;

namespace Starling.Native;

/// <summary>
/// A page session, the cancellation source of the load in flight so another thread can stop it, the
/// session's last failure so any thread can read it, and the host's receiver of load frames.
/// </summary>
internal sealed unsafe class NativeSession(PageSession page)
{
    private CancellationTokenSource? _load;
    private NativeFailure? _lastFailure;
    private LoadFrameCallback? _loadFrame;

    public PageSession Page { get; } = page;

    /// <summary>Null stops load frames, so a load paints none.</summary>
    public void SetLoadFrameCallback(LoadFrameCallback? callback)
    {
        _loadFrame = callback;
        Page.LoadFrame = callback is null ? null : PublishLoadFrame;
    }

    public NativeFailure? LastFailure => Volatile.Read(ref _lastFailure);

    public void Record(NativeFailure failure) => Volatile.Write(ref _lastFailure, failure);

    /// <summary>Runs a load and returns null, or the failure, which is <see cref="NativeErrorCode.Stopped"/> after <see cref="Stop"/>.</summary>
    public NativeFailure? Load(
        Func<PageSession, CancellationToken, Task<Result<PageState, RenderError>>> load)
    {
        // Not disposed: a stop on another thread may still be cancelling it, and it owns no timer or wait handle.
        var source = new CancellationTokenSource();
        Volatile.Write(ref _load, source);
        try
        {
            var result = load(Page, source.Token).GetAwaiter().GetResult();
            if (result.IsOk)
            {
                return null;
            }

            var code = source.IsCancellationRequested ? NativeErrorCode.Stopped : NativeErrorCode.Other;
            return new NativeFailure(code, result.Error.Message);
        }
        catch (Exception ex) when (source.IsCancellationRequested)
        {
            return new NativeFailure(NativeErrorCode.Stopped, ex.GetBaseException().Message);
        }
        finally
        {
            Interlocked.CompareExchange(ref _load, null, source);
        }
    }

    public void Stop() => Volatile.Read(ref _load)?.Cancel();

    // Runs on an engine thread while the session call that started the load is still blocked.
    private void PublishLoadFrame(RenderedBitmap frame)
    {
        using (frame)
        {
            if (_loadFrame is not { } callback)
            {
                return;
            }

            fixed (byte* rgba = frame.Rgba)
            {
                callback.Function(callback.Context, rgba, frame.Width, frame.Height);
            }
        }
    }
}

/// <summary>A host function and the context it passes back, set together so a load never pairs one with the other's
/// predecessor.</summary>
internal sealed unsafe class LoadFrameCallback(delegate* unmanaged<IntPtr, byte*, int, int, void> function, IntPtr context)
{
    public delegate* unmanaged<IntPtr, byte*, int, int, void> Function { get; } = function;

    public IntPtr Context { get; } = context;
}
