// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;

namespace Starling.Dom.Media;

/// <summary>W3C WebVTT §6.1 WebVTT parser algorithm for cues. Regions, style blocks and comments are skipped.</summary>
public static class WebVttParser
{
    /// <summary>Decodes <paramref name="bytes"/> as UTF-8 and parses its cues, in file order. Returns null when the
    /// file lacks the <c>WEBVTT</c> signature, which fails the load.</summary>
    public static List<VttCue>? Parse(ReadOnlySpan<byte> bytes)
    {
        // §6.1 decodes with UTF-8 decode, which strips a byte order mark and replaces invalid bytes.
        var text = Encoding.UTF8.GetString(bytes.StartsWith("\xEF\xBB\xBF"u8) ? bytes[3..] : bytes);
        return Parse(text);
    }

    /// <summary>Parses decoded WebVTT text. Returns null without the <c>WEBVTT</c> signature.</summary>
    public static List<VttCue>? Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text.Replace('\0', '\uFFFD').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var first = lines[0];
        if (!first.StartsWith("WEBVTT", StringComparison.Ordinal) || (first.Length > 6 && first[6] is not (' ' or '\t')))
        {
            return null;
        }

        var cues = new List<VttCue>();
        var index = 1;

        // The header block ends at the first blank line. A header line with "-->" starts a cue instead.
        while (index < lines.Length && lines[index].Length > 0 && !lines[index].Contains("-->", StringComparison.Ordinal))
        {
            index++;
        }

        while (index < lines.Length)
        {
            if (lines[index].Length == 0)
            {
                index++;
                continue;
            }

            var cueId = "";
            if (!lines[index].Contains("-->", StringComparison.Ordinal))
            {
                cueId = lines[index];
                index++;
                if (index >= lines.Length || !lines[index].Contains("-->", StringComparison.Ordinal))
                {
                    // A NOTE, STYLE or REGION block, or a block without timings: skip to its end.
                    while (index < lines.Length && lines[index].Length > 0)
                    {
                        index++;
                    }

                    continue;
                }
            }

            var cue = ParseTimings(lines[index]);
            index++;
            var body = new StringBuilder();
            while (index < lines.Length && lines[index].Length > 0 && !lines[index].Contains("-->", StringComparison.Ordinal))
            {
                if (body.Length > 0)
                {
                    body.Append('\n');
                }

                body.Append(lines[index]);
                index++;
            }

            if (cue is not null)
            {
                cue.CueId = cueId;
                cue.Text = body.ToString();
                cues.Add(cue);
            }
        }

