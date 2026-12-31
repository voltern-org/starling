// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using Starling.Css.Parser;
using Starling.Css.Selectors;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cascade;

/// <summary>HTML §15 presentational hints: the attributes the cascade reads
/// as author declarations of zero specificity that every author rule
/// overrides.</summary>
internal static class PresentationalHints
{
    /// <summary>Whose attribute a hint reads.</summary>
    private enum Source
    {
        Unknown = 0,

        /// <summary>The styled element's own attribute.</summary>
        Element,

        /// <summary>The attribute of the table a cell belongs to.</summary>
        Table,

        /// <summary>The table that directly owns this row, column group, row group or cell.</summary>
        TableGrid,

        /// <summary>The attribute of the document's body.</summary>
        Body,
    }

    /// <summary>One row of the mapping: <paramref name="Attribute"/> of
    /// <paramref name="From"/> styles the elements named by
    /// <paramref name="Elements"/> with the declarations
    /// <paramref name="Map"/> makes of its value, or none when it gives null.</summary>
    private sealed record Hint(string Attribute, FrozenSet<string> Elements, Source From, Func<string, string?> Map)
    {
        /// <summary>A second attribute on which the hint depends.</summary>
        public string? Partner { get; init; }

        /// <summary>Read a conditional hint when an attribute can be omitted.</summary>
        public Func<Element, string?>? ReadValue { get; init; }
    }

    // An attribute value that holds the separator fails the dimension rules,
    // so splitting at the first one cannot pair two valid wrong values.
    private const char PairSeparator = '\0';

    private static readonly string[] s_tableParts = ["table", "thead", "tbody", "tfoot", "tr", "td", "th"];
    private static readonly string[] s_bodyAndTableParts = ["body", .. s_tableParts];
    private static readonly string[] s_cells = ["td", "th"];
    private static readonly string[] s_rowsAndCells = ["thead", "tbody", "tfoot", "tr", "td", "th"];
    private static readonly string[] s_embedded = ["img", "iframe", "video", "embed", "object"];

