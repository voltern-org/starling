// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Values;

/// <summary>A color value that still depends on style, such as currentcolor.</summary>
internal abstract record CssColorExpression : CssValue
{
    internal abstract CssValue Compute(CssResolutionContext? context = null, CssColor? currentColor = null);

    internal static bool IsColor(CssValue value) => value switch
    {
        CssColor or CssColorExpression or CssKeyword { Name: "currentcolor" } => true,
        CssKeyword keyword => SystemColors.TryGet(keyword.Name, out _),
        CssFunctionValue { Name: "light-dark", Arguments: [var light, var dark] } => IsColor(light) && IsColor(dark),
        _ => false,
    };

    internal static CssValue ResolveColor(CssValue value, CssResolutionContext? context, CssColor? currentColor)
    {
        if (context is not null && value is CssFunctionValue { Name: "light-dark" })
        {
            value = CssCalcResolver.Resolve(value, context);
        }
        return value switch
        {
            CssKeyword { Name: "currentcolor" } when currentColor is not null => currentColor,
            CssKeyword keyword when context is not null && SystemColors.TryGet(keyword.Name, context.DarkColorScheme, out var system)
                => system,
            CssColorExpression expression when context is not null || currentColor is not null => expression.Compute(context, currentColor),
            _ => value,
        };
    }

    // Named colors and hex notation can have only a byte representation.
    internal static double Alpha(CssColor color) => color.AlphaF == 1 && color.A != 255 ? color.A / 255d : color.AlphaF;

    // Contrast and blending work on the solid, displayable sRGB channels.
    // A missing channel is zero unless a color interpolation carries it.
    protected static (double R, double G, double B) SolidSrgb(CssColor color)
    {
        static double Present(double value) => double.IsNaN(value) ? 0 : value;
        var (a, b, c) = ColorParser.InterpolationComponents(color.Space, color);
        return GamutMapper.MapToSrgb(color.Space, Present(a), Present(b), Present(c));
    }
}
