// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;
using Starling.Engine.Accessibility;

namespace Starling.Headless.Browse;

/// <summary>What a row is and what activating it does.</summary>
internal abstract record RowKind
{
    private RowKind()
    {
    }

    /// <summary>Nothing to activate.</summary>
    internal sealed record Text : RowKind
    {
        internal static readonly Text Instance = new();
    }

    /// <summary>Level is 1 to 6.</summary>
    internal sealed record Heading(int Level) : RowKind;

    internal sealed record Link : RowKind
    {
        internal static readonly Link Instance = new();
    }

    internal sealed record Button : RowKind
    {
        internal static readonly Button Instance = new();
    }

    /// <summary>A checkbox or radio button.</summary>
    internal sealed record Toggle(bool Checked) : RowKind;

    /// <summary>A text control whose value the driver can replace.</summary>
    internal sealed record Field(string Value) : RowKind;
}

/// <summary>One line of the page outline, in document order. <c>Depth</c> starts at 0 below the document root.</summary>
internal sealed record OutlineRow(int Depth, AccessibilityRole Role, string Name, RowKind Kind)
{
    /// <summary>True when Enter or a click does something to the row.</summary>
    public bool IsActionable => Kind is RowKind.Link or RowKind.Button or RowKind.Toggle or RowKind.Field;

    /// <summary>The current text of a <see cref="RowKind.Field"/> row; empty for any other row.</summary>
    public string FieldText => Kind is RowKind.Field editable ? editable.Value : "";
}

// HttpStatus is null when the page did not come over HTTP.
internal sealed record PageOutline(string Title, string Url, IReadOnlyList<OutlineRow> Rows, int? HttpStatus);

internal abstract record DriveResult
{
    private DriveResult()
    {
    }

    /// <summary><paramref name="TakesText"/> is whether the focused element is a text control or editing host.</summary>
    internal sealed record Loaded(PageOutline Outline, bool TakesText) : DriveResult;

    internal sealed record Failed(string Message) : DriveResult;
}

/// <summary>How to move the page's scroll position before a picture is taken.</summary>
internal abstract record PictureScroll
{
    private PictureScroll()
    {
    }

    internal sealed record Stay : PictureScroll;

    /// <summary>Negative moves up.</summary>
    internal sealed record Lines(int Count) : PictureScroll;

    /// <summary>Negative moves up.</summary>
    internal sealed record Pages(int Count) : PictureScroll;

    internal sealed record Top : PictureScroll;

    internal sealed record Bottom : PictureScroll;

    /// <summary>Scrolls only when the outline row is outside the viewport.</summary>
    internal sealed record ToRow(int Row) : PictureScroll;
}

/// <summary>
/// The page's viewport at its current scroll position, <paramref name="Width"/>
/// by <paramref name="Height"/> device pixels painted at <paramref name="Scale"/> device
/// pixels per CSS pixel. <paramref name="Rgba"/> holds the rows from the top,
/// four bytes per pixel in red, green, blue, alpha order.
/// </summary>
internal sealed record PagePicture(byte[] Rgba, int Width, int Height, double Scale)
{
    public ViewportPoint ToViewport(PicturePoint point) => new(point.X / Scale, point.Y / Scale);
}

/// <summary>A point on a <see cref="PagePicture"/>, in its device pixels from the top left.</summary>
internal readonly record struct PicturePoint(double X, double Y);

/// <summary>A point in the page's viewport, in CSS pixels from its top left.</summary>
internal readonly record struct ViewportPoint(double X, double Y);

/// <summary>A UI Events <c>key</c> value, such as <c>a</c> or <c>ArrowLeft</c>, and the modifiers held with it.</summary>
internal readonly record struct PageKey(string Key, EventModifiers Modifiers);
