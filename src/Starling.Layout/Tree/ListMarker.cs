using Starling.Css.Cascade;
using Starling.Css.CounterStyle;
using Starling.Layout.Box;

namespace Starling.Layout.Tree;

/// <summary>
/// CSS Lists 3 §3: the content of a list item's marker for a
/// <c>list-style-type</c> counter style and ordinal.
/// </summary>
internal static class ListMarker
{
    /// <summary>
    /// The marker for <paramref name="listStyleType"/> at
    /// <paramref name="ordinal"/>, or null for <c>none</c>. <c>disc</c>,
    /// <c>circle</c> and <c>square</c> are shapes; any other name renders
    /// through <paramref name="styles"/> with its prefix and suffix, and an
    /// undefined name renders as <c>decimal</c> (css-counter-styles-3 §1).
    /// </summary>
    public static MarkerContent? Render(string listStyleType, int ordinal, CounterStyleResolver styles, ComputedStyle? style = null)
    {
        var type = listStyleType.Trim().ToLowerInvariant();
        switch (type)
        {
            case "none":
                return null;
            case "disc":
                return new MarkerContent.Symbol(MarkerSymbol.Disc);
            case "circle":
                return new MarkerContent.Symbol(MarkerSymbol.Circle);
            case "square":
                return new MarkerContent.Symbol(MarkerSymbol.Square);
        }

        // Author counter style names are case-sensitive.
        return new MarkerContent.Text(styles.Render(listStyleType, ordinal, style));
    }
}
