// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Engine;

namespace Starling.Native;

public static unsafe partial class NativeExports
{
    // Matches the STARLING_MODIFIER_* bits in starling.h.
    private const uint ModifierShift = 1;
    private const uint ModifierControl = 2;
    private const uint ModifierAlt = 4;
    private const uint ModifierMeta = 8;
    private const uint ModifierMask = ModifierShift | ModifierControl | ModifierAlt | ModifierMeta;

    [UnmanagedCallersOnly(EntryPoint = "starling_press_key_with_modifiers")]
    public static int PressKeyWithModifiers(IntPtr session, byte* key, uint modifiers)
    {
        var value = Marshal.PtrToStringUTF8((IntPtr)key);
        if (value is null)
        {
            return Fail(session, "key is NULL.");
        }

        if (ReadModifiers(modifiers) is not { } held)
        {
            return FailModifiers(session, modifiers);
        }

        return Run(session, page => page.PressKeyAsync(value, held.Shift, held.Control, held.Alt, held.Meta));
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_pointer_down")]
    public static int PointerDown(IntPtr session, double x, double y, int button, uint modifiers)
    {
        if (ReadButton(button) is not { } mouse)
        {
            return FailButton(session, button);
        }

        if (ReadModifiers(modifiers) is not { } held)
        {
            return FailModifiers(session, modifiers);
        }

        return Run(session, page => page.MouseDownAsync(x, y, mouse, held.Shift, held.Control, held.Alt, held.Meta));
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_pointer_up")]
    public static int PointerUp(IntPtr session, double x, double y, int button, uint modifiers)
    {
        if (ReadButton(button) is not { } mouse)
        {
            return FailButton(session, button);
        }

        if (ReadModifiers(modifiers) is not { } held)
        {
            return FailModifiers(session, modifiers);
        }

        try
        {
            var result = Get(session).Page
                .MouseUpAsync(x, y, mouse, held.Shift, held.Control, held.Alt, held.Meta)
                .GetAwaiter().GetResult();
            return result.IsErr ? Fail(session, result.Error.Message) : Ok;
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }

    // The STARLING_CURSOR_* values in starling.h are the PageCursor values.
    [UnmanagedCallersOnly(EntryPoint = "starling_cursor")]
    public static int Cursor(IntPtr session, int* cursor)
    {
        if (cursor is null)
        {
            return Fail(session, "cursor is NULL.");
        }

        try
        {
            *cursor = (int)Get(session).Page.GetStateAsync().GetAwaiter().GetResult().Cursor;
            return Ok;
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }

    private static MouseButton? ReadButton(int button)
        => Enum.IsDefined((MouseButton)button) ? (MouseButton)button : null;

    private static Modifiers? ReadModifiers(uint bits)
        => (bits & ~ModifierMask) != 0
            ? null
            : new Modifiers((bits & ModifierShift) != 0, (bits & ModifierControl) != 0,
                (bits & ModifierAlt) != 0, (bits & ModifierMeta) != 0);

    private static int FailButton(IntPtr session, int button)
        => Fail(session, $"button {button} is not a STARLING_BUTTON_* value.");

    private static int FailModifiers(IntPtr session, uint bits)
        => Fail(session, $"modifiers 0x{bits:x} has bits outside STARLING_MODIFIER_*.");

    private readonly record struct Modifiers(bool Shift, bool Control, bool Alt, bool Meta);
}
