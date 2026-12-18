// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Cssom;
using Starling.Dom.Svg;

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
        return Read(data, segments, normalizeClose: false) ? segments : null;
    }

    internal static CssPathShape? TryParseSvgFunction(IReadOnlyList<CssValue> arguments)
    {
        if (arguments is not [var argument])
        {
            return null;
        }

        var value = argument is CssValueList { Values: [var single] } ? single : argument;
        var segments = new List<CssPathSegment>();
        return value is CssString data && Read(data.Value, segments, normalizeClose: true)
            ? new CssPathShape(CssFillRule.Nonzero, segments) : null;
    }

    internal static CssValue ParseSvg(string data)
    {
        // SVG 2 §9.5.4 retains complete segments before the first error.
        var segments = new List<CssPathSegment>();
        Read(data, segments, normalizeClose: true);
        return segments.Count == 0 ? new CssKeyword("none") : new CssPathShape(CssFillRule.Nonzero, segments);
    }

    private static bool Read(string data, List<CssPathSegment> segments, bool normalizeClose)
    {
        var i = SvgValueParser.SkipWhitespace(data, 0);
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
                segments.Add(new CssPathSegment(normalizeClose ? 'Z' : command, []));
                i = SvgValueParser.SkipWhitespace(data, i);
                continue;
            }

            var first = true;
            while (true)
            {
                var comma = SkipSeparator(data, ref i, allowComma: !first);

                if (i >= data.Length || !StartsNumber(data[i]))
                {
                    if (first || comma)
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
                        SkipSeparator(data, ref i, allowComma: true);
                    }

                    var isFlag = command is 'A' or 'a' && a is 3 or 4;
                    if (!(isFlag ? TryReadFlag(data, ref i, out args[a]) : SvgValueParser.TryReadNumber(data, ref i, out args[a]))
                        || !float.IsFinite((float)args[a]))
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

    private static bool SkipSeparator(string s, ref int i, bool allowComma)
    {
        i = SvgValueParser.SkipWhitespace(s, i);
        if (allowComma && i < s.Length && s[i] == ',')
        {
            i = SvgValueParser.SkipWhitespace(s, i + 1);
            return true;
        }

        return false;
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
}
