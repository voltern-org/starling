// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Url;

namespace Starling.Css.Cascade;

/// <summary>CSS Values 4 §4.5.1. Resolve URLs in the cascade without changing
/// the specified value that the rule or style attribute exposes.</summary>
internal static class ComputedUrls
{
    // An imported rule already has its own base. A variable can supply a URL
    // later, relative to the sheet that reads it (CSS Variables 1 §2).
    internal static CssDeclaration WithBase(CssDeclaration declaration, Url.Url baseUrl)
    {
        if (declaration.BaseUrl is not null || !UsesBase(declaration.Value))
        {
            return declaration;
        }

        var values = declaration.Value;
        if (declaration.Name.StartsWith("--", StringComparison.Ordinal))
        {
            // A registered custom property computes from the token list alone.
            var text = values is SourcedComponentValues sourced ? sourced.Text : ComputedStyle.SerializeCustomProperty(values);
            values = new SourcedComponentValues(values, text) { BaseUrl = baseUrl };
        }

        return declaration with { BaseUrl = baseUrl, Value = values };
    }

    private static bool UsesBase(IReadOnlyList<CssComponentValue> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            switch (values[i])
            {
                case CssTokenValue { Token.Type: CssTokenType.Url }:
                case CssFunction function when function.Name.Equals("url", StringComparison.OrdinalIgnoreCase)
                    || function.Name.Equals("src", StringComparison.OrdinalIgnoreCase)
                    || function.Name.Equals("image-set", StringComparison.OrdinalIgnoreCase)
                    || function.Name.Equals("-webkit-image-set", StringComparison.OrdinalIgnoreCase)
                    || CssValueParser.IsSubstitutionFunction(function.Name) || UsesBase(function.Values):
                case CssSimpleBlock block when UsesBase(block.Values):
                    return true;
            }
        }

        return false;
    }

    internal static CssValue Resolve(CssValue value, Element? element, Url.Url? source = null)
    {
        switch (value)
        {
            case CssUrl { Value: { Length: > 0 } text } url when text[0] != '#':
                var baseUrl = source ?? element?.OwnerDocument?.BaseUrl;
                if (baseUrl is not null && UrlParser.Parse(text, baseUrl) is { IsOk: true } parsed
                    && parsed.Value.ToString() is var absolute && absolute != text)
                {
                    return new CssUrl(absolute);
                }

                return url;
            case CssValueList list:
                return ResolveItems(list.Values, element, source, imageSet: false) is { } items ? new CssValueList(items) : list;
            case CssFunctionValue function:
                var imageSet = function.Name is "image-set" or "-webkit-image-set";
                return ResolveItems(function.Arguments, element, source, imageSet) is { } args ? function with { Arguments = args } : function;
            default:
                return value;
        }
    }

    private static CssValue[]? ResolveItems(IReadOnlyList<CssValue> values, Element? element, Url.Url? source, bool imageSet)
    {
        CssValue[]? changed = null;
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i];
            // CSS Images 4 §2.4. A string at the start of an image-set option
            // stands for a URL. A string in type() is a MIME type.
            var resolved = imageSet && value is CssValueList option
                ? ResolveOption(option, element, source)
                : Resolve(imageSet && value is CssString text ? new CssUrl(text.Value) : value, element, source);
            if (!ReferenceEquals(value, resolved))
            {
                (changed ??= [.. values])[i] = resolved;
            }
        }

        return changed;
    }

    private static CssValue ResolveOption(CssValueList option, Element? element, Url.Url? source)
    {
        if (option.Values is not [CssString text, ..])
        {
            return Resolve(option, element, source);
        }

        CssValue[] items = [.. option.Values];
        items[0] = Resolve(new CssUrl(text.Value), element, source);
        return new CssValueList(items);
    }
}
