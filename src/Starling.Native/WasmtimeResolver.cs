// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;

namespace Starling.Native;

/// <summary>Loads libwasmtime from the folder that holds this shared library.</summary>
/// <remarks>
/// A NativeAOT shared library probes the host executable's folder, so without this
/// the host would have to ship libwasmtime beside itself rather than beside us.
/// </remarks>
internal static unsafe partial class WasmtimeResolver
{
    private const uint GetModuleHandleExFromAddress = 0x4;
    private const uint GetModuleHandleExUnchangedRefCount = 0x2;

    // The longest path Windows returns, in UTF-16 code units with the terminating NUL.
    private const int WindowsPathCapacity = 32768;

    private static int s_registered;

    public static void Register()
    {
        if (Interlocked.Exchange(ref s_registered, 1) != 0)
        {
            return;
        }

        var folder = Path.GetDirectoryName(OwnPath());
        if (string.IsNullOrEmpty(folder))
        {
            return;
        }

        var candidate = Path.Combine(folder, FileName());
        DllImportResolver resolver = (name, _, _) =>
            name == "wasmtime" && NativeLibrary.TryLoad(candidate, out var handle) ? handle : IntPtr.Zero;

        // Starling.Bindings calls libwasmtime directly as well as through Wasmtime.Dotnet.
        NativeLibrary.SetDllImportResolver(typeof(Wasmtime.Engine).Assembly, resolver);
        NativeLibrary.SetDllImportResolver(typeof(Starling.Bindings.WebAssemblyBinding).Assembly, resolver);
    }

    private static string FileName()
    {
        if (OperatingSystem.IsWindows())
        {
            return "wasmtime.dll";
        }

        return OperatingSystem.IsMacOS() ? "libwasmtime.dylib" : "libwasmtime.so";
    }

    private static string? OwnPath()
    {
        // Any code address inside this image identifies the image to the loader.
        delegate* unmanaged<byte*> export = &NativeExports.LastError;
        if (OperatingSystem.IsWindows())
        {
            return WindowsModulePath(export);
        }

        DlInfo info;
        var found = OperatingSystem.IsMacOS() ? DlAddrMac(export, &info) : DlAddrLinux(export, &info);
        return found == 0 || info.FileName == null ? null : Marshal.PtrToStringUTF8((IntPtr)info.FileName);
    }

    private static string? WindowsModulePath(void* address)
    {
        IntPtr module;
        if (GetModuleHandleEx(GetModuleHandleExFromAddress | GetModuleHandleExUnchangedRefCount, address, &module) == 0)
        {
            return null;
        }

        var path = new char[WindowsPathCapacity];
        fixed (char* buffer = path)
        {
            var length = GetModuleFileName(module, buffer, (uint)path.Length);
            return length == 0 || length >= path.Length ? null : new string(buffer, 0, (int)length);
        }
    }

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "dladdr")]
    private static partial int DlAddrMac(void* address, DlInfo* info);

    [LibraryImport("libc", EntryPoint = "dladdr")]
    private static partial int DlAddrLinux(void* address, DlInfo* info);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleExW")]
    private static partial int GetModuleHandleEx(uint flags, void* address, IntPtr* module);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleFileNameW")]
    private static partial uint GetModuleFileName(IntPtr module, char* fileName, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct DlInfo
    {
        public byte* FileName;
        public void* FileBase;
        public byte* SymbolName;
        public void* SymbolAddress;
    }
}
