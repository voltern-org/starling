// SPDX-License-Identifier: Apache-2.0
using Starling.Common;
using Starling.Common.Image;
using Starling.Engine;
using Starling.Mcp;
using Starling.Mcp.Browser;

namespace Starling.Native;

/// <summary>
/// A page session, the load in flight so another thread can stop it, the session's last failure so any thread can
/// read it, and the host's receiver of load frames.
/// </summary>
internal sealed unsafe class NativeSession(PageSession page)
{
    private NativeLoad? _load;
    private NativeFailure? _lastFailure;
    private LoadFrameCallback? _loadFrame;
    private readonly Lock _mcpLock = new();
    private StarlingMcpServer? _mcp;

    // Not disposed: a stop on another thread may still be cancelling it, and it owns no timer or wait handle.
    private sealed class NativeLoad
    {
        public CancellationTokenSource Abandon { get; } = new();

        public volatile bool Stopped;
    }

    public PageSession Page { get; } = page;

    /// <summary>Null stops load frames, so a load paints none.</summary>
    public void SetLoadFrameCallback(LoadFrameCallback? callback)
    {
        _loadFrame = callback;
        Page.LoadFrame = callback is null ? null : PublishLoadFrame;
    }

    /// <summary>Null stops the calls.</summary>
    public void SetWorkQueuedCallback(WorkQueuedCallback? callback)
        => Page.WorkQueued = callback is null ? null : () => callback.Function(callback.Context);

    public NativeFailure? LastFailure => Volatile.Read(ref _lastFailure);

    public void Record(NativeFailure failure) => Volatile.Write(ref _lastFailure, failure);

    /// <summary>Runs a load and returns null, or the failure, which is <see cref="NativeErrorCode.Stopped"/> after
    /// <see cref="Stop"/> or <see cref="Abandon"/>.</summary>
    public NativeFailure? Load(
        Func<PageSession, CancellationToken, Task<Result<PageState, RenderError>>> load)
    {
        var current = new NativeLoad();
        Volatile.Write(ref _load, current);
        try
        {
            var result = load(Page, current.Abandon.Token).GetAwaiter().GetResult();
            if (result.IsOk)
            {
                return null;
            }

            var code = Ended(current) ? NativeErrorCode.Stopped : NativeErrorCode.Other;
            return new NativeFailure(code, result.Error.Message);
        }
        catch (Exception ex) when (Ended(current))
        {
            return new NativeFailure(NativeErrorCode.Stopped, ex.GetBaseException().Message);
        }
        finally
        {
            Interlocked.CompareExchange(ref _load, null, current);
        }
    }

    private static bool Ended(NativeLoad load) => load.Stopped || load.Abandon.IsCancellationRequested;

    /// <summary>HTML "stop loading a navigable": see <see cref="PageSession.Stop"/>. A load that has not reached the
    /// page session yet is abandoned.</summary>
    public void Stop()
    {
        if (Volatile.Read(ref _load) is not { } current)
        {
            // The shown page's load after its first frame.
            Page.Stop();
            return;
        }

        current.Stopped = true;
        if (!Page.Stop())
        {
            current.Abandon.Cancel();
        }
    }

    /// <summary>Starts the Model Context Protocol server for this page, for the clients <paramref name="access"/>
    /// names.</summary>
    /// <exception cref="InvalidOperationException">The server is already running.</exception>
    public void StartMcp(Uri endpoint, McpClientAccess access)
    {
        lock (_mcpLock)
        {
            if (_mcp is not null)
            {
                throw new InvalidOperationException($"The MCP server is already running at {_mcp.Endpoint}.");
            }

            Volatile.Write(
                ref _mcp,
                PageMcpServer.StartAsync(Page, endpoint, access, CancellationToken.None).GetAwaiter().GetResult());
        }
    }

    /// <summary>The running server, without waiting for a start or stop on another thread.</summary>
    /// <exception cref="InvalidOperationException">The server is not running.</exception>
    public StarlingMcpServer RunningMcp
        => Volatile.Read(ref _mcp) ?? throw new InvalidOperationException("The MCP server is not running.");

    /// <summary>Stops the server and cancels its tool calls in flight. Does nothing when it is not running.</summary>
    public void StopMcp()
    {
        lock (_mcpLock)
        {
            var server = Volatile.Read(ref _mcp);
            Volatile.Write(ref _mcp, null);
            server?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>Cancels the load in flight, at any stage. The previous page stays.</summary>
    public void Abandon() => Volatile.Read(ref _load)?.Abandon.Cancel();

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

/// <summary>A host function and the context it passes back, set together so a call never pairs one with the other's
/// predecessor.</summary>
internal sealed unsafe class WorkQueuedCallback(delegate* unmanaged<IntPtr, void> function, IntPtr context)
{
    public delegate* unmanaged<IntPtr, void> Function { get; } = function;

    public IntPtr Context { get; } = context;
}

/// <summary>A host function and the context it passes back, set together so a load never pairs one with the other's
/// predecessor.</summary>
internal sealed unsafe class LoadFrameCallback(delegate* unmanaged<IntPtr, byte*, int, int, void> function, IntPtr context)
{
    public delegate* unmanaged<IntPtr, byte*, int, int, void> Function { get; } = function;

    public IntPtr Context { get; } = context;
}
