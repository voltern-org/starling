// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Layout.Grid;

internal sealed class GridLineNames
{
    private readonly Dictionary<string, List<int>> _lines = new(StringComparer.Ordinal);

    public static bool IsSubgrid(CssValue? value) => value is CssKeyword { Name: "subgrid" }
        or CssValueList { Values: [CssKeyword { Name: "subgrid" }, ..] };

    public static GridLineNames? FromTemplate(CssValue? template, int autoRepeats, ParentTrackSpan? parent)
    {
        if (IsSubgrid(template) && parent is null)
        {
            return null;
        }

        var names = parent is { LineNames: { } inherited } span ? inherited.Slice(span.Start, span.Count) : null;
        if (!ContainsNames(template))
        {
            return names;
        }

        names ??= new GridLineNames();
        var line = 1;
        int? lastSubgridLine = parent?.Count + 1;
        if (lastSubgridLine is { } lastLine && template is CssValueList list)
        {
            autoRepeats = SubgridAutoRepeats(list, lastLine);
        }

        names.Read(template!, autoRepeats, lastSubgridLine, ref line);
        return names;
    }

    private GridLineNames? Slice(int start, int trackCount)
    {
        GridLineNames? local = null;
        foreach (var (name, lines) in _lines)
        {
            var index = lines.BinarySearch(start + 1);
            for (var i = index < 0 ? ~index : index; i < lines.Count && lines[i] <= start + trackCount + 1; i++)
            {
                (local ??= new GridLineNames()).Add(name, lines[i] - start);
            }
        }

        return local;
    }

    private static int SubgridAutoRepeats(CssValueList template, int lineCount)
    {
        var fixedLines = 0;
        var autoLines = 0;
        foreach (var part in template.Values)
        {
            if (part is CssFunctionValue { Name: nameof(CssTokenType.LeftSquare) })
            {
                fixedLines = Math.Min(lineCount, fixedLines + 1);
            }
            else if (part is CssFunctionValue { Name: "repeat", Arguments.Count: >= 2 } repeat)
            {
                var groups = 0;
                for (var i = 1; i < repeat.Arguments.Count; i++)
                {
                    groups += repeat.Arguments[i] is CssValueList list ? list.Values.Count : 1;
                }

                if (repeat.Arguments[0] is CssNumber number)
                {
                    fixedLines = (int)Math.Min(lineCount, fixedLines + number.Value * groups);
                }
                else
                {
                    autoLines = groups;
                }
            }
        }

        return autoLines == 0 ? 0 : (lineCount - fixedLines) / autoLines;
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

    private void Read(CssValue value, int autoRepeats, int? lastSubgridLine, ref int line)
    {
        if (line > lastSubgridLine)
        {
            return;
        }

        switch (value)
        {
            case CssKeyword { Name: "subgrid" }:
                break;
            case CssValueList list:
                foreach (var item in list.Values)
                {
                    Read(item, autoRepeats, lastSubgridLine, ref line);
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

                if (lastSubgridLine.HasValue)
                {
                    line++;
                }

                break;
            case CssFunctionValue { Name: "repeat", Arguments.Count: >= 2 } repeat:
                var count = repeat.Arguments[0] is CssNumber number
                    ? (int)(lastSubgridLine is { } limit ? Math.Min(number.Value, limit) : number.Value)
                    : autoRepeats;
                for (var i = 0; i < count && line <= (lastSubgridLine ?? int.MaxValue); i++)
                {
                    for (var j = 1; j < repeat.Arguments.Count; j++)
                    {
                        Read(repeat.Arguments[j], autoRepeats, lastSubgridLine, ref line);
                    }
                }

                break;
            default:
                line++;
                break;
        }
    }
}
