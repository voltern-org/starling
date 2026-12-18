// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Css.Cssom;

namespace Starling.Css.Values;

/// <summary>
/// One command of SVG path data with its numeric arguments, as <c>path()</c>
/// holds it (SVG 2 §9.3). Repeated argument groups are split into separate
/// segments, so <c>M 0 0 10 10</c> becomes <c>M 0 0</c> and <c>L 10 10</c>.
/// </summary>
public sealed record CssPathSegment(char Command, IReadOnlyList<double> Arguments);

/// <summary>Parses and serialises the SVG path data string of <c>path()</c>.</summary>
public static class CssPathData
{
    /// <summary>
    /// Parses <paramref name="data"/>, or returns null when it is not valid
    /// path data. An empty or blank string is valid and has no segments.
    /// </summary>
    public static IReadOnlyList<CssPathSegment>? TryParse(string data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var segments = new List<CssPathSegment>();
        return Read(data, segments) ? segments : null;
    }

    internal static CssValue ParseSvg(string data)
    {
        // SVG 2 §9.5.4 retains complete segments before the first error.
        var segments = new List<CssPathSegment>();
        Read(data, segments);
        return segments.Count == 0 ? new CssKeyword("none") : new CssPathShape(CssFillRule.Nonzero, segments);
    }

    private static bool Read(string data, List<CssPathSegment> segments)
    {
        var i = 0;
        SkipSeparators(data, ref i, allowComma: false);
        if (i >= data.Length)
        {
            return true;
        }

        if (data[i] is not ('M' or 'm'))
        {
            return false;
        }

        while (i < data.Length)
        {
            var command = data[i++];
            var count = ArgumentCount(command);
            if (count < 0)
            {
                return false;
            }

            if (count == 0)
            {
                segments.Add(new CssPathSegment('Z', []));
                SkipSeparators(data, ref i, allowComma: false);
                continue;
            }

            var first = true;
            while (true)
            {
                SkipSeparators(data, ref i, allowComma: !first);
                if (i >= data.Length || !StartsNumber(data[i]))
                {
                    if (first)
                    {
                        return false;
                    }

                    break;
                }

                var args = new double[count];
                for (var a = 0; a < count; a++)
                {
                    if (a > 0)
                    {
                        SkipSeparators(data, ref i, allowComma: true);
                    }

                    var isFlag = command is 'A' or 'a' && a is 3 or 4;
                    if (!(isFlag ? TryReadFlag(data, ref i, out args[a]) : TryReadNumber(data, ref i, out args[a])))
                    {
                        return false;
                    }
                }

                // Coordinate pairs after a moveto are implicit linetos.
                var segmentCommand = first ? command : command switch
                {
                    'M' => 'L',
                    'm' => 'l',
                    _ => command,
                };
                segments.Add(new CssPathSegment(segmentCommand, args));
                first = false;
            }
        }

        return true;
    }

    internal static CssPathShape Absolute(CssPathShape path)
    {
        var segments = path.Segments;
        CssPathSegment[]? result = null;
        double x = 0, y = 0, startX = 0, startY = 0;
        for (var i = 0; i < segments.Count; i++)
        {
            var command = segments[i].Command;
            var args = segments[i].Arguments;
            if (char.IsAsciiLetterLower(command))
            {
                result ??= [.. segments];
                command = char.ToUpperInvariant(command);
                var absolute = args.ToArray();
                if (command is 'H' or 'V')
                {
                    absolute[0] += command == 'H' ? x : y;
                }
                else
                {
                    // Only the endpoint of an arc is relative.
                    for (var j = command == 'A' ? 5 : 0; j < absolute.Length; j += 2)
                    {
                        absolute[j] += x;
                        absolute[j + 1] += y;
                    }
                }

                args = absolute;
                result[i] = new CssPathSegment(command, args);
            }

            (x, y) = command switch
            {
                'Z' => (startX, startY),
                'H' => (args[0], y),
                'V' => (x, args[0]),
                _ => (args[^2], args[^1]),
            };
            if (command == 'M')
            {
                (startX, startY) = (x, y);
            }
        }

        return result is null ? path : path with { Segments = result };
    }

    /// <summary>Serialises <paramref name="segments"/> with one space between every token.</summary>
    public static string Serialize(IReadOnlyList<CssPathSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var text = new StringBuilder();
        foreach (var segment in segments)
        {
            if (text.Length > 0)
            {
                text.Append(' ');
            }

            text.Append(segment.Command);
            foreach (var arg in segment.Arguments)
            {
                text.Append(' ').Append(CssValueSerializer.SerializeNumber(arg));
            }
        }

        return text.ToString();
    }

    private static int ArgumentCount(char command) => command switch
    {
        'M' or 'm' or 'L' or 'l' or 'T' or 't' => 2,
        'H' or 'h' or 'V' or 'v' => 1,
        'C' or 'c' => 6,
        'S' or 's' or 'Q' or 'q' => 4,
        'A' or 'a' => 7,
        'Z' or 'z' => 0,
        _ => -1,
    };

    private static bool StartsNumber(char c) => c is (>= '0' and <= '9') or '-' or '+' or '.';

    private static void SkipSeparators(string s, ref int i, bool allowComma)
    {
        while (i < s.Length && (char.IsWhiteSpace(s[i]) || (allowComma && s[i] == ',')))
        {
            if (s[i] == ',')
            {
                allowComma = false;
            }

            i++;
        }
    }

    private static bool TryReadFlag(string s, ref int i, out double value)
    {
        value = 0;
        if (i >= s.Length || s[i] is not ('0' or '1'))
        {
            return false;
        }

        value = s[i++] - '0';
        return true;
    }

    private static bool TryReadNumber(string s, ref int i, out double value)
    {
        var start = i;
        if (i < s.Length && s[i] is '+' or '-')
        {
            i++;
        }

        var digits = 0;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
        {
            i++;
            digits++;
        }

        if (i < s.Length && s[i] == '.')
        {
            i++;
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                i++;
                digits++;
            }
        }

        if (digits == 0)
        {
            value = 0;
            return false;
        }

        if (i < s.Length && s[i] is 'e' or 'E')
        {
            var mark = i++;
            if (i < s.Length && s[i] is '+' or '-')
            {
                i++;
            }

            var exponentDigits = 0;
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                i++;
                exponentDigits++;
            }

            if (exponentDigits == 0)
            {
                i = mark;
            }
        }

        return double.TryParse(s.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }
}
