// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Layout.Grid;

internal sealed class GridLineNames
{
    private readonly Dictionary<string, List<int>> _lines = new(StringComparer.Ordinal);

    public static GridLineNames? FromTemplate(CssValue? template, int autoRepeats)
    {
        if (!ContainsNames(template))
        {
            return null;
        }

        var names = new GridLineNames();
        var line = 1;
        names.Read(template!, autoRepeats, ref line);
        return names;
    }

    public void Add(string name, int line)
    {
        if (!_lines.TryGetValue(name, out var lines))
        {
            _lines.Add(name, [line]);
            return;
        }

        // Implicit area edges can precede explicitly named lines.
        var index = lines.BinarySearch(line);
        if (index < 0)
        {
            lines.Insert(~index, line);
        }
    }

    public int? FirstEdge(string name, bool isStart)
    {
        return _lines.TryGetValue(name + (isStart ? "-start" : "-end"), out var lines) ? lines[0] : null;
    }

    public static int Resolve(GridLineNames? names, string name, int ordinal, int explicitTracks)
    {
        List<int>? lines = null;
        names?._lines.TryGetValue(name, out lines);
        if (lines is not null && ordinal > 0 && ordinal <= lines.Count)
        {
            return lines[ordinal - 1];
        }

        if (lines is not null && ordinal < 0 && ordinal >= -lines.Count)
        {
            return lines[lines.Count + ordinal];
        }

        // Implicit lines on the side of the search all have the requested name.
        var remaining = Math.Abs((long)ordinal) - (lines?.Count ?? 0);
        var line = Math.Min(int.MaxValue, explicitTracks + 1L + remaining);
        return ordinal > 0 ? (int)line : -(int)line;
    }

    public static int FindSpanEdge(GridLineNames? names, string name, int count, int anchor, int explicitTracks, bool forward)
    {
        if (names is not null && names._lines.TryGetValue(name, out var lines))
        {
            // The anchor is a track index. Line names use one-based CSS lines.
            var index = lines.BinarySearch(anchor + 1);
            var first = index < 0 ? ~index : index;
            if (forward)
            {
                if (index >= 0)
                {
                    first++;
                }

                var available = lines.Count - first;
                if (count <= available)
                {
                    return lines[first + count - 1] - 1;
                }

                count -= available;
            }
            else
            {
                if (count <= first)
                {
                    return lines[first - count] - 1;
                }

                count -= first;
            }
        }

        // Only implicit lines beyond the explicit grid in the direction of
        // the span have the requested name.
        long edge = forward ? (long)Math.Max(anchor, explicitTracks) + count : (long)Math.Min(anchor, 0) - count;
        return (int)Math.Clamp(edge, int.MinValue, int.MaxValue);
    }

    private static bool ContainsNames(CssValue? template) => template switch
    {
        CssFunctionValue { Name: nameof(CssTokenType.LeftSquare) } => true,
        CssFunctionValue { Name: "repeat" } repeat => repeat.Arguments.Any(ContainsNames),
        CssValueList list => list.Values.Any(ContainsNames),
        _ => false,
    };

    private void Read(CssValue value, int autoRepeats, ref int line)
    {
        switch (value)
        {
            case CssValueList list:
                foreach (var item in list.Values)
                {
                    Read(item, autoRepeats, ref line);
                }

                break;
            case CssFunctionValue { Name: nameof(CssTokenType.LeftSquare) } group:
                foreach (var item in group.Arguments)
                {
                    if (item is CssKeyword keyword && !string.IsNullOrWhiteSpace(keyword.Ident))
                    {
                        Add(keyword.Ident, line);
                    }
                }

                break;
            case CssFunctionValue { Name: "repeat", Arguments.Count: >= 2 } repeat:
                var count = repeat.Arguments[0] is CssNumber number ? (int)number.Value : autoRepeats;
                for (var i = 0; i < count; i++)
                {
                    for (var j = 1; j < repeat.Arguments.Count; j++)
                    {
                        Read(repeat.Arguments[j], autoRepeats, ref line);
                    }
                }

                break;
            default:
                line++;
                break;
        }
    }
}
