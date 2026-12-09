// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Mcp;

namespace Starling.Native;

public static unsafe partial class NativeExports
{
    [UnmanagedCallersOnly(EntryPoint = "starling_mcp_start")]
    public static int McpStart(IntPtr session, byte* url, byte* token)
    {
        try
        {
            if (Marshal.PtrToStringUTF8((IntPtr)token) is not { Length: > 0 } text)
            {
                return Fail(session, "token is NULL or empty. Call starling_mcp_start_anonymous to serve any client.");
            }

            return StartMcp(session, url, new McpClientAccess.Bearer(text));
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_mcp_start_anonymous")]
    public static int McpStartAnonymous(IntPtr session, byte* url)
    {
        try
        {
            return StartMcp(session, url, McpClientAccess.Anonymous.Instance);
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }

    private static int StartMcp(IntPtr session, byte* url, McpClientAccess access)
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

        Get(session).StartMcp(endpoint, access);
        return Ok;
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