    private static readonly Hint[] s_hints =
    [
        // §15.3.3 text, §15.3.8 tables.
        Row("bgcolor", s_bodyAndTableParts, Source.Element, value => LegacyColor(value) is { } color ? $"background-color: {color}" : null),
        Row("background", s_bodyAndTableParts, Source.Element, value => value.Trim() is { Length: > 0 } url ? $"background-image: url({Quote(url)})" : null),
        Row("text", ["body"], Source.Element, value => LegacyColor(value) is { } color ? $"color: {color}" : null),
        Row("link", ["a", "area"], Source.Body, value => LegacyColor(value) is { } color ? $"color: {color}" : null),
        Row("color", ["font"], Source.Element, value => LegacyColor(value) is { } color ? $"color: {color}" : null),
        Row("face", ["font"], Source.Element, value => value.Trim() is { Length: > 0 } face ? $"font-family: {face}" : null),
        Row("size", ["font"], Source.Element, value => LegacyFontSize(value) is { } size ? $"font-size: {size}" : null),

        // §15.3.4 alignment.
        Row("align", ["div", "p", "h1", "h2", "h3", "h4", "h5", "h6"], Source.Element, value => value.Trim().ToLowerInvariant() switch
        {
            "left" or "right" or "justify" => $"text-align: {value.Trim().ToLowerInvariant()}",
            "center" or "middle" => "text-align: center",
            _ => null,
        }),
        Row("align", s_rowsAndCells, Source.Element, value => TableKeyword(value) switch
        {
            "left" => "text-align: left",
            "right" => "text-align: right",
            "justify" => "text-align: justify",
            "center" or "middle" or "absmiddle" => "text-align: center",
            _ => null,
        }),
        Row("align", ["caption"], Source.Element, value => Ascii.EqualsIgnoreCase(value, "bottom") ? "caption-side: bottom" : null),
        Row("align", ["table"], Source.Element, value => TableKeyword(value) switch
        {
            "left" => "float: left",
            "right" => "float: right",
            "center" => "margin-inline: auto",
            _ => null,
        }),
        Row("align", s_embedded, Source.Element, value => value.Trim().ToLowerInvariant() switch
        {
            "left" or "right" => $"float: {value.Trim().ToLowerInvariant()}",
            "top" => "vertical-align: top",
            "middle" or "center" or "absmiddle" or "abscenter" => "vertical-align: middle",
            "bottom" or "baseline" => "vertical-align: baseline",
            "texttop" => "vertical-align: text-top",
            "absbottom" => "vertical-align: bottom",
            _ => null,
        }),
        Row("valign", s_rowsAndCells, Source.Element, value => TableKeyword(value) switch
        {
            ("top" or "middle" or "bottom" or "baseline") and var align => $"vertical-align: {align}",
            _ => null,
        }),
        Row("nowrap", s_cells, Source.Element, _ => "white-space: nowrap"),

        // §15.3.7 lists. A reversed list without a valid start has an automatic reset.
        Row("start", ["ol"], Source.Element, value => HtmlListPresentation.Reset(value, reversed: false)) with
        {
            ReadValue = list => list.HasAttribute("reversed") ? null : list.GetAttribute("start"),
        },
        Row("reversed", ["ol"], Source.Element, value => HtmlListPresentation.Reset(value, reversed: true)) with
        {
            Partner = "start",
            ReadValue = list => list.HasAttribute("reversed") ? list.GetAttribute("start") ?? string.Empty : null,
        },
        Row("value", ["li"], Source.Element, HtmlListPresentation.Set),
        Row("type", ["ol"], Source.Element, value => HtmlListPresentation.Type(HtmlListPresentation.Kind.Ordered, value)),
        Row("type", ["ul"], Source.Element, value => HtmlListPresentation.Type(HtmlListPresentation.Kind.Unordered, value)),
        Row("type", ["li"], Source.Element, value => HtmlListPresentation.Type(HtmlListPresentation.Kind.Item, value)),

        // §15.3.8 tables, §15.4.3 embedded content.
        Row("width", ["table", "td", "th"], Source.Element, value => Dimension(value, allowZero: false) is { } width ? $"width: {width}" : null),
        Row("height", s_cells, Source.Element, value => Dimension(value, allowZero: false) is { } height ? $"height: {height}" : null),
        Row("width", ["hr", "input", "col", "colgroup", .. s_embedded], Source.Element, value => Dimension(value, allowZero: true) is { } width ? $"width: {width}" : null),
        Row("height", ["input", "table", "thead", "tbody", "tfoot", "tr", .. s_embedded], Source.Element, value => Dimension(value, allowZero: true) is { } height ? $"height: {height}" : null),
        // §15.4.3: both attributes also give the ratio, which a natural ratio overrides.
        Row("width", ["img", "input", "video"], Source.Element, AspectRatio) with { Partner = "height" },
        Row("hspace", s_embedded, Source.Element, value => Dimension(value, allowZero: true) is { } space ? $"margin-left: {space}; margin-right: {space}" : null),
        Row("vspace", s_embedded, Source.Element, value => Dimension(value, allowZero: true) is { } space ? $"margin-top: {space}; margin-bottom: {space}" : null),
        Row("rules", ["table"], Source.Element, value => TableKeyword(value) is "none" or "groups" or "rows" or "cols" or "all"
            ? "border-style: hidden; border-collapse: collapse" : null),
        Row("rules", ["thead", "tbody", "tfoot"], Source.TableGrid, value => Ascii.EqualsIgnoreCase(value, "groups")
            ? "border-block-width: 1px; border-block-style: solid" : null),
        Row("rules", ["colgroup"], Source.TableGrid, value => Ascii.EqualsIgnoreCase(value, "groups")
            ? "border-inline-width: 1px; border-inline-style: solid" : null),
        Row("rules", ["tr"], Source.TableGrid, value => Ascii.EqualsIgnoreCase(value, "rows")
            ? "border-block-width: 1px; border-block-style: solid" : null),
        Row("frame", ["table"], Source.Element, value => FrameStyle(value) is null ? null : "border-width: 1px"),
        Row("border", ["table"], Source.Element, value => (NonNegativeInteger(value) ?? 1) is > 0 and var width
            ? $"border-width: {width}px; border-style: outset"
            : "border-width: 0px"),
        Row("frame", ["table"], Source.Element, FrameStyle),
        Row("bordercolor", ["table"], Source.Element, TableBorderColor),
        Row("bordercolor", s_cells, Source.TableGrid, TableBorderColor) with { ReadValue = CellBorderColor },
        Row("border", ["img", "object"], Source.Element, value => NonNegativeInteger(value) is { } width ? $"border: {width}px solid" : null),
        Row("border", s_cells, Source.TableGrid, value => NonNegativeInteger(value) != 0 ? "border-width: 1px; border-style: inset" : null),
        Row("rules", s_cells, Source.TableGrid, value => TableKeyword(value) switch
        {
            "none" or "groups" or "rows" => "border-width: 1px; border-style: none",
            "cols" => "border-width: 1px; border-block-style: none; border-inline-style: solid",
            "all" => "border-width: 1px; border-style: solid",
            _ => null,
        }),
        Row("cellspacing", ["table"], Source.Element, value => NonNegativeInteger(value) is { } spacing ? $"border-spacing: {spacing}px" : null),
        Row("cellpadding", s_cells, Source.Table, value => NonNegativeInteger(value) is { } padding ? $"padding: {padding}px" : null),

        // §15.3.2 the page.
        Row("marginwidth", ["body"], Source.Element, value => NonNegativeInteger(value) is { } margin ? $"margin-left: {margin}px; margin-right: {margin}px" : null),
        Row("marginheight", ["body"], Source.Element, value => NonNegativeInteger(value) is { } margin ? $"margin-top: {margin}px; margin-bottom: {margin}px" : null),
        Row("leftmargin", ["body"], Source.Element, value => NonNegativeInteger(value) is { } margin ? $"margin-left: {margin}px" : null),
        Row("rightmargin", ["body"], Source.Element, value => NonNegativeInteger(value) is { } margin ? $"margin-right: {margin}px" : null),
        Row("topmargin", ["body"], Source.Element, value => NonNegativeInteger(value) is { } margin ? $"margin-top: {margin}px" : null),
        Row("bottommargin", ["body"], Source.Element, value => NonNegativeInteger(value) is { } margin ? $"margin-bottom: {margin}px" : null),
    ];

