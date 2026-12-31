// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;

namespace Starling.Css.Values;

public static partial class ColorParser
{
    /// <summary>Parse a CSS color. Only contextual colors read the style.
    /// Without an element, relative lengths cannot be resolved.</summary>
    public static CssColor? ResolveColor(IReadOnlyList<CssComponentValue> values,
        Func<(CssColor Current, bool Dark, CssResolutionContext? Lengths)>? getStyle = null)
    {
        var value = CssValueParser.Parse(values);
        if (value is CssColor absolute)
        {
            return absolute;
        }
        if (!CssColorExpression.IsColor(value))
        {
            return null;
        }

        var (current, dark, lengths) = getStyle?.Invoke() ?? (CssColor.Black, false, null);
        if (lengths is null && !CssValueParser.IsComputationallyIndependent(values))
        {
            return null;
        }
        var context = lengths ?? CssResolutionContext.Default;
        if (context.DarkColorScheme != dark)
        {
            context = context with { DarkColorScheme = dark };
        }
        return CssColorExpression.ResolveColor(value, context, current) as CssColor;
    }
}
