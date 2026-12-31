// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Values;

namespace Starling.Css.Properties;

public static partial class PropertyRegistry
{
    // Grid 3 §3.1.1 permits intrinsic auto-repetition in grid lanes only.
    // A minmax() with either side fixed still follows Grid 2 §7.2.3.1.
    internal static bool HasIntrinsicGridRepeat(CssValue template)
    {
        if (template is CssValueList list)
        {
            for (var i = 0; i < list.Values.Count; i++)
            {
                if (HasIntrinsicGridRepeat(list.Values[i]))
                {
                    return true;
                }
            }
        }
        else if (template is CssFunctionValue { Name: "repeat", Arguments: [CssKeyword { Name: "auto-fill" or "auto-fit" }, ..] } repeat)
        {
            for (var i = 1; i < repeat.Arguments.Count; i++)
            {
                if (IntrinsicTrack(repeat.Arguments[i]))
                {
                    return true;
                }
            }
        }

        return false;

        static bool IntrinsicTrack(CssValue track)
        {
            if (track is CssValueList parts)
            {
                for (var i = 0; i < parts.Values.Count; i++)
                {
                    if (IntrinsicTrack(parts.Values[i]))
                    {
                        return true;
                    }
                }

                return false;
            }

            return track switch
            {
                CssKeyword { Name: "auto" or "min-content" or "max-content" } => true,
                CssDimension { Unit: "fr" } => true,
                CssFunctionValue { Name: "fit-content" } => true,
                CssFunctionValue { Name: "minmax", Arguments: [var min, var max] } => IntrinsicTrack(min) && IntrinsicTrack(max),
                _ => false,
            };
        }
    }

    private static IEnumerable<PropertyDeclaration> ExpandGridLanes(List<CssValue> values, bool important)
    {
        // The grammar admits the three components in any order. A track
        // list or a direction with modifiers stays contiguous.
        var directionStart = -1;
        var directionLength = 0;
        var trackStart = -1;
        var trackLength = 0;
        var rows = false;
        CssString? areas = null;
        for (var i = 0; i < values.Count; i++)
        {
            switch (values[i])
            {
                case CssString text:
                    areas = text;
                    break;
                case CssKeyword { Name: "normal" or "column" or "row" or "fill-reverse" or "track-reverse" } keyword:
                    if (directionLength++ == 0)
                    {
                        directionStart = i;
                        rows = keyword.Name == "row";
                    }
                    break;
                default:
                    if (trackLength++ == 0)
                    {
                        trackStart = i;
                    }
                    break;
            }
        }

        var none = new CssKeyword("none");
        var tracks = Component(values, trackStart, trackLength, none);
        var direction = Component(values, directionStart, directionLength, new CssKeyword("column"));
        yield return new PropertyDeclaration(PropertyId.GridTemplateRows, rows ? tracks : none, important);
        yield return new PropertyDeclaration(PropertyId.GridTemplateColumns, rows ? none : tracks, important);
        yield return new PropertyDeclaration(PropertyId.GridTemplateAreas,
            areas is null ? none : rows ? GridLaneAreaRows(areas) : areas, important);
        yield return new PropertyDeclaration(PropertyId.GridLanesDirection, direction, important);

        static CssValue Component(List<CssValue> list, int start, int length, CssValue initial) => length switch
        {
            0 => initial,
            1 => list[start],
            _ => new CssValueList(list.GetRange(start, length)),
        };
    }

    private static CssValue GridLaneAreaRows(CssString areas)
    {
        // A row-oriented lanes shorthand writes a single column as one
        // string. grid-template-areas represents each row by its own string.
        var rows = new List<CssValue>();
        var names = areas.Value.AsSpan();
        foreach (var range in names.SplitAny(" \t\n\r\f"))
        {
            if (!names[range].IsEmpty)
            {
                rows.Add(new CssString(names[range].ToString()));
            }
        }

        return rows.Count == 1 ? rows[0] : new CssValueList(rows);
    }
}