        return cues;
    }

    // §6.3 collect WebVTT cue timings and settings. Returns null when the timings are invalid.
    private static VttCue? ParseTimings(string line)
    {
        var position = 0;
        SkipWhitespace(line, ref position);
        if (ParseTimestamp(line, ref position) is not { } start)
        {
            return null;
        }

        SkipWhitespace(line, ref position);
        if (!line.AsSpan(position).StartsWith("-->", StringComparison.Ordinal))
        {
            return null;
        }

        position += 3;
        SkipWhitespace(line, ref position);
        if (ParseTimestamp(line, ref position) is not { } end)
        {
            return null;
        }

        var cue = new VttCue(start, end, "");
        foreach (var setting in line[position..].Split([' ', '\t', '\f'], StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = setting.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || colon == setting.Length - 1)
            {
                continue;
            }

            ApplySetting(cue, setting[..colon], setting[(colon + 1)..]);
        }

        return cue;
    }

    private static void ApplySetting(VttCue cue, string name, string value)
    {
        switch (name)
        {
            case "vertical":
                cue.Vertical = value switch
                {
                    "rl" => DirectionSetting.Rl,
                    "lr" => DirectionSetting.Lr,
                    _ => cue.Vertical,
                };
                break;
            case "line":
                ApplyLine(cue, value);
                break;
            case "position":
                ApplyPosition(cue, value);
                break;
            case "size":
                if (Percentage(value) is { } size)
                {
                    cue.Size = size;
                }

                break;
            case "align":
                cue.Align = value switch
                {
                    "start" => AlignSetting.Start,
                    "center" => AlignSetting.Center,
                    "end" => AlignSetting.End,
                    "left" => AlignSetting.Left,
                    "right" => AlignSetting.Right,
                    _ => cue.Align,
                };
                break;
        }
    }

    private static void ApplyLine(VttCue cue, string value)
    {
        var comma = value.IndexOf(',', StringComparison.Ordinal);
        var linePart = comma < 0 ? value : value[..comma];
        LineAlignSetting? align = null;
        if (comma >= 0)
        {
            align = value[(comma + 1)..] switch
            {
                "start" => LineAlignSetting.Start,
                "center" => LineAlignSetting.Center,
                "end" => LineAlignSetting.End,
                _ => null,
            };
            if (align is null)
            {
                return;
            }
        }

        double number;
        bool snapToLines;
        if (linePart.EndsWith('%'))
        {
            if (Percentage(linePart) is not { } percent)
            {
                return;
            }

            number = percent;
            snapToLines = false;
        }
        else
        {
            // Line numbers are an optional minus sign then digits, with an optional fraction.
            var digits = linePart.StartsWith('-') ? linePart[1..] : linePart;
            if (!IsDecimal(digits))
            {
                return;
            }

            number = double.Parse(linePart, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
            snapToLines = true;
        }

        cue.Line = number;
        cue.SnapToLines = snapToLines;
        if (align is { } lineAlign)
        {
            cue.LineAlign = lineAlign;
        }
    }

    private static void ApplyPosition(VttCue cue, string value)
    {
        var comma = value.IndexOf(',', StringComparison.Ordinal);
        var percentPart = comma < 0 ? value : value[..comma];
        PositionAlignSetting? align = null;
        if (comma >= 0)
        {
            align = value[(comma + 1)..] switch
            {
                "line-left" => PositionAlignSetting.LineLeft,
                "center" => PositionAlignSetting.Center,
                "line-right" => PositionAlignSetting.LineRight,
                _ => null,
            };
            if (align is null)
            {
                return;
            }
        }

        if (Percentage(percentPart) is not { } percent)
        {
            return;
        }

        cue.Position = percent;
        if (align is { } positionAlign)
        {
            cue.PositionAlign = positionAlign;
        }
    }

    // §6.3 parse a percentage string: digits, an optional fraction, then "%", from 0 to 100.
    private static double? Percentage(string value)
    {
        if (!value.EndsWith('%') || !IsDecimal(value[..^1]))
        {
            return null;
        }

        var number = double.Parse(value.AsSpan(0, value.Length - 1), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        return number is >= 0 and <= 100 ? number : null;
    }

    // One or more ASCII digits, then optionally "." and one or more ASCII digits.
    private static bool IsDecimal(string value)
    {
        var dot = value.IndexOf('.', StringComparison.Ordinal);
        var whole = dot < 0 ? value : value[..dot];
        return whole.Length > 0 && whole.All(char.IsAsciiDigit)
            && (dot < 0 || (dot < value.Length - 1 && value[(dot + 1)..].All(char.IsAsciiDigit)));
    }

    /// <summary>§6.4 collect a WebVTT timestamp from the whole of <paramref name="value"/>, in seconds. Null when
    /// the value is not a timestamp or has characters after it.</summary>
    public static double? ParseTimestamp(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var position = 0;
        return ParseTimestamp(value, ref position) is { } seconds && position == value.Length ? seconds : null;
    }

    // §6.4 collect a WebVTT timestamp: [hours:]minutes:seconds.thousandths.
    private static double? ParseTimestamp(string line, ref int position)
    {
        if (Digits(line, ref position) is not var (value1, length1))
        {
            return null;
        }

        var hoursFirst = length1 != 2 || value1 > 59;
        if (!Expect(line, ref position, ':') || Digits(line, ref position) is not (var value2, 2))
        {
            return null;
        }

        long value3;
        if (hoursFirst || (position < line.Length && line[position] == ':'))
        {
            if (!Expect(line, ref position, ':') || Digits(line, ref position) is not (var seconds, 2))
            {
                return null;
            }

            value3 = seconds;
        }
        else
        {
            value3 = value2;
            value2 = value1;
            value1 = 0;
        }

        if (!Expect(line, ref position, '.') || Digits(line, ref position) is not (var value4, 3) || value2 > 59 || value3 > 59)
        {
            return null;
        }

        return (value1 * 3600) + (value2 * 60) + value3 + (value4 / 1000.0);
    }

    private static (long Value, int Length)? Digits(string line, ref int position)
    {
        var start = position;
        long value = 0;
        while (position < line.Length && char.IsAsciiDigit(line[position]))
        {
            value = Math.Min((value * 10) + (line[position] - '0'), long.MaxValue / 10);
            position++;
        }

        return position == start ? null : (value, position - start);
    }

    private static bool Expect(string line, ref int position, char expected)
    {
        if (position < line.Length && line[position] == expected)
        {
            position++;
            return true;
        }

        return false;
    }

    private static void SkipWhitespace(string line, ref int position)
    {
        while (position < line.Length && line[position] is ' ' or '\t' or '\f')
        {
            position++;
        }
    }
}
