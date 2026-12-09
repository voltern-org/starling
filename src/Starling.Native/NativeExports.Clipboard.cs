// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;

namespace Starling.Native;

public static unsafe partial class NativeExports
{
    private const int NoClipboardText = 0;
    private const int HasClipboardText = 1;

    [UnmanagedCallersOnly(EntryPoint = "starling_clipboard_change_count")]
    public static int ClipboardChangeCount(IntPtr session, long* count)
    {
        if (count is null)
        {
            return Fail(session, "count is NULL.");
        }

        try
        {
            *count = Get(session).Page.Clipboard.ChangeCount;
            return Ok;
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_clipboard_text")]
    public static int ClipboardText(IntPtr session, byte* buffer, nuint capacity, nuint* length)
    {
        try
        {
            var text = Get(session).Page.Clipboard.ReadText();
            if (text is null)
            {
                *length = 0;
                return NoClipboardText;
            }

            WriteText(text, buffer, capacity, length);
            return HasClipboardText;
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_set_clipboard_text")]
    public static int SetClipboardText(IntPtr session, byte* text)
    {
        try
        {
            var clipboard = Get(session).Page.Clipboard;
            if (Marshal.PtrToStringUTF8((IntPtr)text) is { } value)
            {
                clipboard.WriteText(value);
            }
            else
            {
                clipboard.Write([]);
            }

            return Ok;
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }
}
