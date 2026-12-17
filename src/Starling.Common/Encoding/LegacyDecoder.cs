// SPDX-License-Identifier: Apache-2.0
using System.Text;
using System.Text.Json;
using Names = Starling.Common.Encoding.WhatwgEncodingLabels.Canonical;

namespace Starling.Common.Encoding;

/// <summary>Encoding §§11–13. Preserve a pending lead byte or escape sequence across network reads.</summary>
internal sealed class LegacyDecoder
{
    private enum Mode { Korean, Big5, ShiftJis, EucJp, Jis0212, Ascii, Roman, Katakana, Jis }

    private readonly JsonElement _index;
    private Mode _mode;
    private byte _lead;
    private byte _escape;
    private bool _shifted;

    private LegacyDecoder(Mode mode, string key)
    {
        _mode = mode;
        _index = EncodingIndexes.Get(key);
    }

    public static LegacyDecoder? Create(string name) => name switch
    {
        Names.EucKr => new(Mode.Korean, "euc-kr"),
        Names.Big5 => new(Mode.Big5, "big5"),
        Names.ShiftJis => new(Mode.ShiftJis, "jis0208"),
        Names.EucJp => new(Mode.EucJp, "jis0208"),
        Names.Iso2022Jp => new(Mode.Ascii, "jis0208"),
        _ => null,
    };

    public string Read(ReadOnlySpan<byte> bytes, bool final)
    {
        var result = new StringBuilder(bytes.Length);
        if (_mode is Mode.Big5 or Mode.Korean or Mode.ShiftJis or Mode.EucJp or Mode.Jis0212)
        {
            foreach (byte b in bytes)
            {
                if (_lead != 0)
                {
                    var lead = _lead;
                    _lead = 0;
                    if (_mode == Mode.EucJp && lead == 0x8F && b is >= 0xA1 and <= 0xFE)
                    {
                        _mode = Mode.Jis0212;
                        _lead = b;
                        continue;
                    }

                    if (_mode == Mode.EucJp && lead == 0x8E && b is >= 0xA1 and <= 0xDF)
                    {
                        result.Append((char)(0xFF61 + b - 0xA1));
                        continue;
                    }

                    int pointer = _mode switch
                    {
                        Mode.EucJp or Mode.Jis0212 when lead >= 0xA1 && b is >= 0xA1 and <= 0xFE =>
                            (lead - 0xA1) * 94 + b - 0xA1,
                        Mode.ShiftJis when b is >= 0x40 and <= 0x7E or >= 0x80 and <= 0xFC =>
                            (lead - (lead < 0xA0 ? 0x81 : 0xC1)) * 188 + b - (b < 0x7F ? 0x40 : 0x41),
                        Mode.Korean when b is >= 0x41 and <= 0xFE => (lead - 0x81) * 190 + b - 0x41,
                        Mode.Big5 when b is >= 0x40 and <= 0x7E or >= 0xA1 and <= 0xFE =>
                            (lead - 0x81) * 157 + b - (b < 0x7F ? 0x40 : 0x62),
                        _ => -1,
                    };
                    if (!AppendEntry(result, pointer))
                    {
                        result.Append('�');
                        // ASCII after an invalid lead can be the start of markup.
                        if (b <= 0x7F)
                        {
                            result.Append((char)b);
                        }
                    }

                    if (_mode == Mode.Jis0212)
                    {
                        _mode = Mode.EucJp;
                    }
                }
                else if (b < 128 || (_mode == Mode.ShiftJis && b == 128))
                {
                    result.Append((char)b);
                }
                else if (_mode == Mode.ShiftJis && b is >= 0xA1 and <= 0xDF)
                {
                    result.Append((char)(0xFF61 + b - 0xA1));
                }
                else if (_mode switch
                {
                    Mode.ShiftJis => b is >= 0x81 and <= 0x9F or >= 0xE0 and <= 0xFC,
                    Mode.EucJp => b is 0x8E or 0x8F or >= 0xA1 and <= 0xFE,
                    _ => b is >= 0x81 and <= 0xFE,
                })
                {
                    _lead = b;
                }
                else
                {
                    result.Append('�');
                }
            }
        }
        else
        {
            foreach (byte b in bytes)
            {
                Japanese(result, b);
            }

            if (final && _escape != 0)
            {
                RecoverEscape(result);
            }
        }

        if (final && _lead != 0)
        {
            _lead = 0;
            result.Append('�');
        }

        return result.ToString();
    }

    private bool AppendEntry(StringBuilder result, int pointer)
    {
        if (_mode == Mode.Big5 && pointer is 1133 or 1135 or 1164 or 1166)
        {
            result.Append(pointer <= 1135 ? 'Ê' : 'ê').Append(pointer is 1133 or 1164 ? '\u0304' : '\u030C');
            return true;
        }

        if (_mode == Mode.ShiftJis && pointer is >= 8836 and <= 10715)
        {
            result.Append((char)(0xE000 + pointer - 8836));
            return true;
        }

        var index = _mode == Mode.Jis0212 ? EncodingIndexes.Get("jis0212") : _index;
        if (pointer < 0 || index[pointer] is not { ValueKind: JsonValueKind.Number } entry)
        {
            return false;
        }

        var cp = entry.GetInt32();
        if (cp <= char.MaxValue)
        {
            result.Append((char)cp);
        }
        else
        {
            result.Append(char.ConvertFromUtf32(cp));
        }

        return true;
    }

    private void Japanese(StringBuilder result, byte b)
    {
        if (_escape != 0)
        {
            if (_escape == 0x1B && b is 0x24 or 0x28)
            {
                _escape = b;
                return;
            }

            Mode? next = (_escape, b) switch
            {
                (0x28, 0x42) => Mode.Ascii,
                (0x28, 0x4A) => Mode.Roman,
                (0x28, 0x49) => Mode.Katakana,
                (0x24, 0x40 or 0x42) => Mode.Jis,
                _ => null,
            };
            if (next is { } mode)
            {
                _mode = mode;
                _escape = 0;
                if (_shifted)
                {
                    result.Append('�');
                }

                _shifted = true;
                return;
            }

            RecoverEscape(result);
        }

        if (b == 0x1B)
        {
            if (_lead != 0)
            {
                result.Append('�');
                _lead = 0;
            }

            _escape = b;
            return;
        }

        _shifted = false;
        if (_mode == Mode.Jis)
        {
            if (b is < 0x21 or > 0x7E)
            {
                result.Append('�');
                _lead = 0;
            }
            else if (_lead == 0)
            {
                _lead = b;
            }
            else
            {
                if (!AppendEntry(result, (_lead - 0x21) * 94 + b - 0x21))
                {
                    result.Append('�');
                }

                _lead = 0;
            }

            return;
        }

        result.Append(_mode switch
        {
            Mode.Roman when b == 0x5C => '¥',
            Mode.Roman when b == 0x7E => '‾',
            Mode.Katakana => b is >= 0x21 and <= 0x5F ? (char)(0xFF61 + b - 0x21) : '�',
            _ => b is 14 or 15 or > 127 ? '�' : (char)b,
        });
    }

    private void RecoverEscape(StringBuilder result)
    {
        result.Append('�');
        byte restored = _escape;
        _escape = 0;
        _shifted = false;
        if (restored != 0x1B)
        {
            Japanese(result, restored);
        }
    }
}