    private static readonly FrozenSet<string> s_attributes = s_hints
        .SelectMany(static hint => hint.Partner is { } partner ? [hint.Attribute, partner] : new[] { hint.Attribute })
        .ToFrozenSet(StringComparer.Ordinal);

    // Interned so that elements with equal hints share one block, and so
    // their computed style. Bounded, since attribute values are open-ended.
    private static readonly ConcurrentDictionary<(Hint Hint, string Value), IReadOnlyList<CssDeclaration>> s_declarations = new();
    private const int DeclarationCacheLimit = 4096;

    private static Hint Row(string attribute, string[] elements, Source from, Func<string, string?> map)
        => new(attribute, elements.ToFrozenSet(StringComparer.Ordinal), from, map);

    /// <summary>Adds the hints of <paramref name="element"/> to
    /// <paramref name="matched"/> at <paramref name="layerIndex"/>.</summary>
    public static void AddTo(Element element, MatchedStyleKey matched, int layerIndex, int contextRank, int scopeProximity)
    {
        if (element.Namespace != Element.HtmlNamespace)
        {
            return;
        }

        foreach (var hint in s_hints)
        {
            if (!hint.Elements.Contains(element.LocalName)
                || ValueOf(hint, SourceOf(hint, element)) is not { } value
                || Declarations(hint, value) is not { Count: > 0 } declarations)
            {
                continue;
            }

            matched.Add(
                declarations,
                StyleOrigin.Author,
                new Specificity(0, 0, 0),
                layerIndex,
                layerPath: null,
                contextRank,
                scopeProximity,
                readsAttributes: false);
        }
    }

    /// <summary>The elements whose hints a write to <paramref name="attribute"/>
    /// of <paramref name="element"/> can change: none, the element itself,
    /// or the element and its descendants.</summary>
    public static (bool Self, bool Descendants) Reach(Element element, string attribute)
    {
        if (attribute == "type" && element is { LocalName: "input", Namespace: Element.HtmlNamespace })
        {
            return (true, false);
        }

        if (element.Namespace != Element.HtmlNamespace || !s_attributes.Contains(attribute))
        {
            return (false, false);
        }

        var self = false;
        var descendants = false;
        foreach (var hint in s_hints)
        {
            if (hint.Attribute != attribute && hint.Partner != attribute)
            {
                continue;
            }

            switch (hint.From)
            {
                case Source.Element:
                    self |= hint.Elements.Contains(element.LocalName);
                    break;
                case Source.Table:
                case Source.TableGrid:
                    descendants |= element.LocalName == "table";
                    break;
                case Source.Body:
                    descendants |= element.LocalName == "body";
                    break;
            }
        }

        return (self, descendants);
    }

