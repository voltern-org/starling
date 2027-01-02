// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Cssom;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Layout.Grid;

internal sealed class GridLineNames
{
    private readonly record struct NamedLine(int Number, bool Authored) : IComparable<NamedLine>
    {
        public int CompareTo(NamedLine other) => Number.CompareTo(other.Number);
    }

    private readonly Dictionary<string, List<NamedLine>> _lines = new(StringComparer.Ordinal);
    private List<(string Name, int Start, int End)>? _areas;

    public static bool IsSubgrid(CssValue? value) => value is CssKeyword { Name: "subgrid" }
        or CssValueList { Values: [CssKeyword { Name: "subgrid" }, ..] };

    public static GridLineNames? FromTemplate(CssValue? template, int autoRepeats, ParentTrackSpan? parent)
    {
        if (IsSubgrid(template) && parent is null)
        {
            return null;
        }

        var names = parent is { LineNames: { } inherited } span ? inherited.Slice(span.Start - span.ExplicitStart, span.Count) : null;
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

        Read(template!, autoRepeats, lastSubgridLine, ref line, names, null);
        return names;
    }

    // Grid 2 §7.2.6. The placement index deduplicates names and includes
    // names inherited from the parent or implied by areas. Revisit the
    // authored groups only on a resolved-value read to retain their order.
    public static string ResolvedTrackList(CssValue template, GridLayout.PositioningAxis axis, double zoom)
    {
        if (axis.Sizes.Length == 0)
        {
            return "none";
        }

        List<string>?[]? authored = null;
        if ((axis.IsSubgrid || !IsSubgrid(template)) && ContainsNames(template))
        {
            var lineCount = axis.ExplicitTracks + 1;
            var repeats = axis.IsSubgrid && template is CssValueList list
                ? SubgridAutoRepeats(list, lineCount) : axis.AutoRepeats;
            var line = 1;
            authored = new List<string>?[lineCount];
            Read(template, repeats, axis.IsSubgrid ? lineCount : null, ref line, null, authored);
        }

        var result = new StringBuilder();
        if (axis.IsSubgrid)
        {
            result.Append("subgrid");
        }

        for (var i = 0; i <= axis.Sizes.Length; i++)
        {
            var index = i - axis.ExplicitStart;
            var names = authored is not null && (uint)index < (uint)authored.Length ? authored[index] : null;
            if (axis.IsSubgrid || names is not null)
            {
                result.Append(result.Length == 0 ? "[" : " [");
                if (names is not null)
                {
                    for (var j = 0; j < names.Count; j++)
                    {
                        if (j > 0)
                        {
                            result.Append(' ');
                        }
                        result.Append(SelectorSerializer.SerializeIdent(names[j]));
                    }
                }
                result.Append(']');
            }

            if (!axis.IsSubgrid && i < axis.Sizes.Length)
            {
                if (result.Length > 0)
                {
                    result.Append(' ');
                }
                // CSSOM §6.7.2 limits a serialized number to six decimals.
                result.Append(CssValueSerializer.SerializeNumber(Math.Round(axis.Sizes[i] / zoom, 6))).Append("px");
            }
        }

        return result.ToString();
    }

    private GridLineNames? Slice(int start, int trackCount)
    {
        GridLineNames? local = null;
        foreach (var (name, lines) in _lines)
        {
            var index = lines.BinarySearch(new NamedLine(start + 1, false));
            for (var i = index < 0 ? ~index : index; i < lines.Count && lines[i].Number <= start + trackCount + 1; i++)
            {
                if (lines[i].Authored)
                {
                    (local ??= new GridLineNames()).Add(name, lines[i].Number - start);
                }
            }
        }

        // CSS Grid 2 §9. Implicit names follow the intersection of the
        // area with the subgrid, even when neither edge is inherited.
        if (_areas is not null)
        {
            foreach (var area in _areas)
            {
                var first = Math.Max(0, area.Start - start);
                var end = Math.Min(trackCount, area.End - start);
                if (end > first)
                {
                    (local ??= new GridLineNames()).AddArea(area.Name, first, end);
                }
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

    public void AddArea(string name, int start, int end)
    {
        (_areas ??= []).Add((name, start, end));
        Add(name + "-start", start + 1, authored: false);
        Add(name + "-end", end + 1, authored: false);
    }

    private void Add(string name, int line, bool authored = true)
    {
        var entry = new NamedLine(line, authored);
        if (!_lines.TryGetValue(name, out var lines))
        {
            _lines.Add(name, [entry]);
            return;
        }

        // Implicit area edges can precede explicitly named lines.
        var index = lines.BinarySearch(entry);
        if (index < 0)
        {
            lines.Insert(~index, entry);
        }
        else if (authored)
        {
            lines[index] = entry;
        }
    }

    public int? FirstEdge(string name, bool isStart)
    {
        return _lines.TryGetValue(name + (isStart ? "-start" : "-end"), out var lines) ? lines[0].Number : null;
    }

    public static int Resolve(GridLineNames? names, string name, int ordinal, int explicitTracks)
    {
        List<NamedLine>? lines = null;
        names?._lines.TryGetValue(name, out lines);
        if (lines is not null && ordinal > 0 && ordinal <= lines.Count)
        {
            return lines[ordinal - 1].Number;
        }

        if (lines is not null && ordinal < 0 && ordinal >= -lines.Count)
        {
            return lines[lines.Count + ordinal].Number;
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
            var index = lines.BinarySearch(new NamedLine(anchor + 1, false));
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
                    return lines[first + count - 1].Number - 1;
                }

                count -= available;
            }
            else
            {
                if (count <= first)
                {
                    return lines[first - count].Number - 1;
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

    private static void Read(CssValue value, int autoRepeats, int? lastSubgridLine, ref int line,
        GridLineNames? index, List<string>?[]? authored)
    {
        var lastLine = lastSubgridLine ?? authored?.Length ?? GridLayout.TrackLimit + 1;
        if (line > lastLine)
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
                    Read(item, autoRepeats, lastSubgridLine, ref line, index, authored);
                }

                break;
            case CssFunctionValue { Name: nameof(CssTokenType.LeftSquare) } group:
                foreach (var item in group.Arguments)
                {
                    if (item is CssKeyword keyword && !string.IsNullOrWhiteSpace(keyword.Ident))
                    {
                        index?.Add(keyword.Ident, line);
                        if (authored is not null)
                        {
                            (authored[line - 1] ??= []).Add(keyword.Ident);
                        }
                    }
                }

                if (lastSubgridLine.HasValue)
                {
                    line++;
                }

                break;
            case CssFunctionValue { Name: "repeat", Arguments.Count: >= 2 } repeat:
                var count = repeat.Arguments[0] is CssNumber number
                    ? (int)Math.Min(number.Value, lastLine)
                    : autoRepeats;
                for (var i = 0; i < count && line <= lastLine; i++)
                {
                    for (var j = 1; j < repeat.Arguments.Count; j++)
                    {
                        Read(repeat.Arguments[j], autoRepeats, lastSubgridLine, ref line, index, authored);
                    }
                }

                break;
            default:
                line++;
                break;
        }
    }
}
