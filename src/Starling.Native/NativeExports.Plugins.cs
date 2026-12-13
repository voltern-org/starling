// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Starling.Native;

public static unsafe partial class NativeExports
{
    // Plugin handles draw from the same counter as session handles, so neither is ever valid as the other.
    private static readonly ConcurrentDictionary<IntPtr, NativePlugin> s_plugins = new();

    [UnmanagedCallersOnly(EntryPoint = "starling_plugin_create")]
    public static IntPtr PluginCreate(byte* wasmPath, int width, int height)
    {
        try
        {
            var path = Marshal.PtrToStringUTF8((IntPtr)wasmPath) ?? throw new ArgumentNullException(nameof(wasmPath));
            var plugin = NativePlugin.Load(path, width, height);
            var handle = (IntPtr)Interlocked.Increment(ref s_lastHandle);
            s_plugins[handle] = plugin;

            return handle;
        }
        catch (Exception ex)
        {
            SetError(ex.GetBaseException().Message);

            return IntPtr.Zero;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_plugin_destroy")]
    public static void PluginDestroy(IntPtr plugin)
    {
        if (s_plugins.TryRemove(plugin, out var native))
        {
            native.Dispose();
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_plugin_resize")]
    public static int PluginResize(IntPtr plugin, int width, int height)
        => WithPlugin(plugin, native => native.Resize(width, height));

    [UnmanagedCallersOnly(EntryPoint = "starling_plugin_set_device_scale")]
    public static int PluginSetDeviceScale(IntPtr plugin, double scale)
        => WithPlugin(plugin, native => native.SetDeviceScale(scale));

    [UnmanagedCallersOnly(EntryPoint = "starling_plugin_pointer_down")]
    public static int PluginPointerDown(IntPtr plugin, double x, double y)
        => WithPlugin(plugin, native => native.PointerDown(x, y));

    [UnmanagedCallersOnly(EntryPoint = "starling_plugin_needs_render")]
    public static int PluginNeedsRender(IntPtr plugin)
    {
        try
        {
            return GetPlugin(plugin).NeedsRender ? 1 : 0;
        }
        catch (Exception ex)
        {
            return Fail(ex.GetBaseException().Message);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_plugin_frame_size")]
    public static int PluginFrameSize(IntPtr plugin, int* width, int* height)
    {
        try
        {
            (*width, *height) = GetPlugin(plugin).FrameSize;

            return Ok;
        }
        catch (Exception ex)
        {
            return Fail(ex.GetBaseException().Message);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_plugin_render")]
    public static int PluginRender(IntPtr plugin, byte* buffer, nuint capacity, int* width, int* height)
    {
        try
        {
            var native = GetPlugin(plugin);
            (*width, *height) = native.FrameSize;
            var needed = (nuint)(*width) * (nuint)(*height) * 4;
            if (needed > capacity)
            {
                // Fail before painting, so a short buffer does not mark the frame as delivered.
                return Fail($"Buffer holds {capacity} bytes; the frame needs {needed}.");
            }

            using var lease = native.Render();
            var frame = lease.View;
            *width = frame.Width;
            *height = frame.Height;
            if ((nuint)frame.Rgba.Length > capacity)
            {
                return Fail($"Buffer holds {capacity} bytes; the frame needs {frame.Rgba.Length}.");
            }

            frame.Rgba.Span.CopyTo(new Span<byte>(buffer, frame.Rgba.Length));
            native.AcceptFrame();

            return Ok;
        }
        catch (Exception ex)
        {
            return Fail(ex.GetBaseException().Message);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_plugin_take_open_request")]
    public static int PluginTakeOpenRequest(IntPtr plugin, byte* buffer, nuint capacity, nuint* length)
    {
        try
        {
            var native = GetPlugin(plugin);
            WriteText(native.OpenRequest ?? "", buffer, capacity, length);
            native.ClearOpenRequest();

            return Ok;
        }
        catch (Exception ex)
        {
            return Fail(ex.GetBaseException().Message);
        }
    }

    private static int WithPlugin(IntPtr plugin, Action<NativePlugin> call)
    {
        try
        {
            call(GetPlugin(plugin));

            return Ok;
        }
        catch (Exception ex)
        {
            return Fail(ex.GetBaseException().Message);
        }
    }

    private static NativePlugin GetPlugin(IntPtr plugin)
        => s_plugins.TryGetValue(plugin, out var native)
            ? native
            : throw new ObjectDisposedException(nameof(plugin), "The plugin is NULL or was destroyed.");
}
