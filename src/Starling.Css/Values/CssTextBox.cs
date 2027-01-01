// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Values;

/// <summary>
/// Parses and canonicalizes the CSS Inline 3 §6 <c>text-box-edge</c> and
/// <c>text-box</c> values. The canonical value is the specified keyword, or
/// the two edge keywords when one keyword cannot express both.
/// </summary>
internal static class CssTextBox
{
    private static readonly string[] s_overEdges = ["text", "ideographic", "ideographic-ink", "cap", "ex"];
    private static readonly string[] s_underEdges = ["text", "ideographic", "ideographic-ink", "alphabetic"];

    /// <summary>The canonical value of <c>text-box-edge</c>, or null when
    /// <paramref name="values"/> is not its grammar.</summary>
    public static CssValue? Edge(IReadOnlyList<CssValue> values)
    {
        if (values is not [CssKeyword single])
        {
            if (values is not [CssKeyword over, CssKeyword under]
                || Array.IndexOf(s_overEdges, over.Name) < 0
                || Array.IndexOf(s_underEdges, under.Name) < 0)
            {
                return null;
            }

            return Pair(over.Name, under.Name);
        }

        return single.Name switch
        {
            "auto" or "text" or "ideographic" or "ideographic-ink" or "cap" or "ex" or "alphabetic"
                => single,
            _ => null,
        };
    }

    /// <summary>The longhand values that <c>text-box</c> gives, or null when
    /// the value is not its grammar.</summary>
    public static (CssValue Trim, CssValue Edge)? Shorthand(IReadOnlyList<CssValue> values)
    {
        if (values is [CssKeyword { Name: "normal" }])
        {
            return (new CssKeyword("none"), new CssKeyword("auto"));
        }

        string? trim = null;
        var edges = new List<CssValue>(2);
        foreach (var value in values)
        {
            if (value is not CssKeyword keyword)
            {
                return null;
            }

            if (keyword.Name is "none" or "trim-start" or "trim-end" or "trim-both")
            {
                if (trim is not null)
                {
                    return null;
                }

                trim = keyword.Name;
            }
            else
            {
                edges.Add(keyword);
            }
        }

        if (Edges(edges) is not { } edge)
        {
            return null;
        }

        return (new CssKeyword(trim ?? "trim-both"), edge);
    }

    private static CssValue? Edges(List<CssValue> values)
        => values.Count switch
        {
            0 => new CssKeyword("auto"),
            1 or 2 => Edge(values),
            _ => null,
        };

    private static CssValue Pair(string over, string under) => (over, under) switch
    {
        ("text", "text") => new CssKeyword("text"),
        ("ideographic", "ideographic") => new CssKeyword("ideographic"),
        ("ideographic-ink", "ideographic-ink") => new CssKeyword("ideographic-ink"),
        ("cap", "text") => new CssKeyword("cap"),
        ("ex", "text") => new CssKeyword("ex"),
        ("text", "alphabetic") => new CssKeyword("alphabetic"),
        _ => new CssValueList([new CssKeyword(over), new CssKeyword(under)]),
    };
}
