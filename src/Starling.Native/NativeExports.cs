// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Starling.Common;
using Starling.Engine;

namespace Starling.Native;

/// <summary>C entry points over <see cref="PageSession"/>. See starling.h for the contract.</summary>
public static unsafe partial class NativeExports
{
    private const int Ok = 0;
    private const int Failed = -1;

    // Each thread owns its last error so a caller can read it without racing other threads.
    [ThreadStatic]
    private static IntPtr t_lastError;

    // A handle is a key into this table, not a GCHandle, so a stop that races or follows destroy finds nothing
    // instead of reading freed memory. Keys are never reused.
    private static readonly ConcurrentDictionary<IntPtr, NativeSession> s_sessions = new();
    private static long s_lastHandle;

    [UnmanagedCallersOnly(EntryPoint = "starling_session_create")]
    public static IntPtr SessionCreate(int width, int height)
    {
        try
        {
            WasmtimeResolver.Register();
            var page = new PageSession(new RenderOptions(new ViewportSize(width, height), 16));
            var handle = (IntPtr)Interlocked.Increment(ref s_lastHandle);
            s_sessions[handle] = new NativeSession(page);
            return handle;
        }
        catch (Exception ex)
        {
            SetError(ex.GetBaseException().Message);
            return IntPtr.Zero;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_session_destroy")]
    public static void SessionDestroy(IntPtr session)
    {
        if (!s_sessions.TryRemove(session, out var native))
        {
            return;
        }

        try
        {
            // Tool calls in flight hold the page, so end them before the page closes.
            native.StopMcp();
            // Once the session leaves the table no stop can reach its load, so end it here.
            native.Abandon();
            native.Page.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            SetError(ex.GetBaseException().Message);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_navigate")]
    public static int Navigate(IntPtr session, byte* url)
    {
        var text = Marshal.PtrToStringUTF8((IntPtr)url);
        return text is null ? Fail(session, "url is NULL.") : Load(session, (page, ct) => page.NavigateAsync(text, ct));
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_back")]
    public static int Back(IntPtr session)
        => Load(session, static (page, ct) => page.BackAsync(ct));

    [UnmanagedCallersOnly(EntryPoint = "starling_forward")]
    public static int Forward(IntPtr session)
        => Load(session, static (page, ct) => page.ForwardAsync(ct));

    [UnmanagedCallersOnly(EntryPoint = "starling_reload")]
    public static int Reload(IntPtr session)
        => Load(session, static (page, ct) => page.ReloadAsync(ct));

    [UnmanagedCallersOnly(EntryPoint = "starling_stop")]
    public static void Stop(IntPtr session)
    {
        if (!s_sessions.TryGetValue(session, out var native))
        {
            return;
        }

        try
        {
            native.Stop();
        }
        catch (Exception ex)
        {
            SetError(ex.GetBaseException().Message);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_can_go_back")]
    public static int CanGoBack(IntPtr session)
        => ReadState(session, static (state, _, _, _) => state.CanGoBack ? 1 : 0, null, 0, null);

    [UnmanagedCallersOnly(EntryPoint = "starling_can_go_forward")]
    public static int CanGoForward(IntPtr session)
        => ReadState(session, static (state, _, _, _) => state.CanGoForward ? 1 : 0, null, 0, null);

    [UnmanagedCallersOnly(EntryPoint = "starling_loading")]
    public static int Loading(IntPtr session)
        => ReadState(session, static (state, _, _, _) => state.Loading ? 1 : 0, null, 0, null);

    // Runs on any thread, so a failure sets only this thread's error and leaves the session's.
    [UnmanagedCallersOnly(EntryPoint = "starling_navigating")]
    public static int Navigating(IntPtr session)
    {
        try
        {
            return Get(session).Page.Navigating ? 1 : 0;
        }
        catch (Exception ex)
        {
            return Fail(ex.GetBaseException().Message);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_url")]
    public static int Url(IntPtr session, byte* buffer, nuint capacity, nuint* length)
        => ReadState(session, static (state, b, c, l) => WriteText(state.Url ?? "", b, c, l), buffer, capacity, length);

    [UnmanagedCallersOnly(EntryPoint = "starling_title")]
    public static int Title(IntPtr session, byte* buffer, nuint capacity, nuint* length)
        => ReadState(session, static (state, b, c, l) => WriteText(state.Title ?? "", b, c, l), buffer, capacity, length);

    [UnmanagedCallersOnly(EntryPoint = "starling_click")]
    public static int Click(IntPtr session, double x, double y)
    {
        try
        {
            var result = Get(session).Page.ClickAsync(x, y).GetAwaiter().GetResult();
            return result.IsErr ? Fail(session, result.Error.Message) : Ok;
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_advance")]
    public static int Advance(IntPtr session)
        => Run(session, static page => page.AdvanceAsync());

    [UnmanagedCallersOnly(EntryPoint = "starling_resize")]
    public static int Resize(IntPtr session, int width, int height)
        => Run(session, page => page.ResizeAsync(new ViewportSize(width, height)));

    [UnmanagedCallersOnly(EntryPoint = "starling_scroll")]
    public static int Scroll(IntPtr session, double x, double y, double deltaX, double deltaY)
        => Run(session, page => page.ScrollAsync(x, y, deltaX, deltaY));

    [UnmanagedCallersOnly(EntryPoint = "starling_pointer_move")]
    public static int PointerMove(IntPtr session, double x, double y)
        => Run(session, page => page.MoveAsync(x, y));

    [UnmanagedCallersOnly(EntryPoint = "starling_type_text")]
    public static int TypeText(IntPtr session, byte* text)
    {
        var value = Marshal.PtrToStringUTF8((IntPtr)text);
        return value is null ? Fail(session, "text is NULL.") : Run(session, page => page.TypeTextAsync(value));
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_press_key")]
    public static int PressKey(IntPtr session, byte* key)
    {
        var value = Marshal.PtrToStringUTF8((IntPtr)key);
        return value is null ? Fail(session, "key is NULL.") : Run(session, page => page.PressKeyAsync(value));
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_render")]
    public static int Render(IntPtr session, byte* buffer, nuint capacity, int* width, int* height)
    {
        try
        {
            var page = Get(session).Page;
            var size = page.GetFrameSizeAsync().GetAwaiter().GetResult();
            *width = size.Width;
            *height = size.Height;
            var needed = (nuint)size.Width * (nuint)size.Height * 4;

            int ShortBuffer() => Fail(session, new NativeFailure(
                NativeErrorCode.BufferTooSmall, $"Buffer holds {capacity} bytes; the frame needs {needed}."));

            if (needed > capacity)
            {
                // Fail before painting, so a short buffer neither costs a paint nor marks the frame as delivered.
                return ShortBuffer();
            }

            var delivered = page.BitmapOutput.DeliverAsync(lease =>
            {
                var frame = lease.View;
                *width = frame.Width;
                *height = frame.Height;
                needed = (nuint)frame.Rgba.Length;
                if (needed > capacity)
                {
                    return false;
                }

                frame.Rgba.Span.CopyTo(new Span<byte>(buffer, frame.Rgba.Length));
                return true;
            }, CancellationToken.None).GetAwaiter().GetResult();

            return delivered ? Ok : ShortBuffer();
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_last_error")]
    public static byte* LastError() => (byte*)t_lastError;

    private static int Run(IntPtr session, Func<PageSession, Task<PageState>> call)
    {
        try
        {
            call(Get(session).Page).GetAwaiter().GetResult();
            return Ok;
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }

    private static int Load(IntPtr session,
        Func<PageSession, CancellationToken, Task<Result<PageState, RenderError>>> load)
    {
        try
        {
            var failure = Get(session).Load(load);
            return failure is null ? Ok : Fail(session, failure);
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }

    private delegate int StateReader(PageState state, byte* buffer, nuint capacity, nuint* length);

    private static int ReadState(IntPtr session, StateReader read, byte* buffer, nuint capacity, nuint* length)
    {
        try
        {
            var state = Get(session).Page.GetStateAsync().GetAwaiter().GetResult();
            return read(state, buffer, capacity, length);
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }

    private static int WriteText(string text, byte* buffer, nuint capacity, nuint* length)
    {
        var count = Encoding.UTF8.GetByteCount(text);
        *length = (nuint)count;
        if ((nuint)count >= capacity)
        {
            throw new BufferTooSmallException($"Buffer holds {capacity} bytes; the text needs {count + 1} with its NUL.");
        }

        Encoding.UTF8.GetBytes(text, new Span<byte>(buffer, count));
        buffer[count] = 0;
        return Ok;
    }

    private static NativeSession Get(IntPtr session)
    {
        if (session == IntPtr.Zero)
        {
            throw new ArgumentNullException(nameof(session));
        }

        return s_sessions.TryGetValue(session, out var native)
            ? native
            : throw new ObjectDisposedException(nameof(session), "The session was destroyed.");
    }

    private static int Fail(IntPtr session, string message)
        => Fail(session, new NativeFailure(NativeErrorCode.Other, message));

    /// <summary>Sets this thread's error and, when the session is live, the session's.</summary>
    private static int Fail(IntPtr session, NativeFailure failure)
    {
        if (s_sessions.TryGetValue(session, out var native))
        {
            native.Record(failure);
        }

        return Fail(failure.Message);
    }

    private static int Fail(string message)
    {
        SetError(message);
        return Failed;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SetError(string message)
    {
        if (t_lastError != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(t_lastError);
        }

        t_lastError = Marshal.StringToCoTaskMemUTF8(message);
    }
}
