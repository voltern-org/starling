// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;

namespace Starling.Css.Parser;

internal static class AtRuleNames
{
    internal static readonly FrozenSet<string> TopLevelBlocks = FrozenSet.ToFrozenSet(
    [
        "media", "supports", "container", "layer", "scope", "starting-style",
        "keyframes", "-webkit-keyframes", "font-face", "font-feature-values", "font-palette-values", "property", "counter-style",
        "view-transition", "page", "function", "position-try",
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> OtherRules = FrozenSet.ToFrozenSet(
    [
        "import", "namespace",
        "annotation", "ornaments", "stylistic", "swash", "character-variant", "styleset",
        "top-left-corner", "top-left", "top-center", "top-right", "top-right-corner",
        "bottom-left-corner", "bottom-left", "bottom-center", "bottom-right", "bottom-right-corner",
        "left-top", "left-middle", "left-bottom", "right-top", "right-middle", "right-bottom",
    ], StringComparer.OrdinalIgnoreCase);

    // CSS Conditional 5 §2.1.2. The rule need only be accepted in one
    // legal context. @charset is an encoding declaration, never an at-rule.
    internal static bool IsSupported(string name) => TopLevelBlocks.Contains(name) || OtherRules.Contains(name);
}
