using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.CounterStyle;

/// <summary>Builds counter style definitions from the valid descriptors in
/// each rule (CSS Counter Styles 3 §3). A rule missing the symbols its
/// system requires remains in CSSOM but defines no counter style.</summary>
public static class CounterStyleParser
{
    public static IEnumerable<CounterStyleRule> ParseAll(StyleSheet sheet)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        foreach (var rule in sheet.Rules)
        {
            if (rule is AtRule atRule && TryParse(atRule, out var style))
            {
                yield return style!;
            }
        }
    }

    public static bool TryParse(AtRule rule, out CounterStyleRule? counterStyle)
    {
        ArgumentNullException.ThrowIfNull(rule);
        counterStyle = null;
        if (!rule.HasBlock || !rule.Name.Equals("counter-style", StringComparison.OrdinalIgnoreCase)
            || CounterStyleSyntax.DefinitionName(rule.Prelude) is not { } name)
        {
            return false;
        }

        var declarations = Descriptors(rule);
        if (!DefinesStyle(declarations))
        {
            return false;
        }

        var result = new CounterStyleRule { Name = name };
        Dictionary<(string Descriptor, int Index), CssValue>? images = null;
        foreach (var declaration in declarations)
        {
            var parts = declaration.Value;
            for (var i = 0; i < parts.Count; i++)
            {
                if (parts[i] is CssTokenValue { Token.Type: CssTokenType.Url }
                    || parts[i] is CssFunction function && !CssValueParser.IsMathFunction(function.Name.ToLowerInvariant()))
                {
                    var slot = declaration.Name switch { "additive-symbols" => i / 3, "pad" => 0, _ => i };
                    var image = CssValueParser.ParseComponentValue(parts[i]);
                    (images ??= [])[(declaration.Name, slot)] = ComputedUrls.Resolve(image, null, declaration.BaseUrl);
                }
            }
            switch (declaration.Name)
            {
                case "system":
                    result = result with
                    {
                        System = SystemOf(Text(parts[0])),
                        FixedFirstValue = parts.Count == 2 ? CounterStyleSyntax.Integer(parts[1]) ?? 1 : 1,
                        ExtendsName = Text(parts[0]) == "extends" ? Text(parts[1]) : null,
                    };
                    break;
                case "symbols":
                    result = result with { Symbols = [.. parts.Select(Text)] };
                    break;
                case "additive-symbols":
                    var terms = new List<AdditiveSymbol>();
                    for (var i = 0; i < parts.Count; i += 3)
                    {
                        terms.Add(new AdditiveSymbol(CounterStyleSyntax.Integer(parts[i])!.Value, Text(parts[i + 1])));
                    }
                    result = result with { AdditiveSymbols = terms };
                    break;
                case "negative":
                    result = result with { NegativePrefix = Text(parts[0]), NegativeSuffix = parts.Count == 2 ? Text(parts[1]) : "" };
                    break;
                case "prefix":
                    result = result with { Prefix = Text(parts[0]) };
                    break;
                case "suffix":
                    result = result with { Suffix = Text(parts[0]) };
                    break;
                case "range":
                    var segments = new List<(int? Low, int? High)>();
                    for (var i = 0; i + 1 < parts.Count; i += 3)
                    {
                        segments.Add((CounterStyleSyntax.Integer(parts[i]), CounterStyleSyntax.Integer(parts[i + 1])));
                    }
                    result = result with
                    {
                        RangeLow = segments.Count == 1 ? segments[0].Low : null,
                        RangeHigh = segments.Count == 1 ? segments[0].High : null,
                        HasExplicitRange = segments.Count != 0,
                        HasRangeDescriptor = true,
                        RangeSegments = segments,
                    };
                    break;
                case "pad":
                    result = result with { PadLength = CounterStyleSyntax.Integer(parts[0])!.Value, PadSymbol = Text(parts[1]) };
                    break;
                case "fallback":
                    result = result with { Fallback = Text(parts[0]) };
                    break;
            }
        }

        counterStyle = images is null ? result : result with { Images = images };
        return true;
    }

    internal static List<CssDeclaration> Descriptors(AtRule source)
    {
        var descriptors = new List<CssDeclaration>();
        foreach (var declaration in source.Declarations)
        {
            if (CounterStyleSyntax.Normalize(declaration) is { } valid)
            {
                Replace(descriptors, valid);
            }
        }
        return descriptors;
    }

    internal static void Replace(List<CssDeclaration> descriptors, CssDeclaration valid)
    {
        for (var i = 0; i < descriptors.Count; i++)
        {
            if (descriptors[i].Name == valid.Name)
            {
                descriptors[i] = valid;
                return;
            }
        }
        descriptors.Add(valid);
    }

    internal static bool DefinesStyle(List<CssDeclaration> descriptors)
    {
        var system = CounterSystem.Symbolic;
        var symbols = 0;
        var additive = false;
        foreach (var declaration in descriptors)
        {
            switch (declaration.Name)
            {
                case "system":
                    system = SystemOf(Text(declaration.Value[0]));
                    break;
                case "symbols":
                    symbols = declaration.Value.Count;
                    break;
                case "additive-symbols":
                    additive = true;
                    break;
            }
        }
        return system switch
        {
            CounterSystem.Extends => symbols == 0 && !additive,
            CounterSystem.Numeric or CounterSystem.Alphabetic => symbols >= 2,
            CounterSystem.Additive => additive,
            _ => symbols >= 1,
        };
    }

    internal static CounterSystem SystemOf(string name) => name switch
    {
        "cyclic" => CounterSystem.Cyclic,
        "fixed" => CounterSystem.Fixed,
        "alphabetic" => CounterSystem.Alphabetic,
        "numeric" => CounterSystem.Numeric,
        "additive" => CounterSystem.Additive,
        "extends" => CounterSystem.Extends,
        _ => CounterSystem.Symbolic,
    };

    private static string Text(CssComponentValue value)
        => value is CssTokenValue { Token: { Type: CssTokenType.Ident or CssTokenType.String, Value: var text } } ? text : "\uFFFC";
}
