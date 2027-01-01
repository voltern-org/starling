// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Paint.DisplayList;
using LayoutBox = Starling.Layout.Box.Box;

namespace Starling.Engine;

/// <summary>Where the open picker of a drop-down select sits in the viewport, which rows it shows, and what it
/// paints. Like Chrome's picker, it opens below the select, or above it when there is more room there, shows at most
/// 20 rows of the select's line height, is at least as wide as the select, and stays inside the viewport. Its rows
/// are drawn, not laid out, so a select with many options costs one label measure per option on its first open and
/// a few rows per frame after.</summary>
internal sealed class SelectPickerLayout
{
    private const int MaxRows = 20;
    private const double BorderWidth = 1;
    private const double TextInset = 4;
    private const double GroupIndent = 16;

    private static readonly CssColor BorderColor = new(118, 118, 118);
    private static readonly CssColor Background = new(255, 255, 255);
    private static readonly CssColor HighlightBackground = new(30, 144, 255);
    private static readonly CssColor HighlightText = new(255, 255, 255);
    private static readonly CssColor DisabledText = new(109, 109, 109);

    private static readonly ConditionalWeakTable<Element, Measured> Cache = [];

    private readonly Measured _measured;

    private SelectPickerLayout(SelectPicker.Open state, Measured measured, Rect bounds, int firstRow, int visibleRows, CssColor textColor)
    {
        State = state;
        _measured = measured;
        Bounds = bounds;
        FirstRow = firstRow;
        VisibleRows = visibleRows;
        TextColor = textColor;
    }

    /// <summary>The picker state this layout shows.</summary>
    public SelectPicker.Open State { get; }

    /// <summary>The rows: each option and each optgroup label of the select, in tree order.</summary>
    public IReadOnlyList<Element> Rows => _measured.Rows;

    /// <summary>The picker's border box in viewport coordinates.</summary>
    public Rect Bounds { get; }

    /// <summary>The index of the row at the top.</summary>
    public int FirstRow { get; }

    /// <summary>How many rows fit in the picker.</summary>
    public int VisibleRows { get; }

    public double RowHeight => _measured.RowHeight;

    private CssColor TextColor { get; }

    /// <summary>True when the viewport point is on the picker.</summary>
    public bool Contains(double x, double y)
        => x >= Bounds.X && x < Bounds.X + Bounds.Width && y >= Bounds.Y && y < Bounds.Y + Bounds.Height;

    /// <summary>The index of the row under a viewport point, or -1 off the rows.</summary>
    public int RowAt(double x, double y)
    {
        if (!Contains(x, y))
        {
            return -1;
        }

        var row = FirstRow + (int)Math.Floor((y - Bounds.Y - BorderWidth) / RowHeight);
        return y < Bounds.Y + BorderWidth || row < FirstRow || row >= Math.Min(Rows.Count, FirstRow + VisibleRows) ? -1 : row;
    }

    /// <summary>The enabled option under a viewport point, or null.</summary>
    public Element? OptionAt(double x, double y)
        => RowAt(x, y) is >= 0 and var row && Rows[row] is { LocalName: "option" } option && !HtmlFormControls.IsOptionDisabled(option)
            ? option
            : null;

    /// <summary>The first row that keeps <paramref name="row"/> in view, starting from the current one.</summary>
    public int FirstRowShowing(int row)
        => row < FirstRow ? row : row >= FirstRow + VisibleRows ? row - VisibleRows + 1 : FirstRow;

    /// <summary>The index of <paramref name="element"/> in <see cref="Rows"/>, or -1.</summary>
    public int RowOf(Element? element)
    {
        if (element is null)
        {
            return -1;
        }

        return _measured.Index.TryGetValue(element, out var index) ? index : -1;
    }

    /// <summary>The items that paint the picker over a frame whose viewport starts at page point
    /// (<paramref name="pageX"/>, <paramref name="pageY"/>).</summary>
    public IReadOnlyList<DisplayItem> Paint(double pageX, double pageY)
    {
        var outer = new Rect(Bounds.X + pageX, Bounds.Y + pageY, Bounds.Width, Bounds.Height);
        var inner = new Rect(outer.X + BorderWidth, outer.Y + BorderWidth, outer.Width - (2 * BorderWidth), outer.Height - (2 * BorderWidth));
        var items = new List<DisplayItem>((VisibleRows * 2) + 5)
        {
            new FillRect(outer, BorderColor, FillRectPixelAlignment.SnapToDevicePixels),
            new FillRect(inner, Background, FillRectPixelAlignment.SnapToDevicePixels),
            new PushClip(inner, CornerRadii.None),
        };
        var last = Math.Min(Rows.Count, FirstRow + VisibleRows);
        for (var row = FirstRow; row < last; row++)
        {
            var element = Rows[row];
            var top = inner.Y + ((row - FirstRow) * RowHeight);
            var highlighted = ReferenceEquals(element, State.Highlighted);
            if (highlighted)
            {
                items.Add(new FillRect(new Rect(inner.X, top, inner.Width, RowHeight), HighlightBackground, FillRectPixelAlignment.SnapToDevicePixels));
            }

            var label = _measured.Labels[row];
            if (label.Length == 0)
            {
                continue;
            }

            var group = element.LocalName == "optgroup";
            var indent = !group && element.ParentElement is { LocalName: "optgroup" } ? GroupIndent : 0;
            items.Add(new DrawText
            {
                Text = label,
                X = inner.X + TextInset + indent,
                BaselineY = top + _measured.Baseline,
                FontSize = _measured.Font.Size,
                Color = highlighted ? HighlightText
                    : group || !HtmlFormControls.IsOptionDisabled(element) ? TextColor
                    : DisabledText,
                Font = group ? _measured.GroupFont : _measured.Font.Spec,
            });
        }

        items.Add(PopClip.Instance);
        return items;
    }

