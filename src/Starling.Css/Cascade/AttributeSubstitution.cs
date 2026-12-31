// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;
using Starling.Css.Cssom;
using Starling.Css.Parser;
using Starling.Css.PropertiesValues;
using Starling.Css.Tokenizer;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cascade;

internal static partial class ArbitrarySubstitution
{
    internal static bool SupportsAttributeNames(
        IReadOnlyList<CssComponentValue> values, IReadOnlyDictionary<string, string> namespaces)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is CssFunction function)
            {
                if (function.Name.Equals("attr", StringComparison.OrdinalIgnoreCase))
                {
                    var position = 0;
                    var head = new ComponentValues(function.Values).ReadArgument(ref position);
                    if (CssAttrArgument.TryParse(CssAttrArgument.Unwrap(head), out var argument)
                        && argument.Prefix is { } prefix && !namespaces.ContainsKey(prefix))
                    {
                        return false;
                    }
                }
                if (!SupportsAttributeNames(function.Values, namespaces))
                {
                    return false;
                }
            }
            else if (values[i] is CssSimpleBlock block && !SupportsAttributeNames(block.Values, namespaces))
            {
                return false;
            }
        }
        return true;
    }

    // Capture the declaring sheet's bindings on the function, including
    // calls in custom properties later used by a different sheet.
    internal static StyleRule WithAttributeNamespaces(StyleRule rule, IReadOnlyDictionary<string, string> namespaces)
    {
        if (namespaces.Count == 0)
        {
            return rule;
        }
        var bound = BindAttributes(rule.Declarations, namespaces, null);
        return ReferenceEquals(bound, rule.Declarations) ? rule : rule with { Declarations = bound };
    }

    internal static IReadOnlyList<CssDeclaration> WithAttributeOrigin(
        IReadOnlyList<CssDeclaration> declarations, Element origin) => BindAttributes(declarations, null, origin);

    internal static IReadOnlyList<CssDeclaration> WithProjectedCalls(
        IReadOnlyList<CssDeclaration> declarations, int rank) => BindAttributes(declarations, null, null, rank);

    private static IReadOnlyList<CssDeclaration> BindAttributes(
        IReadOnlyList<CssDeclaration> input, IReadOnlyDictionary<string, string>? namespaces, Element? origin, int rank = 0)
    {
        CssDeclaration[]? declarations = null;
        for (var i = 0; i < input.Count; i++)
        {
            var declaration = input[i];
            var value = BindAttributes(declaration.Value, namespaces, origin, rank);
            if (!ReferenceEquals(value, declaration.Value))
            {
                declarations ??= [.. input];
                declarations[i] = declaration with { Value = value };
            }
        }
        return declarations ?? input;
    }

    private static IReadOnlyList<CssComponentValue> BindAttributes(
        IReadOnlyList<CssComponentValue> values, IReadOnlyDictionary<string, string>? namespaces, Element? origin, int rank = 0)
    {
        CssComponentValue[]? bound = null;
        for (var i = 0; i < values.Count; i++)
        {
            var item = values[i];
            if (item is CssFunction fn)
            {
                var arguments = BindAttributes(fn.Values, namespaces, origin, rank);
                if (rank != 0 && fn.Name.StartsWith("--", StringComparison.Ordinal))
                {
                    item = fn with { Values = arguments, CallScopeRank = rank };
                }
                else if (rank == 0 && fn.Name.Equals("attr", StringComparison.OrdinalIgnoreCase))
                {
                    item = fn with
                    {
                        Values = arguments,
                        AttributeNamespaces = namespaces ?? fn.AttributeNamespaces,
                        AttributeOrigin = origin,
                    };
                }
                else if (!ReferenceEquals(arguments, fn.Values))
                {
                    item = fn with { Values = arguments };
                }
            }
            else if (item is CssSimpleBlock block)
            {
                var contents = BindAttributes(block.Values, namespaces, origin, rank);
                if (!ReferenceEquals(contents, block.Values))
                {
                    item = block with { Values = contents };
                }
            }
            if (!ReferenceEquals(item, values[i]))
            {
                bound ??= [.. values];
                bound[i] = item;
            }
        }
        if (bound is null)
        {
            return values;
        }
        return values is SourcedComponentValues source
            ? new SourcedComponentValues(bound, source.Text) { BaseUrl = source.BaseUrl }
            : bound;
    }

    // Track a cycle through the attr() calls whose attribute text is
    // currently being parsed. Only the caller outside it may use a fallback.
    private sealed class AttributeExpansion
    {
        private readonly List<(string? Namespace, string Name)> _active = [];
        private int _cycleStart = -1;

        internal bool Cyclic => _cycleStart >= 0;

        internal bool CanRead(string? ns, string name)
        {
            _cycleStart = _active.IndexOf((ns, name));
            return !Cyclic && _active.Count < CssParser.MaxNestingDepth;
        }

        internal void Push(string? ns, string name) => _active.Add((ns, name));

        internal void Pop()
        {
            _active.RemoveAt(_active.Count - 1);
            if (_active.Count == _cycleStart)
            {
                _cycleStart = -1;
            }
        }
    }

    private static bool TrySubstituteAttribute<TLookup>(
        CssFunction reference, TLookup customProperties, Element element, List<CssComponentValue> output,
        ref int budget, ref CssRandom.Sequence randoms, int depth, AttributeExpansion? expansion, out bool untyped)
        where TLookup : ICustomPropertyLookup
    {
        untyped = false;
        element = reference.AttributeOrigin ?? element;
        var position = 0;
        var head = new ComponentValues(reference.Values).ReadArgument(ref position);
        head = CssAttrArgument.Unwrap(head);
        if (NeedsSubstitution(head))
        {
            var input = new List<CssComponentValue>(head.Length);
            for (var i = 0; i < head.Length; i++)
            {
                input.Add(head[i]);
            }
            var substituted = new List<CssComponentValue>(head.Length);
            if (!TrySubstitute(input, customProperties, element, substituted, ref budget, ref randoms, depth, expansion))
            {
                return false;
            }
            head = new ComponentValues(substituted);
        }
        if (!CssAttrArgument.TryParse(head, out var argument))
        {
            return false;
        }

        untyped = argument.Untyped;
        string? ns = null;
        if (argument.Prefix is { } prefix && reference.AttributeNamespaces?.TryGetValue(prefix, out ns) != true)
        {
            return false;
        }
        var name = element.Namespace == Element.HtmlNamespace && element.OwnerDocument?.IsHtml != false
            ? AsciiCase.Lowercase(argument.Name)
            : argument.Name;
        if (expansion?.CanRead(ns, name) == false || element.GetAttributeNS(ns, name) is not { } raw)
        {
            return false;
        }

        if (argument.Type is { } type)
        {
            var syntax = CssomText.Verbatim(type.Values);
            if (syntax.Contains("<url>", StringComparison.OrdinalIgnoreCase)
                || !CustomPropertySyntax.TryParse(syntax, out var grammar))
            {
                return false;
            }
            return TryTypedAttribute(raw, ns, name, grammar, customProperties, element, output, ref budget, ref randoms,
                depth, expansion ?? new AttributeExpansion());
        }
        if (argument.Unit is null || argument.Unit.Equals("raw-string", StringComparison.OrdinalIgnoreCase))
        {
            output.Add(new CssTokenValue(new CssToken(CssTokenType.String, raw)));
            return TryCharge(output[^1], ref budget, depth);
        }

        // Keep the earlier typed shorthands. An omitted unit in the legacy
        // length form means CSS pixels, unlike type(<length>).
        var unit = AsciiCase.Lowercase(argument.Unit);
        if (unit == "color")
        {
            return TryTypedAttribute(raw, ns, name, ColorSyntax, customProperties, element, output, ref budget, ref randoms,
                depth, expansion ?? new AttributeExpansion());
        }
        if (!CssAttrArgument.TryNumber(raw, out var number))
        {
            return unit == "length" && TryTypedAttribute(raw, ns, name, LengthSyntax, customProperties, element, output,
                ref budget, ref randoms, depth, expansion ?? new AttributeExpansion());
        }
        if (unit == "integer" && raw.AsSpan().IndexOfAny('.', 'e', 'E') >= 0)
        {
            return false;
        }
        var token = unit switch
        {
            "number" or "integer" => new CssToken(CssTokenType.Number, Number: number, IsInteger: double.IsInteger(number)),
            "%" or "percentage" => new CssToken(CssTokenType.Percentage, Number: number),
            "length" => new CssToken(CssTokenType.Dimension, Number: number, Unit: "px"),
            _ => new CssToken(CssTokenType.Dimension, Number: number, Unit: unit),
        };
        var result = new CssTokenValue(token);
        if (token.Type == CssTokenType.Dimension && unit != "fr" && CssValueParser.Parse([result]) is CssDimension)
        {
            return false;
        }
        output.Add(result);
        return TryCharge(result, ref budget, depth);
    }

    private static readonly CustomPropertySyntax ColorSyntax =
        CustomPropertySyntax.TryParse("<color>", out var syntax) ? syntax : throw new InvalidOperationException();

    private static readonly CustomPropertySyntax LengthSyntax =
        CustomPropertySyntax.TryParse("<length-percentage>", out var syntax) ? syntax : throw new InvalidOperationException();

    private static bool NeedsSubstitution(ComponentValues values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] is CssFunction fn && (CssValueParser.IsSubstitutionFunction(fn.Name)
                || CssValueParser.ContainsSubstitutionFunction(fn.Values)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryTypedAttribute<TLookup>(
        string raw, string? ns, string name, CustomPropertySyntax grammar, TLookup customProperties, Element element,
        List<CssComponentValue> output, ref int budget, ref CssRandom.Sequence randoms, int depth, AttributeExpansion expansion)
        where TLookup : ICustomPropertyLookup
    {
        if (raw.Length > budget)
        {
            budget = -1;
            return false;
        }
        var input = new CssParser(raw).ParseComponentValueList();
        var tokens = new List<CssComponentValue>(input.Count);
        expansion.Push(ns, name);
        var valid = TrySubstitute(input, customProperties, element, tokens, ref budget, ref randoms, depth, expansion);
        expansion.Pop();
        if (!valid || !grammar.Matches(tokens))
        {
            return false;
        }
        if (!grammar.IsUniversal)
        {
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i] is CssTokenValue { Token: { Type: CssTokenType.Dimension } token } item
                    && AsciiCase.Lowercase(token.Unit) is var unit && unit != token.Unit)
                {
                    tokens[i] = item with { Token = token with { Unit = unit } };
                }
            }
        }
        if (!grammar.IsUniversal && CssRandom.Contains(tokens))
        {
            var bound = TreeCounting.BindTokens(CssRandom.Index(tokens, ref randoms), element);
            if (customProperties.Identifiers is { } context)
            {
                context.ReadsSiblings = true;
            }
            output.AddRange(bound);
        }
        else
        {
            output.AddRange(tokens);
        }
        return true;
    }

    // CSS Values 5 §8.7.2. A reference passes on taint for its whole result.
    // A literal URL next to an attr() in a declaration stays independent.
    private static void MarkAttributeValues(List<CssComponentValue> values, int start)
    {
        for (var i = start; i < values.Count; i++)
        {
            if (!values[i].AttributeTainted)
            {
                values[i] = values[i] with { AttributeTainted = true };
            }
        }
    }

    internal static bool HasAttributeValue(IReadOnlyList<CssComponentValue> values, int start = 0)
    {
        for (var i = start; i < values.Count; i++)
        {
            if (HasAttributeValue(values[i]))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasAttributeValue(CssComponentValue value) => value.AttributeTainted || value switch
    {
        CssFunction function => HasAttributeValue(function.Values),
        CssSimpleBlock block => HasAttributeValue(block.Values),
        _ => false,
    };

    // An image-set() option's resolution or MIME type can select a URL.
    // The image itself can contain an independent attr() color.
    private static bool HasAttributeDescriptor(IReadOnlyList<CssComponentValue> options)
    {
        var image = true;
        for (var i = 0; i < options.Count; i++)
        {
            switch (options[i])
            {
                case CssTokenValue { Token.Type: CssTokenType.Whitespace }:
                    continue;
                case CssTokenValue { Token.Type: CssTokenType.Comma }:
                    image = true;
                    continue;
            }
            if (!image && HasAttributeValue(options[i]))
            {
                return true;
            }
            image = false;
        }
        return false;
    }

    private static bool HasAttributeUrl(
        IReadOnlyList<CssComponentValue> values, bool inherited = false, bool stringIsUrl = false)
    {
        for (var i = 0; i < values.Count; i++)
        {
            var tainted = inherited || values[i].AttributeTainted;
            switch (values[i])
            {
                case CssTokenValue { Token.Type: CssTokenType.Url } when tainted:
                case CssTokenValue { Token.Type: CssTokenType.String } when tainted && stringIsUrl:
                case CssSimpleBlock block when HasAttributeUrl(block.Values, tainted):
                    return true;
                case CssFunction fn:
                    if ((fn.Name.Equals("url", StringComparison.OrdinalIgnoreCase)
                        || fn.Name.Equals("src", StringComparison.OrdinalIgnoreCase))
                        && (tainted || HasAttributeValue(fn.Values)))
                    {
                        return true;
                    }
                    var set = fn.Name.Equals("image-set", StringComparison.OrdinalIgnoreCase)
                        || fn.Name.Equals("-webkit-image-set", StringComparison.OrdinalIgnoreCase);
                    if ((set && HasAttributeDescriptor(fn.Values)) || HasAttributeUrl(fn.Values, tainted,
                        set || fn.Name.Equals("image", StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                    break;
            }
        }
        return false;
    }
}
