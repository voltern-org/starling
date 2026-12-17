// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text.Json;
using Names = Starling.Common.Encoding.WhatwgEncodingLabels.Canonical;

namespace Starling.Common.Encoding;

/// <summary>WHATWG Encoding §§5, 9–13. The platform code pages use different indexes and best-fit mappings.</summary>
public static class WhatwgEncoder
{
    public static string OutputEncoding(string encodingName) => WhatwgEncodingLabels.TryGetCanonicalName(encodingName) switch
    {
        null or Names.Utf16Le or Names.Utf16Be or Names.Replacement => Names.Utf8,
        var name => name,
    };

    /// <summary>Unencodable scalars become decimal character references for HTML form submission.</summary>
    public static byte[] Encode(string input, string encodingName) => Encode(input, encodingName, query: false);

    /// <summary>URL §1.3 escapes the delimiters of encoder errors even when the query set would preserve them.</summary>
    public static byte[] EncodeQuery(string input, string encodingName) => Encode(input, encodingName, query: true);

    private static byte[] Encode(string input, string encodingName, bool query)
    {
        var name = OutputEncoding(encodingName);
        if (name == Names.Utf8)
        {
            return System.Text.Encoding.UTF8.GetBytes(input);
        }

        var index = Indexes.For(name);
        var bytes = new List<byte>(input.Length);
        var state = JapaneseState.Ascii;
        foreach (var rune in input.EnumerateRunes())
        {
            int cp = rune.Value;
            if (name == Names.Iso2022Jp)
            {
                if (cp is 14 or 15 or 27)
                {
                    cp = 0xFFFD;
                }
                else if (cp is >= 0xFF61 and <= 0xFF9F)
                {
                    cp = Indexes.Katakana(cp - 0xFF61);
                }

                if (cp is 0xA5 or 0x203E)
                {
                    Shift(bytes, ref state, JapaneseState.Roman);
                }
                else if (cp < 128 && (state != JapaneseState.Roman || cp is 0x5C or 0x7E))
                {
                    Shift(bytes, ref state, JapaneseState.Ascii);
                }
            }

            if (cp < 128 || (name == Names.ShiftJis && cp == 128))
            {
                bytes.Add((byte)cp);
                continue;
            }

            if (name is Names.EucJp or Names.ShiftJis or Names.Iso2022Jp)
            {
                if (cp is 0xA5 or 0x203E)
                {
                    bytes.Add(cp == 0xA5 ? (byte)0x5C : (byte)0x7E);
                    continue;
                }

                if (cp is >= 0xFF61 and <= 0xFF9F)
                {
                    if (name == Names.EucJp)
                    {
                        bytes.Add(0x8E);
                    }

                    bytes.Add((byte)(cp - 0xFF61 + 0xA1));
                    continue;
                }

                if (cp == 0x2212)
                {
                    cp = 0xFF0D;
                }
            }

            if (name == Names.Gbk && cp == 0x20AC)
            {
                bytes.Add(0x80);
            }
            else if (index.TryGetValue(cp, out int pointer))
            {
                if (name == Names.Iso2022Jp)
                {
                    Shift(bytes, ref state, JapaneseState.Jis0208);
                }

                AppendPointer(bytes, name, pointer);
            }
            else if (name == Names.Gb18030 && cp != 0xE5E5)
            {
                int range = Indexes.RangePointer(cp);
                bytes.Add((byte)(range / 12600 + 0x81));
                bytes.Add((byte)(range / 1260 % 10 + 0x30));
                bytes.Add((byte)(range / 10 % 126 + 0x81));
                bytes.Add((byte)(range % 10 + 0x30));
            }
            else
            {
                if (state == JapaneseState.Jis0208)
                {
                    Shift(bytes, ref state, JapaneseState.Ascii);
                }

                bytes.AddRange(query ? "%26%23"u8 : "&#"u8);
                bytes.AddRange(System.Text.Encoding.ASCII.GetBytes(cp.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                bytes.AddRange(query ? "%3B"u8 : ";"u8);
            }
        }

        Shift(bytes, ref state, JapaneseState.Ascii);
        return bytes.ToArray();
    }

    private enum JapaneseState { Ascii, Roman, Jis0208 }

    private static void Shift(List<byte> bytes, ref JapaneseState state, JapaneseState next)
    {
        if (state == next)
        {
            return;
        }

        state = next;
        bytes.Add(0x1B);
        bytes.Add(next == JapaneseState.Jis0208 ? (byte)'$' : (byte)'(');
        bytes.Add(next == JapaneseState.Roman ? (byte)'J' : (byte)'B');
    }

    private static void AppendPointer(List<byte> bytes, string name, int p)
    {
        switch (name)
        {
            case Names.ShiftJis:
                bytes.Add((byte)(p / 188 + (p / 188 < 31 ? 0x81 : 0xC1)));
                bytes.Add((byte)(p % 188 + (p % 188 < 63 ? 0x40 : 0x41)));
                break;
            case Names.Iso2022Jp:
            case Names.EucJp:
                var offset = name == Names.EucJp ? 0xA1 : 0x21;
                bytes.Add((byte)(p / 94 + offset));
                bytes.Add((byte)(p % 94 + offset));
                break;
            case Names.Big5:
                bytes.Add((byte)(p / 157 + 0x81));
                bytes.Add((byte)(p % 157 + (p % 157 < 63 ? 0x40 : 0x62)));
                break;
            case Names.Gbk:
            case Names.Gb18030:
            case Names.EucKr:
                bytes.Add((byte)(p / 190 + 0x81));
                bytes.Add((byte)(p % 190 + (name != Names.EucKr && p % 190 < 63 ? 0x40 : 0x41)));
                break;
            default:
                bytes.Add((byte)(p + 128));
                break;
        }
    }

    private static class Indexes
    {
        private static readonly ConcurrentDictionary<string, FrozenDictionary<int, int>> Reverse = new(StringComparer.Ordinal);

        public static int Katakana(int pointer) => EncodingIndexes.Get("iso-2022-jp-katakana")[pointer].GetInt32();

        public static int RangePointer(int cp)
        {
            if (cp == 0xE7C7)
            {
                return 7457;
            }

            int offset = 0;
            foreach (var range in EncodingIndexes.Get("gb18030-ranges").EnumerateArray())
            {
                int start = range[1].GetInt32();
                if (start > cp)
                {
                    break;
                }

                offset = range[0].GetInt32() - start;
            }

            return cp + offset;
        }

        public static FrozenDictionary<int, int> For(string name) => Reverse.GetOrAdd(name switch
        {
            Names.Iso2022Jp => Names.EucJp,
            Names.Gbk => Names.Gb18030,
            Names.Iso88598I => Names.Iso88598,
            _ => name,
        }, Build);

        private static FrozenDictionary<int, int> Build(string name)
        {
            string key = name is Names.ShiftJis or Names.EucJp ? "jis0208" : name.ToLowerInvariant();
            var index = new Dictionary<int, int>();
            int pointer = -1;
            foreach (var entry in EncodingIndexes.Get(key).EnumerateArray())
            {
                pointer++;
                if (entry.ValueKind == JsonValueKind.Null || (name == Names.ShiftJis && pointer is >= 8272 and <= 8835)
                    || (name == Names.Big5 && pointer < 32 * 157))
                {
                    continue;
                }

                int cp = entry.GetInt32();
                if (name == Names.Big5 && cp is 0x2550 or 0x255E or 0x2561 or 0x256A or 0x5341 or 0x5345)
                {
                    index[cp] = pointer;
                }
                else
                {
                    index.TryAdd(cp, pointer);
                }
            }

            if (name == Names.Gb18030)
            {
                // Encoding §10.2.2 preserves these asymmetric GB18030-2005 mappings.
                ReadOnlySpan<int> legacy = [0xE78D, 0xE78E, 0xE78F, 0xE790, 0xE791, 0xE792, 0xE793, 0xE794, 0xE795, 0xE796,
                    0xE81E, 0xE826, 0xE82B, 0xE82C, 0xE832, 0xE843, 0xE854, 0xE864];
                ReadOnlySpan<int> pairs = [0xA6D9, 0xA6DA, 0xA6DB, 0xA6DC, 0xA6DD, 0xA6DE, 0xA6DF, 0xA6EC, 0xA6ED, 0xA6F3,
                    0xFE59, 0xFE61, 0xFE66, 0xFE67, 0xFE6D, 0xFE7E, 0xFE90, 0xFEA0];
                for (int i = 0; i < legacy.Length; i++)
                {
                    int trail = pairs[i] & 255;
                    index[legacy[i]] = ((pairs[i] >> 8) - 0x81) * 190 + trail - (trail < 0x7F ? 0x40 : 0x41);
                }
            }

            return index.ToFrozenDictionary();
        }
    }
}
