// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using System.Text;

namespace Starling.Native.Tests;

/// <summary>A plugin driven through the functions that <c>starling.h</c> declares.</summary>
internal sealed unsafe class PluginHandle : IDisposable
{
    private readonly IntPtr _plugin;

    private PluginHandle(IntPtr plugin) => _plugin = plugin;

    /// <summary>Loads a file from <c>testdata/wasm-plugins</c>.</summary>
    public static PluginHandle Load(string fileName, int width, int height)
        => Create(Path.Combine(AppContext.BaseDirectory, "wasm-plugins", fileName), width, height)
            ?? throw new InvalidOperationException(LastError());

    /// <summary>The plugin for the module at <paramref name="path"/>, or null when Starling does not load it.</summary>
    public static PluginHandle? Create(string path, int width, int height)
    {
        delegate* unmanaged<byte*, int, int, IntPtr> create = &NativeExports.PluginCreate;
        var text = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            var plugin = create((byte*)text, width, height);

            return plugin == IntPtr.Zero ? null : new PluginHandle(plugin);
        }
        finally
        {
            Marshal.FreeCoTaskMem(text);
        }
    }

    public static string LastError()
    {
        delegate* unmanaged<byte*> lastError = &NativeExports.LastError;

        return Marshal.PtrToStringUTF8((IntPtr)lastError()) ?? "";
    }

    public void SetDeviceScale(double scale)
    {
        delegate* unmanaged<IntPtr, double, int> setScale = &NativeExports.PluginSetDeviceScale;
        Check(setScale(_plugin, scale));
    }

    public void PointerDown(double x, double y)
    {
        delegate* unmanaged<IntPtr, double, double, int> pointerDown = &NativeExports.PluginPointerDown;
        Check(pointerDown(_plugin, x, y));
    }

    /// <summary>The address the plugin asked to open since the last call, or the empty string.</summary>
    public string TakeOpenRequest()
    {
        delegate* unmanaged<IntPtr, byte*, nuint, nuint*, int> take = &NativeExports.PluginTakeOpenRequest;
        var buffer = stackalloc byte[1024];
        nuint length;
        Check(take(_plugin, buffer, 1024, &length));

        return Encoding.UTF8.GetString(buffer, (int)length);
    }

    public Frame Render()
    {
        delegate* unmanaged<IntPtr, int*, int*, int> frameSize = &NativeExports.PluginFrameSize;
        delegate* unmanaged<IntPtr, byte*, nuint, int*, int*, int> render = &NativeExports.PluginRender;
        int width, height;
        Check(frameSize(_plugin, &width, &height));
        var rgba = new byte[width * height * 4];
        fixed (byte* buffer = rgba)
        {
            Check(render(_plugin, buffer, (nuint)rgba.Length, &width, &height));
        }

        return new Frame(width, height, rgba);
    }

    public void Dispose()
    {
        delegate* unmanaged<IntPtr, void> destroy = &NativeExports.PluginDestroy;
        destroy(_plugin);
    }

    private static void Check(int result)
    {
        if (result != 0)
        {
            throw new InvalidOperationException(LastError());
        }
    }
}

/// <summary>A rendered frame of straight RGBA8888, in device pixels.</summary>
internal sealed record Frame(int Width, int Height, byte[] Rgba)
{
    /// <summary>The pixel as <c>0xRRGGBBAA</c>.</summary>
    public uint Pixel(int x, int y)
    {
        var offset = ((y * Width) + x) * 4;

        return ((uint)Rgba[offset] << 24) | ((uint)Rgba[offset + 1] << 16) | ((uint)Rgba[offset + 2] << 8) | Rgba[offset + 3];
    }
}
