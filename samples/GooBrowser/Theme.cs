// SPDX-License-Identifier: Apache-2.0
using Goo;

namespace Starling.Samples.GooBrowser;

internal static class Theme
{
    public static readonly Color Bg = Color.Parse("#18171a");
    public static readonly Color Surface = Color.Parse("#232225");
    public static readonly Color Hover = Color.Rgba(255, 255, 255, 10);
    public static readonly Color Press = Color.Rgba(255, 255, 255, 18);
    public static readonly Color Text = Color.Parse("#ececec");
    public static readonly Color Faint = Color.Parse("#58565a");
    public static readonly Color Accent = Color.Parse("#7ec59e");
    public static readonly Color Err = Color.Parse("#ef6f7a");

    public static readonly Style Toolbar = new()
    {
        FlexShrink = 0,
        AlignItems = AlignItems.Center,
        Padding = 8,
        Gap = 6,
        BackgroundColor = Bg,
        Color = Text,
        FontSize = 14,
    };

    public static readonly Style Button = new()
    {
        Width = 32,
        Height = 32,
        FlexShrink = 0,
        AlignItems = AlignItems.Center,
        JustifyContent = JustifyContent.Center,
        BorderRadius = 6,
        FontSize = 18,
        Color = Text,
    };

    public static readonly Style ButtonHover = new() { BackgroundColor = Hover };

    public static readonly Style ButtonPress = new() { BackgroundColor = Press };

    public static readonly Style ButtonDisabled = new() { Color = Faint };

    public static readonly Style Address = new()
    {
        FlexGrow = 1,
        MinWidth = 0,
        Height = 32,
        Padding = new Edges(6, 12),
        BorderRadius = 16,
        BackgroundColor = Surface,
        Color = Text,
    };

    public static readonly Style AddressFocus = new() { OutlineWidth = 1, OutlineColor = Accent };

    public static readonly Style Error = new()
    {
        FlexShrink = 0,
        Padding = new Edges(6, 12),
        BackgroundColor = Surface,
        Color = Err,
        FontSize = 13,
    };
}
