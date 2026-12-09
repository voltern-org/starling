// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json;
using Starling.Mcp;
using Starling.Mcp.Browser;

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

    // The calls below run on any thread, so their failures set only this thread's error and leave the session's.
    [UnmanagedCallersOnly(EntryPoint = "starling_mcp_set_token")]
    public static int McpSetToken(IntPtr session, byte* token)
    {
        try
        {
            if (Marshal.PtrToStringUTF8((IntPtr)token) is not { Length: > 0 } text)
            {
                return Fail("token is NULL or empty. Call starling_mcp_set_anonymous to serve any client.");
            }

            Get(session).RunningMcp.SetAccess(new McpClientAccess.Bearer(text));
            return Ok;
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_mcp_set_anonymous")]
    public static int McpSetAnonymous(IntPtr session)
    {
        try
        {
            Get(session).RunningMcp.SetAccess(McpClientAccess.Anonymous.Instance);
            return Ok;
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_mcp_status")]
    public static int McpStatus(IntPtr session, byte* buffer, nuint capacity, nuint* length)
    {
        try
        {
            return WriteJson(StatusJson(Get(session).RunningMcp.GetStatus()), buffer, capacity, length);
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    private static ArrayBufferWriter<byte> StatusJson(McpServerStatus status)
    {
        var output = new ArrayBufferWriter<byte>(4096);
        using var json = new Utf8JsonWriter(output);
        json.WriteStartObject();
        json.WriteString("protocolVersion", StarlingMcpServer.ProtocolVersion);
        json.WriteNumber("refused", status.Refused);
        json.WriteStartArray("clients");
        foreach (var client in status.Clients)
        {
            json.WriteStartObject();
            json.WriteString("name", client.Name);
            json.WriteString("version", client.Version);
            json.WriteNumber("calls", client.Calls);
            json.WriteNumber("lastSeen", client.LastSeen.ToUnixTimeMilliseconds());
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteStartArray("activity");
        foreach (var entry in status.Activity)
        {
            json.WriteStartObject();
            json.WriteNumber("time", entry.Time.ToUnixTimeMilliseconds());
            switch (entry)
            {
                case McpActivityEntry.ToolCall call:
                    json.WriteString("kind", "call");
                    json.WriteString("client", call.Client);
                    json.WriteString("tool", call.Tool);
                    json.WriteString("summary", call.Summary);
                    json.WriteBoolean("failed", call.Failed);
                    json.WriteNumber("ms", (long)call.Duration.TotalMilliseconds);
                    break;
                case McpActivityEntry.Refusal refusal:
                    json.WriteString("kind", "refusal");
                    json.WriteString("userAgent", refusal.UserAgent);
                    json.WriteString("reason", refusal.Reason switch
                    {
                        McpRefusalReason.NoToken => "noToken",
                        McpRefusalReason.WrongToken => "wrongToken",
                        _ => null,
                    });
                    json.WriteNumber("count", refusal.Count);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown activity entry {entry.GetType().Name}.");
            }

            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteEndObject();
        json.Flush();
        return output;
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_mcp_tools")]
    public static int McpTools(byte* buffer, nuint capacity, nuint* length)
    {
        try
        {
            var output = new ArrayBufferWriter<byte>(1024);
            using (var json = new Utf8JsonWriter(output))
            {
                json.WriteStartArray();
                foreach (var group in BrowserTools.Groups)
                {
                    json.WriteStartObject();
                    json.WriteString("group", group.Name);
                    json.WriteStartArray("names");
                    foreach (var name in group.Tools)
                    {
                        json.WriteStringValue(name);
                    }

                    json.WriteEndArray();
                    json.WriteEndObject();
                }

                json.WriteEndArray();
            }

            return WriteJson(output, buffer, capacity, length);
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    private static int WriteJson(ArrayBufferWriter<byte> json, byte* buffer, nuint capacity, nuint* length)
    {
        *length = (nuint)json.WrittenCount;
        if ((nuint)json.WrittenCount >= capacity)
        {
            return Fail($"Buffer holds {capacity} bytes; the JSON needs {json.WrittenCount + 1} with its NUL.");
        }

        json.WrittenSpan.CopyTo(new Span<byte>(buffer, json.WrittenCount));
        buffer[json.WrittenCount] = 0;
        return Ok;
    }
}
