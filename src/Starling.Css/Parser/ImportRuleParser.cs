using Starling.Css.Media;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;

namespace Starling.Css.Parser;

// CSS Cascade 6 §2. A layer, scope and supports condition can occur once
// each, in any order, before the media query list.
public sealed record ImportRule(
    string Url,
    string? LayerName,
    IReadOnlyList<CssComponentValue>? SupportsCondition,
    MediaQueryList MediaQueryList)
{
    /// <summary>The media query list as written, empty when there is none.</summary>
    public required IReadOnlyList<CssComponentValue> MediaQueryText { get; init; }

    internal ImportScope? Scope { get; init; }
}

internal sealed record ImportScope(IReadOnlyList<CssComponentValue> Prelude, string Text);

public static class ImportRuleParser
{
    public static bool TryParse(AtRule atRule, out ImportRule importRule)
    {
        importRule = null!;
        if (!atRule.Name.Equals("import", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var prelude = atRule.Prelude;
        var pos = 0;
        SkipWs(prelude, ref pos);
        if (pos >= prelude.Count)
        {
            return false;
        }

        string? url = null;
        if (prelude[pos] is CssTokenValue { Token.Type: CssTokenType.Url } urlTok)
        {
            url = urlTok.Token.Value;
            pos++;
        }
        else if (prelude[pos] is CssTokenValue { Token.Type: CssTokenType.String } strTok)
        {
            url = strTok.Token.Value;
            pos++;
        }
        else if (prelude[pos] is CssFunction { Name: var fname, Values: var fvals } && fname.Equals("url", StringComparison.OrdinalIgnoreCase))
        {
            url = ExtractFirstString(fvals);
            pos++;
        }
        if (url is null)
        {
            return false;
        }

        SkipWs(prelude, ref pos);
        string? layerName = null;
        ImportScope? scope = null;
        IReadOnlyList<CssComponentValue>? supports = null;
        while (pos < prelude.Count)
        {
            switch (prelude[pos])
            {
                case CssTokenValue { Token: { Type: CssTokenType.Ident } keyword }
                    when layerName is null && keyword.Value.Equals("layer", StringComparison.OrdinalIgnoreCase):
                    layerName = string.Empty;
                    break;
                case CssFunction layer when layerName is null && layer.Name.Equals("layer", StringComparison.OrdinalIgnoreCase)
                    && LayerNameParser.ParseImport(layer.Values) is { } name:
                    layerName = name;
                    break;
                case CssTokenValue { Token: { Type: CssTokenType.Ident } keyword }
                    when scope is null && keyword.Value.Equals("scope", StringComparison.OrdinalIgnoreCase):
                    scope = new ImportScope([], "scope");
                    break;
                case CssFunction scoped when scope is null && scoped.Name.Equals("scope", StringComparison.OrdinalIgnoreCase)
                    && ParseScope(scoped.Values) is { } parsed:
                    scope = parsed;
                    break;
                case CssFunction condition when supports is null && condition.Name.Equals("supports", StringComparison.OrdinalIgnoreCase):
                    supports = condition.Values;
                    break;
                default:
                    // An invalid or repeated modifier starts the media query list.
                    goto Media;
            }
            pos++;
            SkipWs(prelude, ref pos);
        }

    Media:
        var remainder = new List<CssComponentValue>();
        for (var i = pos; i < prelude.Count; i++)
        {
            remainder.Add(prelude[i]);
        }

        var mqList = remainder.Count == 0
            ? MediaQueryList.All
            : MediaQueryParser.ParseList(remainder);

        importRule = new ImportRule(url, layerName, supports, mqList) { MediaQueryText = remainder, Scope = scope };
        return true;
    }

    private static ImportScope? ParseScope(IReadOnlyList<CssComponentValue> values)
    {
        var first = 0;
        SkipWs(values, ref first);
        if (first == values.Count)
        {
            return new ImportScope([], "scope()");
        }

        // scope(.card) and scope((.card)) use the same scoping root.
        // Only the second syntax can add a limit.
        var boundaries = values[first] is CssSimpleBlock { StartToken: CssTokenType.LeftParen };
        if (values[first] is CssTokenValue { Token: { Type: CssTokenType.Ident } token }
            && token.Value.Equals("to", StringComparison.OrdinalIgnoreCase))
        {
            first++;
            SkipWs(values, ref first);
            boundaries = first < values.Count && values[first] is CssSimpleBlock { StartToken: CssTokenType.LeftParen };
        }
        IReadOnlyList<CssComponentValue> prelude = boundaries ? values : [new CssSimpleBlock(CssTokenType.LeftParen, values)];
        try
        {
            var (start, end) = ScopePrelude.Parse(prelude, SelectorParseContext.Default, forCssom: true);
            var text = start is null ? string.Empty : SelectorSerializer.Serialize(start);
            if (boundaries && start is not null)
            {
                text = $"({text})";
            }
            if (end is not null)
            {
                text += (start is null ? "to (" : " to (") + SelectorSerializer.Serialize(end) + ")";
            }
            return new ImportScope(prelude, $"scope({text})");
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static void SkipWs(IReadOnlyList<CssComponentValue> values, ref int pos)
    {
        while (pos < values.Count && values[pos] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
        {
            pos++;
        }
    }

    private static string? ExtractFirstString(IReadOnlyList<CssComponentValue> values)
    {
        foreach (var v in values)
        {
            if (v is CssTokenValue { Token.Type: CssTokenType.String } s)
            {
                return s.Token.Value;
            }
        }

        return null;
    }
}
