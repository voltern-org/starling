// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;

namespace Starling.Native;

public static unsafe partial class NativeExports
{
    // .NET does TLS, certificate checks and hashing on Android through Java classes, and it finds them
    // through the Java VM. Android passes the VM here when System.loadLibrary loads this library.
    [UnmanagedCallersOnly(EntryPoint = "JNI_OnLoad")]
    public static int JniOnLoad(void* vm, void* reserved) => InitCryptoOnLoad(vm, reserved);

    [LibraryImport("libSystem.Security.Cryptography.Native.Android", EntryPoint = "AndroidCryptoNative_InitLibraryOnLoad")]
    private static partial int InitCryptoOnLoad(void* vm, void* reserved);
}