    /// <summary>The layout of <paramref name="page"/>'s open picker, or null when no picker is open or its select has
    /// no box.</summary>
    public static SelectPickerLayout? Of(LaidOutPage page)
    {
        if (HtmlSelectPicker.Of(page.Document) is not SelectPicker.Open open || FindBox(page.Root, open.Select) is not { Style: { } style } box)
        {
            return null;
        }

        var geometry = new BoxGeometry(page.ScrollState, false);
        var select = geometry.ToViewport(box, new Rect(0, 0, box.Frame.Width, box.Frame.Height));
        var measured = Measure(page, open.Select, style);
        var viewportWidth = page.Viewport.Width;
        var viewportHeight = page.Viewport.Height;
        var width = Math.Min(viewportWidth, Math.Max(select.Width, measured.LabelWidth + (2 * TextInset) + (2 * BorderWidth)));
        var wanted = Math.Max(1, Math.Min(MaxRows, measured.Rows.Count));
        var below = viewportHeight - (select.Y + select.Height);
        var above = select.Y;
        var fullHeight = (wanted * measured.RowHeight) + (2 * BorderWidth);
        var placeBelow = fullHeight <= below || below >= above;
        var room = placeBelow ? below : above;
        var rows = Math.Max(1, Math.Min(wanted, (int)Math.Floor((room - (2 * BorderWidth)) / measured.RowHeight)));
        var height = (rows * measured.RowHeight) + (2 * BorderWidth);
        var x = Math.Max(0, Math.Min(select.X, viewportWidth - width));
        var y = placeBelow ? select.Y + select.Height : select.Y - height;
        var firstRow = Math.Clamp(open.FirstRow, 0, Math.Max(0, measured.Rows.Count - rows));
        return new SelectPickerLayout(open, measured, new Rect(x, y, width, height), firstRow, rows, style.GetColor(PropertyId.Color));
    }

    private static LayoutBox? FindBox(LayoutBox root, Element element)
    {
        var pending = new Stack<LayoutBox>();
        pending.Push(root);
        while (pending.TryPop(out var box))
        {
            if (ReferenceEquals(box.Element, element))
            {
                return box;
            }

            for (var i = box.Children.Count - 1; i >= 0; i--)
            {
                pending.Push(box.Children[i]);
            }
        }

        return null;
    }

    // The rows, labels and font metrics of a select, kept until its document mutates or its font changes. Label
    // widths outlive a mutation, since opening the picker is one: a new version measures only labels it has not seen.
    private static Measured Measure(LaidOutPage page, Element select, Starling.Css.Cascade.ComputedStyle style)
    {
        var font = new MeasuredFont(
            FontSpec.FromStyle(style),
            style.Get(PropertyId.FontSize) is CssLength size ? size.Value : 16,
            style.Get(PropertyId.LineHeight) is CssLength line ? line.Value : null);
        var version = page.Document.MutationVersion;
        Cache.TryGetValue(select, out var kept);
        if (kept is not null && kept.Version == version && kept.Font == font && ReferenceEquals(kept.Document, page.Document))
        {
            return kept;
        }

        var widths = kept is not null && kept.Font == font ? kept.Widths : new Dictionary<(string, bool), double>();
        var measurer = page.Services.CreateMeasurer(page.WebFonts);
        using var lifetime = measurer as IDisposable;
        var rows = HtmlSelectPicker.Rows(select);
        var labels = new string[rows.Count];
        var index = new Dictionary<Element, int>(rows.Count, ReferenceEqualityComparer.Instance);
        var groupFont = font.Spec with { Selection = font.Spec.Selection with { Weight = 700 } };
        var widest = 0d;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            index[row] = i;
            var group = row.LocalName == "optgroup";
            var label = group ? row.GetAttribute("label") ?? string.Empty : HtmlFormControls.OptionLabel(row);
            labels[i] = label;
            if (label.Length == 0)
            {
                continue;
            }

            if (!widths.TryGetValue((label, group), out var width))
            {
                width = measurer.MeasureWidth(label, font.Size, group ? groupFont : font.Spec);
                widths[(label, group)] = width;
            }

            var indent = !group && row.ParentElement is { LocalName: "optgroup" } ? GroupIndent : 0;
            widest = Math.Max(widest, indent + width);
        }

        var normal = measurer.NormalLineHeight(font.Size, font.Spec);
        var rowHeight = Math.Ceiling(font.LineHeight ?? normal);
        var measured = new Measured
        {
            Document = page.Document,
            Version = version,
            Font = font,
            GroupFont = groupFont,
            Rows = rows,
            Labels = labels,
            Index = index,
            Widths = widths,
            LabelWidth = Math.Ceiling(widest),
            RowHeight = rowHeight,
            Baseline = measurer.Baseline(font.Size, font.Spec, rowHeight),
        };
        Cache.AddOrUpdate(select, measured);
        return measured;
    }

    // The font a select's picker draws its rows in. A null line height is normal.
    private readonly record struct MeasuredFont(FontSpec Spec, double Size, double? LineHeight);

    private sealed class Measured
    {
        public required Document Document { get; init; }

        public required int Version { get; init; }

        public required MeasuredFont Font { get; init; }

        public required FontSpec GroupFont { get; init; }

        public required IReadOnlyList<Element> Rows { get; init; }

        public required string[] Labels { get; init; }

        public required Dictionary<Element, int> Index { get; init; }

        // The width of each label seen in this font, by its text and whether it is a group label.
        public required Dictionary<(string Label, bool Group), double> Widths { get; init; }

        public required double LabelWidth { get; init; }

        public required double RowHeight { get; init; }

        public required double Baseline { get; init; }
    }
}