    private static string? ValueOf(Hint hint, Element? source)
    {
        if (source is { LocalName: "input" } && hint.Attribute is "width" or "height" && !HtmlImageElements.IsImageButton(source))
        {
            return null;
        }

        if (source is not null && hint.ReadValue is { } read)
        {
            return read(source);
        }
        if (source?.GetAttribute(hint.Attribute) is not { } value)
        {
            return null;
        }

        if (hint.Partner is null)
        {
            return value;
        }

        return source.GetAttribute(hint.Partner) is { } partner ? value + PairSeparator + partner : null;
    }

    private static Element? SourceOf(Hint hint, Element element) => hint.From switch
    {
        Source.Element => element,
        Source.Table => TableOf(element),
        Source.TableGrid => GridTableOf(element),
        Source.Body => element.HasAttribute("href") ? element.OwnerDocument?.Body : null,
        _ => null,
    };

    private static Element? GridTableOf(Element part)
    {
        var parent = part.ParentElement;
        if (part.LocalName is "td" or "th")
        {
            if (parent is not { Namespace: Element.HtmlNamespace, LocalName: "tr" })
            {
                return null;
            }

            part = parent;
            parent = part.ParentElement;
        }

        if (part.LocalName == "tr" && parent is { Namespace: Element.HtmlNamespace, LocalName: "thead" or "tbody" or "tfoot" })
        {
            parent = parent.ParentElement;
        }

        return parent is { Namespace: Element.HtmlNamespace, LocalName: "table" } ? parent : null;
    }

    private static Element? TableOf(Element cell)
    {
        for (var node = cell.ParentNode; node is Element ancestor; node = ancestor.ParentNode)
        {
            if (ancestor.LocalName == "table" && ancestor.Namespace == Element.HtmlNamespace)
            {
                return ancestor;
            }
        }

        return null;
    }

    private static IReadOnlyList<CssDeclaration>? Declarations(Hint hint, string value)
    {
        if (s_declarations.TryGetValue((hint, value), out var cached))
        {
            return cached;
        }

        if (s_declarations.Count >= DeclarationCacheLimit)
        {
            s_declarations.Clear();
        }

        var css = hint.Map(value);
        var declarations = css is null ? [] : new CssParser(css).ParseDeclarationList();
        return s_declarations.GetOrAdd((hint, value), declarations);
    }

    private static string? TableKeyword(string value)
        => value.Length <= 9 && Ascii.IsValid(value) ? value.ToLowerInvariant() : null;

    private static string? FrameStyle(string value) => TableKeyword(value) switch
    {
        "void" => "border-style: hidden",
        "above" => "border-style: outset hidden hidden hidden",
        "below" => "border-style: hidden hidden outset hidden",
        "hsides" => "border-style: outset hidden",
        "lhs" => "border-style: hidden hidden hidden outset",
        "rhs" => "border-style: hidden outset hidden hidden",
        "vsides" => "border-style: hidden outset",
        "box" or "border" => "border-style: outset",
        _ => null,
    };

    private static string? TableBorderColor(string value)
        => LegacyColor(value) is { } color ? $"border-color: {color}" : null;

    private static string? CellBorderColor(Element table)
    {
        if (table.GetAttribute("bordercolor") is not { } color)
        {
            return null;
        }

        // Only borders produced by the table attributes take their legacy
        // color from the table. A CSS border keeps the cell's currentColor.
        return (table.GetAttribute("border") is { } border && NonNegativeInteger(border) != 0)
            || (table.GetAttribute("rules") is { } rules && TableKeyword(rules) is "cols" or "all")
            ? color : null;
    }

    private static string Quote(string url) => "\"" + url.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>HTML §15.4.3 "map to the aspect-ratio property (using
    /// dimension rules)" for a width and height joined by <see cref="PairSeparator"/>:
    /// <c>auto w / h</c> when both are lengths, not percentages.</summary>
    private static string? AspectRatio(string pair)
    {
        var split = pair.IndexOf(PairSeparator, StringComparison.Ordinal);
        return Dimension(pair[..split], allowZero: true) is { } width && width.EndsWith("px", StringComparison.Ordinal)
            && Dimension(pair[(split + 1)..], allowZero: true) is { } height && height.EndsWith("px", StringComparison.Ordinal)
            ? $"aspect-ratio: auto {width[..^2]} / {height[..^2]}"
            : null;
    }

    /// <summary>HTML §2.3.4.4 rules for parsing non-negative integers.</summary>
    internal static int? NonNegativeInteger(string value)
    {
        var magnitude = SelectorInteger.ParseHtml(value);
        return magnitude is >= 0 and <= int.MaxValue ? (int)magnitude : null;
    }

