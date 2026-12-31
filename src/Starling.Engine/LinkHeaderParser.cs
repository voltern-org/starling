// SPDX-License-Identifier: Apache-2.0
#if STARLING_BLOOD_ENGINE
using Starling.Codecs;
#endif

namespace Starling.Engine;

// RFC 8288 Appendix B. Each target or parameter takes four offsets, in
// name-start, name-end, value-start, value-end order. A target has no name.
internal static class LinkHeaderParser
{
    internal static int Parse(ReadOnlySpan<char> input, Span<int> parts)
    {
#if STARLING_BLOOD_ENGINE
        if (BloodNative.LinkHeader(input, parts) is { } used)
        {
            return used;
        }
#endif
        int i = 0, count = 0;
        SkipWhitespace(input, ref i);
        while (i < input.Length && input[i] == '<')
        {
            var previous = count;
            var target = ++i;
            var end = input[target..].IndexOf('>');
            if (end < 0)
            {
                return previous;
            }
            i += end;
            parts[count++] = -1;
            parts[count++] = -1;
            parts[count++] = target;
            parts[count++] = i++;
            SkipWhitespace(input, ref i);
            while (i < input.Length && input[i] == ';')
            {
                i++;
                SkipWhitespace(input, ref i);
                var name = i;
                while (i < input.Length && input[i] is not (' ' or '\t' or '=' or ';' or ','))
                {
                    i++;
                }
                var nameEnd = i;
                SkipWhitespace(input, ref i);
                var start = i;
                var stop = i;
                if (i < input.Length && input[i] == '=')
                {
                    i++;
                    SkipWhitespace(input, ref i);
                    start = i;
                    if (i < input.Length && input[i] == '"')
                    {
                        if (!ReadQuoted(input, ref i))
                        {
                            return previous;
                        }
                        stop = i;
                        SkipWhitespace(input, ref i);
                    }
                    else
                    {
                        var length = input[start..].IndexOfAny(';', ',');
                        i = length < 0 ? input.Length : start + length;
                        stop = i;
                        while (stop > start && input[stop - 1] is ' ' or '\t')
                        {
                            stop--;
                        }
                    }
                }
                if (nameEnd > name)
                {
                    parts[count++] = name;
                    parts[count++] = nameEnd;
                    parts[count++] = start;
                    parts[count++] = stop;
                }
            }
            if (i == input.Length)
            {
                break;
            }
            if (input[i++] != ',')
            {
                return previous;
            }
            SkipWhitespace(input, ref i);
        }
        return count;
    }

    private static void SkipWhitespace(ReadOnlySpan<char> input, ref int i)
    {
        while (i < input.Length && input[i] is ' ' or '\t')
        {
            i++;
        }
    }

    private static bool ReadQuoted(ReadOnlySpan<char> input, ref int i)
    {
        i++;
        while (i < input.Length)
        {
            var c = input[i++];
            if (c == '"')
            {
                return true;
            }
            if (c == '\\' && i < input.Length)
            {
                i++;
            }
        }
        return false;
    }
}
