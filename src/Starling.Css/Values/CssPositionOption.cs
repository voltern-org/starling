// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Selectors;

namespace Starling.Css.Values;

/// <summary>One position option. The order of its flip tactics is significant.</summary>
public sealed record CssPositionOption(string? Name, ReadOnlyMemory<byte> Tactics, CssValue? Area) : CssValue
{
    internal static CssValue? Parse(IReadOnlyList<CssValue> values, int start)
    {
        if (start == values.Count - 1 && values[start] is CssKeyword { Name: "none" } none)
        {
            return none;
        }
        List<CssValue> options = [];
        for (var i = start; i <= values.Count; i++)
        {
            if (i != values.Count && values[i] is not CssKeyword { Name: "" or "," })
            {
                continue;
            }
            if (ParseOne(values, start, i) is not { } option)
            {
                return null;
            }
            options.Add(option);
            start = i + 1;
        }
        return new CssValueList(options);
    }

    private static CssPositionOption? ParseOne(IReadOnlyList<CssValue> values, int start, int end)
    {
        // The grammar has already checked the area and tactic combinations.
        if (start == end || end - start > 6)
        {
            return null;
        }
        string? name = null;
        Span<byte> tactics = stackalloc byte[5];
        var count = 0;
        for (var i = start; i < end; i++)
        {
            if (values[i] is not CssKeyword keyword)
            {
                return null;
            }
            if (keyword.Ident.StartsWith("--", StringComparison.Ordinal))
            {
                name = keyword.Ident;
                continue;
            }
            var tactic = keyword.Name switch
            {
                "flip-block" => 1,
                "flip-inline" => 2,
                "flip-start" => 3,
                "flip-x" => 4,
                "flip-y" => 5,
                _ => 0,
            };
            if (tactic == 0)
            {
                CssValue area = end - start == 1 ? keyword : new CssValueList([values[start], values[start + 1]]);
                return new(null, ReadOnlyMemory<byte>.Empty, area);
            }
            if (count == tactics.Length)
            {
                return null;
            }
            tactics[count++] = (byte)tactic;
        }
        return new(name, tactics[..count].ToArray(), null);
    }

    internal static CssValue Visibility(List<CssValue> values)
    {
        if (values.Count == 1)
        {
            return values[0];
        }
        values.Sort(static (a, b) => string.CompareOrdinal(((CssKeyword)a).Name, ((CssKeyword)b).Name));
        return new CssValueList(values);
    }

    internal static string Serialize(CssValue value, bool computed)
    {
        if (value is not CssValueList options)
        {
            return value.ToString() ?? "";
        }
        var builder = new StringBuilder();
        foreach (var member in options.Values)
        {
            if (member is not CssPositionOption option)
            {
                return "";
            }
            if (builder.Length > 0)
            {
                builder.Append(", ");
            }
            if (option.Area is not null)
            {
                builder.Append(CssAnchorArea.Serialize(option.Area, computed));
                continue;
            }
            if (option.Name is not null)
            {
                builder.Append(SelectorSerializer.SerializeIdent(option.Name));
            }
            var space = option.Name is not null;
            foreach (var tactic in option.Tactics.Span)
            {
                if (space)
                {
                    builder.Append(' ');
                }
                builder.Append(tactic switch
                {
                    1 => "flip-block",
                    2 => "flip-inline",
                    3 => "flip-start",
                    4 => "flip-x",
                    _ => "flip-y",
                });
                space = true;
            }
        }
        return builder.ToString();
    }
}
