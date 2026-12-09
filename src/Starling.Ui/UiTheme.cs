// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Starling.Common.Text;
using Starling.Css.Values;
using Starling.Layout.Text;

namespace Starling.Ui;

/// <summary>The one fixed light look of a view: colors, fonts and metrics in CSS px.</summary>
internal static class UiTheme
{
    public const double ViewPadding = 12;
    public const double Gap = 8;

    public const double SectionPadding = 10;
    public const double SectionRadius = 8;

    public const double ButtonHeight = 30;
    public const double ButtonPadding = 12;
    public const double ControlRadius = 6;

    public const double FieldLabelGap = 4;
    public const double FieldBoxHeight = 30;
    public const double FieldInset = 8;
    public const double CaretWidth = 1;

    public const double ListItemHeight = 36;
    public const double ListItemDetailHeight = 52;
    public const double ListItemInset = 8;
    public const double DetailGap = 2;

    public const double ErrorHeight = 32;
    public const double ErrorInset = 10;

    // The height a scroll container takes where it cannot fill: in a row or in another scroll container.
    public const double ScrollNaturalHeight = 120;
    public const double ScrollbarWidth = 4;
    public const double ScrollbarInset = 2;
    public const double ScrollbarMinThumb = 16;

    public const double FocusWidth = 2;
    public const double FocusOutset = 2;

    public const double TitleSize = 15;
    public const double BodySize = 13;
    public const double CaptionSize = 11;

    public const double TitleLine = 20;
    public const double BodyLine = 18;
    public const double CaptionLine = 16;

    public static double LineHeight(TextRole role) => role switch
    {
        TextRole.Body => BodyLine,
        TextRole.Title => TitleLine,
        TextRole.Caption => CaptionLine,
        _ => throw new UnreachableException(),
    };

    // Static instances let FontSpec equality and the measurer's cache match by reference.
    public static readonly FontSpec Regular = FontSpec.Default;
    public static readonly FontSpec Semibold = new(["sans-serif"], new FontSelection(600f, 100f, FontStyleRequest.Normal), Array.Empty<FontVariation>());

    public static readonly CssColor Background = new(255, 255, 255);
    public static readonly CssColor Ink = new(17, 24, 39);
    public static readonly CssColor Muted = new(107, 114, 128);
    public static readonly CssColor Border = new(209, 213, 219);
    public static readonly CssColor Separator = new(229, 231, 235);
    public static readonly CssColor FieldFill = new(255, 255, 255);
    public static readonly CssColor Selection = new(191, 219, 254);
    public static readonly CssColor Caret = new(17, 24, 39);
    public static readonly CssColor Focus = new(37, 99, 235);
    public static readonly CssColor Scrollbar = new(156, 163, 175);

    public static readonly CssColor NormalFill = new(243, 244, 246);
    public static readonly CssColor PrimaryFill = new(37, 99, 235);
    public static readonly CssColor DestructiveFill = new(220, 38, 38);
    public static readonly CssColor OnColor = new(255, 255, 255);

    public static readonly CssColor ErrorFill = new(254, 226, 226);
    public static readonly CssColor ErrorInk = new(153, 27, 27);
}
