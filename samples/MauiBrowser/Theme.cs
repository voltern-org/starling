// SPDX-License-Identifier: Apache-2.0
using Microsoft.Maui.Controls.Shapes;

namespace Starling.Samples.MauiBrowser;

/// <summary>The dark "calm modern" tokens from the earlier Starling desktop shell.</summary>
internal static class Theme
{
    public static readonly Color Bg = Color.FromArgb("#18171a");
    public static readonly Color Surface = Color.FromArgb("#232225");
    public static readonly Color Sidebar = Color.FromArgb("#1c1b1e");
    public static readonly Color Selected = Color.FromArgb("#3a393e");
    public static readonly Color Hover = Color.FromRgba(255, 255, 255, 10);
    public static readonly Color Press = Color.FromRgba(255, 255, 255, 18);
    public static readonly Color Divider = Color.FromRgba(255, 255, 255, 20);
    public static readonly Color Hair = Color.FromRgba(255, 255, 255, 26);
    public static readonly Color DialogEdge = Color.FromRgba(255, 255, 255, 31);
    public static readonly Color Outline = Color.FromRgba(255, 255, 255, 36);
    public static readonly Color Strong = Color.FromRgba(255, 255, 255, 56);
    public static readonly Color Scrim = Color.FromRgba(0, 0, 0, 115);
    public static readonly Color Text = Color.FromArgb("#ececec");
    public static readonly Color TextSoft = Color.FromArgb("#d6d4d1");
    public static readonly Color Text2 = Color.FromArgb("#b8b6b3");

    // For small labels: Muted is below 4.5:1 contrast on Surface and Sidebar.
    public static readonly Color Caption = Color.FromArgb("#9a9894");
    public static readonly Color Mask = Color.FromArgb("#8d8b90");
    public static readonly Color Muted = Color.FromArgb("#82807c");
    public static readonly Color Faint = Color.FromArgb("#58565a");
    public static readonly Color Accent = Color.FromArgb("#7ec59e");
    public static readonly Color AccentBg = Color.FromRgba(126, 197, 158, 36);
    public static readonly Color AccentChipText = Color.FromArgb("#a6dbbd");
    public static readonly Color OnAccent = Color.FromArgb("#10241a");
    public static readonly Color SwitchOn = Color.FromArgb("#5fa37d");
    public static readonly Color SwitchOff = Color.FromArgb("#3d3c41");
    public static readonly Color Knob = Color.FromArgb("#f4f3f1");
    public static readonly Color Err = Color.FromArgb("#ef6f7a");
    public static readonly Color ErrSoft = Color.FromArgb("#ef8a93");
    public static readonly Color ErrText = Color.FromArgb("#f29aa2");
    public static readonly Color ErrFill = Color.FromRgba(239, 111, 122, 26);
    public static readonly Color ErrSelected = Color.FromRgba(239, 111, 122, 46);
    public static readonly Color ErrEdge = Color.FromRgba(239, 111, 122, 89);
    public static readonly Color ErrOutline = Color.FromRgba(239, 111, 122, 128);
    public static readonly Color WebBg = Colors.White;

    public const string Sans = "Geist";
    public const string Mono = "GeistMono";
}

/// <summary>Stroked path data on a square grid of <paramref name="Size"/> device-independent pixels, drawn at
/// that size.</summary>
internal sealed record Icon(string Data, double Size, double Stroke);

/// <summary>Chrome icons. Most are on a 16×16 grid, stroked at 1.5.</summary>
internal static class Icons
{
    public static readonly Icon Back = new("M9.5 3.5 5 8l4.5 4.5", 16, 1.5);
    public static readonly Icon Forward = new("M6.5 3.5 11 8l-4.5 4.5", 16, 1.5);
    public static readonly Icon Reload = new("M13 8a5 5 0 1 1-1.5-3.5M13 3v2h-2", 16, 1.5);
    public static readonly Icon Stop = new("M4.5 4.5h7v7h-7z", 16, 1.5);
    public static readonly Icon Lock = new("M4.5 7V5.5a3.5 3.5 0 0 1 7 0V7M3.5 7h9v6h-9z", 16, 1.5);
    public static readonly Icon Shield = new("M8 1.5 13 3v5c0 3-2.5 5.5-5 6.5C5.5 13.5 3 11 3 8V3l5-1.5Z", 16, 1.5);
    public static readonly Icon Copy = new("M5.5 5.5h7v7h-7zM10.5 3.5h-7v7", 16, 1.5);
    public static readonly Icon Check = new("M3.5 8.5 6.5 11.5 12.5 4.5", 16, 1.5);
    public static readonly Icon Close = new("M4.5 4.5l7 7M11.5 4.5l-7 7", 16, 1.5);
    public static readonly Icon Chevron = new("M4.5 2.625 7.875 6 4.5 9.375", 12, 1.35);
    public static readonly Icon Warning = new("M11 3.438 19.25 17.875H2.75Z M11 8.938v4.125 M11 15.538v0.138", 22, 1.925);

    // The Model Context Protocol logo, scaled from its 195-unit grid. Its ink is about as large as a 16 px icon.
    public static readonly Icon Mcp = new(
        "M2.564 10.036L9.526 3.074C10.488 2.113 12.046 2.113 13.007 3.074V3.074C13.969 4.035 13.969 5.594 13.007 6.555"
        + "L7.75 11.813M7.822 11.741L13.007 6.555C13.969 5.594 15.527 5.594 16.489 6.555L16.525 6.591"
        + "C17.486 7.553 17.486 9.111 16.525 10.072L10.228 16.369C9.908 16.69 9.908 17.209 10.228 17.53L11.521 18.823"
        + "M11.267 4.814L6.118 9.964C5.156 10.925 5.156 12.483 6.118 13.445V13.445C7.079 14.406 8.638 14.406 9.599 13.445"
        + "L14.748 8.296",
        20,
        1.538);

    public static Microsoft.Maui.Controls.Shapes.Path Make(Icon icon, Color stroke) => new()
    {
        Data = (Geometry)new PathGeometryConverter().ConvertFromInvariantString(icon.Data)!,
        Stroke = stroke,
        StrokeThickness = icon.Stroke,
        StrokeLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round,
        Aspect = Stretch.None,
        WidthRequest = icon.Size,
        HeightRequest = icon.Size,
        HorizontalOptions = LayoutOptions.Center,
        VerticalOptions = LayoutOptions.Center,
        InputTransparent = true,
    };
}
