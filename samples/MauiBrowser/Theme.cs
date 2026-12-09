// SPDX-License-Identifier: Apache-2.0
using Microsoft.Maui.Controls.Shapes;

namespace Starling.Samples.MauiBrowser;

/// <summary>The dark "calm modern" tokens from the earlier Starling desktop shell.</summary>
internal static class Theme
{
    public static readonly Color Bg = Color.FromArgb("#18171a");
    public static readonly Color Surface = Color.FromArgb("#232225");
    public static readonly Color Hover = Color.FromRgba(255, 255, 255, 10);
    public static readonly Color Press = Color.FromRgba(255, 255, 255, 18);
    public static readonly Color Hair = Color.FromRgba(255, 255, 255, 26);
    public static readonly Color Strong = Color.FromRgba(255, 255, 255, 56);
    public static readonly Color Text = Color.FromArgb("#ececec");
    public static readonly Color Text2 = Color.FromArgb("#b8b6b3");
    public static readonly Color Muted = Color.FromArgb("#82807c");
    public static readonly Color Faint = Color.FromArgb("#58565a");
    public static readonly Color Accent = Color.FromArgb("#7ec59e");
    public static readonly Color AccentBg = Color.FromRgba(126, 197, 158, 36);
    public static readonly Color Err = Color.FromArgb("#ef6f7a");
    public static readonly Color WebBg = Colors.White;

    public const string Sans = "Geist";
    public const string Mono = "GeistMono";
}

/// <summary>Chrome icons as path data on a 16×16 grid, stroked at 1.5.</summary>
internal static class Icons
{
    public const string Back = "M9.5 3.5 5 8l4.5 4.5";
    public const string Forward = "M6.5 3.5 11 8l-4.5 4.5";
    public const string Reload = "M13 8a5 5 0 1 1-1.5-3.5M13 3v2h-2";
    public const string Stop = "M4.5 4.5h7v7h-7z";
    public const string Lock = "M4.5 7V5.5a3.5 3.5 0 0 1 7 0V7M3.5 7h9v6h-9z";
    public const string Shield = "M8 1.5 13 3v5c0 3-2.5 5.5-5 6.5C5.5 13.5 3 11 3 8V3l5-1.5Z";
    public const string Agent = "M4 2.5 12.5 7 8.8 8.3 7.5 12Z";
    public const string Copy = "M5.5 5.5h7v7h-7zM10.5 3.5h-7v7";

    public static Microsoft.Maui.Controls.Shapes.Path Make(string data, Color stroke) => new()
    {
        Data = (Geometry)new PathGeometryConverter().ConvertFromInvariantString(data)!,
        Stroke = stroke,
        StrokeThickness = 1.5,
        StrokeLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round,
        Aspect = Stretch.None,
        WidthRequest = 16,
        HeightRequest = 16,
        HorizontalOptions = LayoutOptions.Center,
        VerticalOptions = LayoutOptions.Center,
        InputTransparent = true,
    };
}
