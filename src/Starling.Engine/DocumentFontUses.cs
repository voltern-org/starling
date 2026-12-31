// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout.Text;
using Starling.Layout.Tree;
using Starling.Paint;

namespace Starling.Engine;

/// <summary>
/// The fonts the rendered text of a document asks for, from a cascade-only
/// pass, so the engine downloads only the <c>@font-face</c> faces that text
/// draws with (CSS Fonts 4 §4.8: a face loads when content needs it).
/// </summary>
internal static class DocumentFontUses
{
    // List markers draw digits, letters and bullets the markup does not hold.
    private const string MarkerText = "0123456789.)abcdefghijklmnopqrstuvwxyz•◦▪";

    /// <summary>The font requests of the text in <paramref name="document"/>,
    /// each with the code points it draws.</summary>
    public static IReadOnlyList<FontUse> Collect(Document document, StyleEngine style)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(style);

        var uses = new Dictionary<FontSpec, HashSet<int>?>();
        if (document.DocumentElement is { } root)
        {
            Walk(root, style, new CascadeCache(), uses, parentBox: null, canHaveInlineBoxes: true);
        }

        var result = new List<FontUse>(uses.Count);
        foreach (var (spec, codePoints) in uses)
        {
            result.Add(new FontUse(spec, codePoints));
        }

        return result;
    }

    private static void Walk(Element element, StyleEngine engine, CascadeCache cache, Dictionary<FontSpec, HashSet<int>?> uses,
        ComputedStyle? parentBox, bool canHaveInlineBoxes)
    {
        var computed = engine.Compute(element, context: null, cache);
        var display = (computed.Get(PropertyId.Display) as CssKeyword)?.Name ?? "inline";
        if (display == "none")
        {
            return;
        }

        var spec = FontSpec.FromStyle(computed);
        if (element.LocalName is "input" or "textarea" or "select" or "option" or "button")
        {
            // Form control values and placeholders are not text nodes.
            AddUnknown(uses, spec);
        }

        if (computed.Get(PropertyId.Display) is CssKeyword { Name: "list-item" })
        {
            AddText(uses, spec, MarkerText);
        }

        var empty = true;
        foreach (var pseudo in (ReadOnlySpan<PseudoElement>)[PseudoElement.Before, PseudoElement.After])
        {
            if (engine.ComputeGeneratedPseudoElement(element, pseudo, computed) is { } generated)
            {
                empty = false;
                AddUnknown(uses, FontSpec.FromStyle(generated));
            }
        }

        var generatesBoxes = canHaveInlineBoxes && (display == "contents" ||
            (BoxTreeBuilder.ReplacedTag(element) is null && !BoxTreeBuilder.ReplacesControlChildren(element)));
        var childParent = display == "contents" ? parentBox : computed;
        foreach (var child in FlatTree.Children(element))
        {
            switch (child)
            {
                case Text text when text.Data.Length > 0:
                    empty = false;
                    if (!string.IsNullOrWhiteSpace(text.Data))
                    {
                        AddText(uses, spec, text.Data);
                    }
                    break;
                case Element childElement:
                    empty = false;
                    Walk(childElement, engine, cache, uses, childParent, generatesBoxes);
                    break;
            }
        }

        // PlaceEmptyAnchor reads the primary font's ascent and descent even when no glyph is drawn.
        if (empty && generatesBoxes && parentBox is not null && display == "inline"
            && element.Namespace == Element.HtmlNamespace && element.LocalName is not ("br" or "wbr")
            && BoxTreeBuilder.IsInlineLevelBox(display, computed, BoxTreeBuilder.EstablishesFlexOrGridItems(parentBox)))
        {
            AddText(uses, spec, " ");
        }
    }

    private static void AddUnknown(Dictionary<FontSpec, HashSet<int>?> uses, FontSpec spec) => uses[spec] = null;

    private static void AddText(Dictionary<FontSpec, HashSet<int>?> uses, FontSpec spec, string text)
    {
        if (!uses.TryGetValue(spec, out var codePoints))
        {
            // The first available font is the face that holds the space.
            codePoints = [' '];
            uses[spec] = codePoints;
        }

        if (codePoints is null)
        {
            return;
        }

        foreach (var rune in text.EnumerateRunes())
        {
            // text-transform can draw the other case of a letter.
            codePoints.Add(rune.Value);
            codePoints.Add(Rune.ToUpperInvariant(rune).Value);
            codePoints.Add(Rune.ToLowerInvariant(rune).Value);
        }
    }
}
