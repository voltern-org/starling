// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Text;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.CounterStyle;

/// <summary>The shared syntax of counter styles, descriptors and CSSOM edits.</summary>
internal static class CounterStyleSyntax
{
    // CSS Counter Styles 3 §2.1. Only the names defined by the specification
    // are folded. An author can define both Foo and foo in the same tree.
    private static readonly FrozenSet<string> Predefined = new[]
    {
        "arabic-indic", "armenian", "bengali", "cambodian", "circle", "cjk-decimal",
        "cjk-earthly-branch", "cjk-heavenly-stem", "cjk-ideographic", "decimal", "decimal-leading-zero",
        "devanagari", "disc", "disclosure-closed", "disclosure-open", "ethiopic-numeric", "georgian",
        "gujarati", "gurmukhi", "hebrew", "hiragana", "hiragana-iroha", "japanese-formal",
        "japanese-informal", "kannada", "katakana", "katakana-iroha", "khmer", "korean-hangul-formal",
        "korean-hanja-formal", "korean-hanja-informal", "lao", "lower-alpha", "lower-armenian",
        "lower-greek", "lower-latin", "lower-roman", "malayalam", "mongolian", "myanmar", "nko-ordinal",
        "oriya", "persian", "simp-chinese", "simp-chinese-formal", "simp-chinese-informal", "square",
        "tamil", "telugu", "thai", "tibetan", "trad-chinese", "trad-chinese-formal", "trad-chinese-informal",
        "upper-alpha", "upper-armenian", "upper-latin", "upper-roman",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static string NormalizeName(string name)
        => Ascii.IsValid(name) && Predefined.TryGetValue(name, out var canonical) ? canonical : name;

    internal static bool IsName(string name)
        => IsCustomIdent(name) && !name.Equals("none", StringComparison.OrdinalIgnoreCase);

    private static bool IsCustomIdent(string name)
        => !name.Equals("default", StringComparison.OrdinalIgnoreCase) && !PropertyRegistry.IsCssWideKeyword(name);

    internal static string? DefinitionName(IReadOnlyList<CssComponentValue> prelude)
    {
        string? name = null;
        foreach (var part in prelude)
        {
            if (part is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }
            if (name is not null || part is not CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } }
                || !IsName(ident))
            {
                return null;
            }
            name = NormalizeName(ident);
        }
        return name is not null && CanRedefine(name) ? name : null;
    }

    internal static bool CanRedefine(string name)
        => name is not ("decimal" or "circle" or "disc" or "square" or "disclosure-open" or "disclosure-closed");

    // The descriptor and token kind numbers match css_counter_descriptor.
    private enum Descriptor
    {
        System = 1,
        Symbols,
        Additive,
        Negative,
        Affix,
        Range,
        Pad,
        Name,
        Anonymous,
    }

    private enum Kind
    {
        Invalid,
        Symbol,
        Integer,
        Comma,
        Infinite,
        Auto,
        SimpleSystem,
        Fixed,
        Extends,
        OneSymbol,
        TwoSymbols,
    }

    internal static CssDeclaration? Normalize(CssDeclaration declaration)
    {
        if (declaration.Important)
        {
            return null;
        }
        var name = declaration.Name.ToLowerInvariant();
        var descriptor = name switch
        {
            "system" => Descriptor.System,
            "symbols" => Descriptor.Symbols,
            "additive-symbols" => Descriptor.Additive,
            "negative" => Descriptor.Negative,
            "prefix" or "suffix" => Descriptor.Affix,
            "range" => Descriptor.Range,
            "pad" => Descriptor.Pad,
            "speak-as" or "fallback" => Descriptor.Name,
            _ => default,
        };
        if (descriptor == default || ImageSetParser.Normalize(declaration.Value) is not { } normalized
            || Normalize(normalized, descriptor, name == "speak-as") is not { } value)
        {
            return null;
        }
        return declaration with { Name = name, Value = value };
    }

    internal static CssComponentValue[]? Anonymous(IReadOnlyList<CssComponentValue> source)
        => Normalize(source, Descriptor.Anonymous, speak: false);

    private static CssComponentValue[]? Normalize(IReadOnlyList<CssComponentValue> source, Descriptor descriptor, bool speak)
    {
        if (source.Count == 0)
        {
            return null;
        }

        var parts = new List<CssComponentValue>(source.Count);
        var encoded = new int[checked(2 * source.Count)];
        foreach (var item in source)
        {
            if (item is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }
            var part = item;
            var kind = Classify(ref part, descriptor, parts.Count, speak, out var number);
            if (kind == Kind.Invalid)
            {
                return null;
            }
            encoded[2 * parts.Count] = (int)kind;
            encoded[2 * parts.Count + 1] = number;
            parts.Add(part);
        }

        var input = encoded.AsSpan(0, 2 * parts.Count);
        var length =
#if STARLING_BLOOD_ENGINE
            Starling.Codecs.BloodNative.CssCounterDescriptor(input, (int)descriptor) ??
#endif
            Order(input, descriptor);
        if (length <= 0)
        {
            return null;
        }
        var ordered = new CssComponentValue[length];
        for (var i = 0; i < length; i++)
        {
            ordered[i] = parts[input[2 * i]];
        }
        return ordered;
    }

    private static Kind Classify(ref CssComponentValue part, Descriptor descriptor, int index, bool speak, out int number)
    {
        number = 0;
        if (part is CssTokenValue { Token.Type: CssTokenType.Comma })
        {
            return Kind.Comma;
        }
        if (part is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } })
        {
            if (descriptor is Descriptor.System or Descriptor.Anonymous && index == 0)
            {
                var lower = ident.ToLowerInvariant();
                part = new CssTokenValue(new CssToken(CssTokenType.Ident, lower));
                if (descriptor == Descriptor.Anonymous)
                {
                    return lower switch
                    {
                        "alphabetic" or "numeric" => Kind.TwoSymbols,
                        "symbolic" or "cyclic" or "fixed" => Kind.OneSymbol,
                        _ => Kind.Invalid,
                    };
                }
                return lower switch
                {
                    "cyclic" or "alphabetic" or "numeric" or "symbolic" or "additive" => Kind.SimpleSystem,
                    "fixed" => Kind.Fixed,
                    "extends" => Kind.Extends,
                    _ => Kind.Invalid,
                };
            }
            if (descriptor is Descriptor.Name or Descriptor.System)
            {
                if (!IsName(ident))
                {
                    return Kind.Invalid;
                }
                var name = speak && ident.ToLowerInvariant() is "auto" or "bullets" or "numbers" or "words" or "spell-out"
                    ? ident.ToLowerInvariant() : NormalizeName(ident);
                part = new CssTokenValue(new CssToken(CssTokenType.Ident, name));
                return Kind.Symbol;
            }
            if (descriptor == Descriptor.Range)
            {
                var lower = ident.ToLowerInvariant();
                part = new CssTokenValue(new CssToken(CssTokenType.Ident, lower));
                return lower switch { "infinite" => Kind.Infinite, "auto" => Kind.Auto, _ => Kind.Invalid };
            }
            return descriptor != Descriptor.Anonymous && IsCustomIdent(ident) ? Kind.Symbol : Kind.Invalid;
        }
        if (descriptor is Descriptor.System or Descriptor.Range or Descriptor.Additive or Descriptor.Pad
            && Integer(part) is { } integer)
        {
            number = integer;
            return Kind.Integer;
        }
        if (descriptor is Descriptor.Name or Descriptor.System or Descriptor.Range)
        {
            return Kind.Invalid;
        }
        return part is CssTokenValue { Token.Type: CssTokenType.String or CssTokenType.Url }
            || part is CssFunction && PropertyGrammar.Matches("list-style-image", [part])
            ? Kind.Symbol : Kind.Invalid;
    }

    internal static int? Integer(CssComponentValue value)
    {
        if (value is CssTokenValue { Token: { Type: CssTokenType.Number, IsInteger: true, Number: var literal } })
        {
            return (int)Math.Clamp(literal, int.MinValue, int.MaxValue);
        }
        if (value is CssFunction math && CssValueParser.IsMathFunction(math.Name.ToLowerInvariant())
            && !TreeCounting.Contains(math.Values) && !CssValueParser.ContainsSubstitutionFunction(math.Values))
        {
            try
            {
                var expression = CalcEvaluator.ParseFunction(math.Name, math.Values);
                if (CssCalcResolver.Resolve(expression, CssResolutionContext.Default) is CssNumber number)
                {
                    return (int)Math.Clamp(Math.Floor(number.Value + 0.5), int.MinValue, int.MaxValue);
                }
            }
            catch (FormatException)
            {
                return null;
            }
        }
        return null;
    }

    // Managed fallback. Each kind becomes a source index. Canonical order
    // puts the integer first in a pad or additive tuple, even if authored last.
    private static int Order(Span<int> input, Descriptor descriptor)
    {
        var count = input.Length / 2;
        if (count < 1)
        {
            return -1;
        }
        var head = (Kind)input[0];
        if (descriptor == Descriptor.System)
        {
            if (count == 1 ? head is not (Kind.SimpleSystem or Kind.Fixed) :
                count != 2 || (head, (Kind)input[2]) is not ((Kind.Fixed, Kind.Integer) or (Kind.Extends, Kind.Symbol)))
            {
                return -1;
            }
        }
        else if (descriptor is Descriptor.Additive or Descriptor.Pad
            || descriptor == Descriptor.Range && !(count == 1 && head == Kind.Auto))
        {
            if (count % 3 != 2 || descriptor == Descriptor.Pad && count != 2)
            {
                return -1;
            }
            var previous = (long)int.MaxValue + 1;
            for (var i = 0; i < count; i += 3)
            {
                var at = 2 * i;
                var left = (Kind)input[at];
                var right = (Kind)input[at + 2];
                var reverse = false;
                if (descriptor == Descriptor.Range)
                {
                    if (left is not (Kind.Integer or Kind.Infinite) || right is not (Kind.Integer or Kind.Infinite)
                        || left == Kind.Integer && right == Kind.Integer && input[at + 1] > input[at + 3])
                    {
                        return -1;
                    }
                }
                else
                {
                    reverse = left == Kind.Symbol && right == Kind.Integer;
                    if (!reverse && (left != Kind.Integer || right != Kind.Symbol))
                    {
                        return -1;
                    }
                    var number = input[reverse ? at + 3 : at + 1];
                    if (number < 0 || number >= previous)
                    {
                        return -1;
                    }
                    previous = number;
                }

                input[at] = reverse ? i + 1 : i;
                input[at + 2] = reverse ? i : i + 1;
                if (i + 2 < count)
                {
                    if ((Kind)input[at + 4] != Kind.Comma)
                    {
                        return -1;
                    }
                    input[at + 4] = i + 2;
                }
            }
            return count;
        }
        else if (descriptor != Descriptor.Range)
        {
            var first = 0;
            if (descriptor == Descriptor.Anonymous && head is Kind.OneSymbol or Kind.TwoSymbols)
            {
                if (count < 2 || head == Kind.TwoSymbols && count < 3)
                {
                    return -1;
                }
                first = 1;
            }
            if (descriptor == Descriptor.Negative && count > 2 || descriptor is Descriptor.Affix or Descriptor.Name && count != 1)
            {
                return -1;
            }
            for (var i = first; i < count; i++)
            {
                if ((Kind)input[2 * i] != Kind.Symbol)
                {
                    return -1;
                }
            }
        }
        for (var i = 0; i < count; i++)
        {
            input[2 * i] = i;
        }
        return count;
    }
}
