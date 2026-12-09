// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;

namespace Starling.Native;

public static unsafe partial class NativeExports
{
    [UnmanagedCallersOnly(EntryPoint = "starling_mcp_start")]
    public static int McpStart(IntPtr session, byte* url)
    {
        try
        {
            var text = Marshal.PtrToStringUTF8((IntPtr)url);
            if (text is null)
            {
                return Fail(session, "url is NULL.");
            }

            if (!Uri.TryCreate(text, UriKind.Absolute, out var endpoint))
            {
                return Fail(session, $"'{text}' is not an absolute URL.");
            }

            Get(session).StartMcp(endpoint);
            return Ok;
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_mcp_stop")]
    public static int McpStop(IntPtr session)
    {
        try
        {
            Get(session).StopMcp();
            return Ok;
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }
}
