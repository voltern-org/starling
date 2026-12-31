// SPDX-License-Identifier: Apache-2.0

using Starling.Css.Properties;
using Starling.Css.Selectors;

namespace Starling.Css.Cascade;

/// <summary>CSS Pseudo 4 §§2–4 and CSS Lists 3 §3.1.1 restrict the
/// longhands a rule can set. The remaining properties inherit or take
/// their initial values through the ordinary cascade.</summary>
internal static class PseudoProperties
{
    [Flags]
    internal enum Set : byte
    {
        None = 0,
        FirstLine = 2,
        FirstLetter = 4,
        Highlight = 8,
        Marker = 16,
        Placeholder = 32,
    }

    private static readonly Set[] s_properties = BuildTable();
    internal static readonly PropertyId[] MarkerProperties = [.. PropertyRegistry.All.Where(static id => Allows(Set.Marker, id))];

    internal static Set RestrictedSet(PseudoElement? pseudo) => pseudo switch
    {
        PseudoElement.FirstLine => Set.FirstLine,
        PseudoElement.FirstLetter => Set.FirstLetter,
        PseudoElement.Marker => Set.Marker,
        PseudoElement.Placeholder => Set.Placeholder,
        PseudoElement.Selection or PseudoElement.Highlight or PseudoElement.GrammarError
            or PseudoElement.SpellingError or PseudoElement.SearchText or PseudoElement.TargetText => Set.Highlight,
        _ => Set.None,
    };

    internal static bool Allows(Set set, PropertyId property) => (s_properties[(int)property] & set) != 0;

    private static Set[] BuildTable()
    {
        var table = new Set[PropertyRegistry.All.Count];
        foreach (var property in PropertyRegistry.Ids)
        {
            table[(int)property] = ApplicableTo(PropertyRegistry.Name(property));
        }

        return table;
    }

    private static Set ApplicableTo(string name)
    {
#if STARLING_BLOOD_ENGINE
        // Bit 0 marks a valid result, including an empty set.
        if (Starling.Codecs.BloodNative.CssPseudoProperties(name) is > 0 and var flags)
        {
            return (Set)(flags & ~1);
        }
#endif
        const Set lineAndLetter = Set.FirstLine | Set.FirstLetter;
        const Set text = lineAndLetter | Set.Placeholder;
        return name switch
        {
            "color" or "text-shadow" or "text-decoration-skip-ink" => text | Set.Marker | Set.Highlight,
            _ when name.StartsWith("text-underline-", StringComparison.Ordinal) => text | Set.Marker | Set.Highlight,
            "background-color" => text | Set.Highlight,
            _ when name.StartsWith("text-decoration", StringComparison.Ordinal) => text | Set.Highlight,
            "line-height" => lineAndLetter | Set.Marker,
            "text-transform" or "word-spacing" or "letter-spacing" or "text-justify"
                or "text-autospace" or "text-spacing-trim" => text | Set.Marker,
            _ when name.StartsWith("font-", StringComparison.Ordinal)
                || name.StartsWith("animation-", StringComparison.Ordinal)
                || name.StartsWith("text-emphasis-", StringComparison.Ordinal) => text | Set.Marker,
            "opacity" or "ruby-position" => text,
            _ when name.StartsWith("background-", StringComparison.Ordinal) => text,
            "vertical-align" or "alignment-baseline" or "dominant-baseline" => lineAndLetter,
            _ when name.StartsWith("baseline-", StringComparison.Ordinal) => lineAndLetter,
            "border-collapse" or "border-spacing" => Set.None,
            "float" or "box-shadow" => Set.FirstLetter,
            _ when name.StartsWith("margin-", StringComparison.Ordinal)
                || name.StartsWith("padding-", StringComparison.Ordinal)
                || name.StartsWith("border-", StringComparison.Ordinal)
                || name.StartsWith("initial-letter", StringComparison.Ordinal) => Set.FirstLetter,
            "fill" or "stroke" or "stroke-width" => Set.Highlight,
            // CSSWG #5265 permits the counter properties in ::marker.
            "counter-increment" or "counter-reset" or "counter-set" => Set.Marker,
            "text-combine-upright" or "direction" or "unicode-bidi" or "content" or "quotes" or "hyphens"
                or "line-break" or "overflow-wrap" or "tab-size" or "text-indent" or "word-break" or "cursor" => Set.Marker,
            _ when name.StartsWith("transition-", StringComparison.Ordinal)
                || name.StartsWith("white-space", StringComparison.Ordinal)
                || name.StartsWith("text-wrap", StringComparison.Ordinal) => Set.Marker,
            _ => Set.None,
        };
    }
}
