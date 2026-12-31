// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Text;

namespace Starling.Dom.Events;

/// <summary>The physical key a <c>key</c> value comes from on a US keyboard layout, as [UI Events]
/// <c>code</c>, the legacy <c>keyCode</c> and <c>location</c> report it.</summary>
/// <param name="Code">The <c>code</c> value, or empty when no US key produces the key value.</param>
/// <param name="KeyCode">The layout-independent virtual key code of <c>keydown</c> and <c>keyup</c>, or 0.</param>
/// <param name="Location">0 standard, 1 left, 2 right, 3 numpad.</param>
/// <param name="Shifted">True when the US layout needs Shift to produce the key value.</param>
public readonly record struct PhysicalKey(string Code, int KeyCode, int Location, bool Shifted);

/// <summary>Builds the keyboard events a user agent dispatches for a key value.</summary>
public static class KeyboardKeys
{
    private static readonly FrozenDictionary<string, PhysicalKey> NamedKeys = new Dictionary<string, PhysicalKey>
    {
        ["Enter"] = new("Enter", 13, 0, false),
        ["Tab"] = new("Tab", 9, 0, false),
        ["Backspace"] = new("Backspace", 8, 0, false),
        ["Delete"] = new("Delete", 46, 0, false),
        ["Escape"] = new("Escape", 27, 0, false),
        ["Insert"] = new("Insert", 45, 0, false),
        ["Home"] = new("Home", 36, 0, false),
        ["End"] = new("End", 35, 0, false),
        ["PageUp"] = new("PageUp", 33, 0, false),
        ["PageDown"] = new("PageDown", 34, 0, false),
        ["ArrowLeft"] = new("ArrowLeft", 37, 0, false),
        ["ArrowUp"] = new("ArrowUp", 38, 0, false),
        ["ArrowRight"] = new("ArrowRight", 39, 0, false),
        ["ArrowDown"] = new("ArrowDown", 40, 0, false),
        ["Shift"] = new("ShiftLeft", 16, 1, false),
        ["Control"] = new("ControlLeft", 17, 1, false),
        ["Alt"] = new("AltLeft", 18, 1, false),
        ["Meta"] = new("MetaLeft", 91, 1, false),
        ["CapsLock"] = new("CapsLock", 20, 0, false),
        ["ContextMenu"] = new("ContextMenu", 93, 0, false),
        ["Pause"] = new("Pause", 19, 0, false),
        ["PrintScreen"] = new("PrintScreen", 44, 0, false),
        ["ScrollLock"] = new("ScrollLock", 145, 0, false),
        ["NumLock"] = new("NumLock", 144, 0, false),
        ["F1"] = new("F1", 112, 0, false),
        ["F2"] = new("F2", 113, 0, false),
        ["F3"] = new("F3", 114, 0, false),
        ["F4"] = new("F4", 115, 0, false),
        ["F5"] = new("F5", 116, 0, false),
        ["F6"] = new("F6", 117, 0, false),
        ["F7"] = new("F7", 118, 0, false),
        ["F8"] = new("F8", 119, 0, false),
        ["F9"] = new("F9", 120, 0, false),
        ["F10"] = new("F10", 121, 0, false),
        ["F11"] = new("F11", 122, 0, false),
        ["F12"] = new("F12", 123, 0, false),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // US layout punctuation: unshifted character, shifted character, code, and the Windows virtual key code that
    // Chrome and Firefox both report.
    private static readonly (char Plain, char Shifted, string Code, int KeyCode)[] Punctuation =
    [
        (';', ':', "Semicolon", 186),
        ('=', '+', "Equal", 187),
        (',', '<', "Comma", 188),
        ('-', '_', "Minus", 189),
        ('.', '>', "Period", 190),
        ('/', '?', "Slash", 191),
        ('`', '~', "Backquote", 192),
        ('[', '{', "BracketLeft", 219),
        ('\\', '|', "Backslash", 220),
        (']', '}', "BracketRight", 221),
        ('\'', '"', "Quote", 222),
    ];

    private static readonly PhysicalKey Unmapped = new(string.Empty, 0, 0, false);

    private const string ShiftedDigits = ")!@#$%^&*(";

    private static readonly string[] DigitCodes =
        ["Digit0", "Digit1", "Digit2", "Digit3", "Digit4", "Digit5", "Digit6", "Digit7", "Digit8", "Digit9"];

    private static readonly string[] LetterCodes = Enumerable.Range('A', 26).Select(static c => "Key" + (char)c).ToArray();

    /// <summary>The US-layout key for <paramref name="key"/>. A key value no US key produces, such as <c>é</c>,
    /// has an empty code and key code 0.</summary>
    public static PhysicalKey Physical(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (NamedKeys.TryGetValue(key, out var named))
        {
            return named;
        }

        if (key.Length != 1)
        {
            return Unmapped;
        }

        var c = key[0];
        switch (c)
        {
            case >= 'a' and <= 'z':
                return new(LetterCodes[c - 'a'], char.ToUpperInvariant(c), 0, false);
            case >= 'A' and <= 'Z':
                return new(LetterCodes[c - 'A'], c, 0, true);
            case >= '0' and <= '9':
                return new(DigitCodes[c - '0'], c, 0, false);
            case ' ':
                return new("Space", 32, 0, false);
        }

        var digit = ShiftedDigits.IndexOf(c);
        if (digit >= 0)
        {
            return new(DigitCodes[digit], '0' + digit, 0, true);
        }

        foreach (var (plain, shifted, code, keyCode) in Punctuation)
        {
            if (c == plain || c == shifted)
            {
                return new(code, keyCode, 0, c == shifted);
            }
        }

        return Unmapped;
    }

    /// <summary>True for a key value that produces a character: one Unicode scalar value.</summary>
    public static bool IsCharacter(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Rune.DecodeFromUtf16(key, out var rune, out var consumed) == System.Buffers.OperationStatus.Done
            && consumed == key.Length && !Rune.IsControl(rune);
    }

    /// <summary>A trusted, bubbling, cancelable and composed <c>keydown</c>, <c>keypress</c> or <c>keyup</c> for
    /// <paramref name="key"/> with the [UI Events] legacy attributes filled in. A <c>keypress</c> carries the
    /// character code in <c>keyCode</c>, <c>charCode</c> and <c>which</c>, Enter's being 13. The other types carry
    /// the virtual key code in <c>keyCode</c> and <c>which</c> and a <c>charCode</c> of 0.</summary>
    public static KeyboardEvent Create(string type, string key, EventModifiers modifiers, EventTarget? view)
        => Create(type, key, modifiers, view, repeat: false);

    internal static KeyboardEvent Create(string type, string key, EventModifiers modifiers, EventTarget? view, bool repeat)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(key);
        var physical = Physical(key);
        var keyCode = physical.KeyCode;
        var charCode = 0;
        if (type == "keypress")
        {
            charCode = key == "Enter" ? 13 : Rune.GetRuneAt(key, 0).Value;
            keyCode = charCode;
        }

        return new KeyboardEvent(type, new EventInit(Bubbles: true, Cancelable: true, Composed: true))
        {
            Key = key,
            Code = physical.Code,
            Repeat = repeat,
            KeyCode = keyCode,
            CharCode = charCode,
            Which = keyCode,
            Location = physical.Location,
            Modifiers = modifiers,
            View = view,
            IsTrusted = true,
        };
    }
}
