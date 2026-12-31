// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Tokenizer;
using Starling.Dom;

namespace Starling.Css.Media;

[Flags]
internal enum SupportedColorSchemes : byte
{
    Normal = 0,
    Light = 1,
    Dark = 2,
}

// HTML §4.2.5.1. Only the first valid metadata value in the document
// tree applies. Sheet invalidation also tracks changes to these elements.
internal sealed class DocumentColorSchemes
{
    private static readonly ConditionalWeakTable<Document, DocumentColorSchemes> Documents = new();
    private int _version = -1;
    private SupportedColorSchemes _schemes;

    internal static SupportedColorSchemes For(Document document)
    {
        var cached = Documents.GetValue(document, static _ => new DocumentColorSchemes());
        if (cached._version != document.StyleSheetVersion)
        {
            cached._schemes = Read(document);
            cached._version = document.StyleSheetVersion;
        }
        return cached._schemes;
    }

    private static SupportedColorSchemes Read(Document document)
    {
        for (var node = document.FirstChild; node is not null; node = node.NextInSubtree(document))
        {
            if (node is not Element meta || !HtmlMetaElements.IsColorScheme(meta)
                || meta.GetAttribute("content") is not { Length: > 0 } content)
            {
                continue;
            }

            var tokens = new CssParser(content).ParseComponentValueList();
            if (!PropertyGrammar.Matches("color-scheme", tokens))
            {
                continue;
            }

            var support = SupportedColorSchemes.Normal;
            foreach (var token in tokens)
            {
                if (token is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } })
                {
                    if (name.Equals("dark", StringComparison.OrdinalIgnoreCase))
                    {
                        support |= SupportedColorSchemes.Dark;
                    }
                    else if (name.Equals("light", StringComparison.OrdinalIgnoreCase))
                    {
                        support |= SupportedColorSchemes.Light;
                    }
                }
            }
            return support;
        }
        return SupportedColorSchemes.Normal;
    }
}
