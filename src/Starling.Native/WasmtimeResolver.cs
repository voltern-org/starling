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
    private static int s_registered;

    public static void Register()
    {
        if (!OperatingSystem.IsMacOS() || Interlocked.Exchange(ref s_registered, 1) != 0)
        {
            return;
        }

        var folder = OwnFolder();
        if (folder is null)
        {
            return;
        }

        var candidate = Path.Combine(folder, "libwasmtime.dylib");
        DllImportResolver resolver = (name, _, _) =>
            name == "wasmtime" && NativeLibrary.TryLoad(candidate, out var handle) ? handle : IntPtr.Zero;

        // Starling.Bindings calls libwasmtime directly as well as through Wasmtime.Dotnet.
        NativeLibrary.SetDllImportResolver(typeof(Wasmtime.Engine).Assembly, resolver);
        NativeLibrary.SetDllImportResolver(typeof(Starling.Bindings.WebAssemblyBinding).Assembly, resolver);
    }

    private static string? OwnFolder()
    {
        // Any code address inside this image identifies the image to dladdr.
        delegate* unmanaged<byte*> export = &NativeExports.LastError;
        DlInfo info;
        if (DlAddr(export, &info) == 0 || info.FileName == null)
        {
            return null;
        }

        return Path.GetDirectoryName(Marshal.PtrToStringUTF8((IntPtr)info.FileName));
    }

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "dladdr")]
    private static partial int DlAddr(void* address, DlInfo* info);

    [StructLayout(LayoutKind.Sequential)]
    private struct DlInfo
    {
        public byte* FileName;
        public void* FileBase;
        public byte* SymbolName;
        public void* SymbolAddress;
    }
}