    /// <summary>HTML §2.3.4.6 rules for parsing dimension values, as a CSS
    /// length or percentage.</summary>
    internal static string? Dimension(string value, bool allowZero)
    {
        var text = value.AsSpan().TrimStart(" \t\n\f\r");
        var end = 0;
        while (end < text.Length && char.IsAsciiDigit(text[end]))
        {
            end++;
        }

        if (end == 0)
        {
            return null;
        }

        if (end < text.Length && text[end] == '.')
        {
            var fraction = end + 1;
            while (fraction < text.Length && char.IsAsciiDigit(text[fraction]))
            {
                fraction++;
            }

            end = fraction > end + 1 ? fraction : end;
        }

        var number = double.Parse(text[..end], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        if (number == 0 && !allowZero)
        {
            return null;
        }

        var unit = end < text.Length && text[end] == '%' ? "%" : "px";
        return number.ToString("0.###", CultureInfo.InvariantCulture) + unit;
    }

    /// <summary>HTML §15.3.3 legacy font size: 1 to 7, or 3 plus or minus a
    /// number, as an absolute-size keyword.</summary>
    internal static string? LegacyFontSize(string value)
    {
        var text = value.AsSpan().Trim(" \t\n\f\r");
        var sign = text.Length > 0 && text[0] is '+' or '-' ? text[0] : '\0';
        if (sign != '\0')
        {
            text = text[1..];
        }

        var digits = 0;
        while (digits < text.Length && char.IsAsciiDigit(text[digits]))
        {
            digits++;
        }

        if (digits == 0 || !int.TryParse(text[..Math.Min(digits, 9)], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            return null;
        }

        var size = sign switch
        {
            '+' => 3 + number,
            '-' => 3 - number,
            _ => number,
        };
        return Math.Clamp(size, 1, 7) switch
        {
            1 => "x-small",
            2 => "small",
            3 => "medium",
            4 => "large",
            5 => "x-large",
            6 => "xx-large",
            _ => "xxx-large",
        };
    }

    /// <summary>HTML §2.3.6.4 rules for parsing a legacy colour value, as
    /// <c>rgb()</c>, or null for an error.</summary>
    internal static string? LegacyColor(string value)
    {
        var input = value.Trim(' ', '\t', '\n', '\f', '\r');
        if (input.Length == 0 || input.Equals("transparent", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (NamedColors.TryGet(input, out var named))
        {
            return Rgb(named.R, named.G, named.B);
        }

        if (input.Length == 4 && input[0] == '#' && input.Skip(1).All(char.IsAsciiHexDigit))
        {
            return Rgb(Hex(input[1]) * 17, Hex(input[2]) * 17, Hex(input[3]) * 17);
        }

        var chars = new System.Text.StringBuilder();
        for (var i = 0; i < input.Length; i++)
        {
            if (char.IsHighSurrogate(input[i]) && i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]))
            {
                chars.Append("00");
                i++;
            }
            else
            {
                chars.Append(input[i]);
            }
        }

        var text = chars.ToString();
        if (text.Length > 128)
        {
            text = text[..128];
        }

        if (text.StartsWith('#'))
        {
            text = text[1..];
        }

        var digits = text.Select(static c => char.IsAsciiHexDigit(c) ? c : '0').ToList();
        while (digits.Count == 0 || digits.Count % 3 != 0)
        {
            digits.Add('0');
        }

        var length = digits.Count / 3;
        var components = new[]
        {
            new string([.. digits.GetRange(0, length)]),
            new string([.. digits.GetRange(length, length)]),
            new string([.. digits.GetRange(2 * length, length)]),
        };
        if (length > 8)
        {
            components = [.. components.Select(c => c[(length - 8)..])];
            length = 8;
        }

        while (length > 2 && components.All(static c => c[0] == '0'))
        {
            components = [.. components.Select(static c => c[1..])];
            length--;
        }

        if (length > 2)
        {
            components = [.. components.Select(static c => c[..2])];
        }

        return Rgb(
            Convert.ToInt32(components[0], 16),
            Convert.ToInt32(components[1], 16),
            Convert.ToInt32(components[2], 16));
    }

    private static int Hex(char c) => Convert.ToInt32(c.ToString(), 16);

    private static string Rgb(int r, int g, int b) => string.Create(CultureInfo.InvariantCulture, $"rgb({r}, {g}, {b})");
}
