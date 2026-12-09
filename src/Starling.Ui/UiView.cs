// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using System.Text;
using Starling.Layout;
using Starling.Layout.Text;

namespace Starling.Ui;

/// <summary>
/// Lays out, paints and takes input for one view. Sizes and coordinates are CSS px with the
/// origin at the view's top-left corner. Scroll offsets and focus survive <see cref="SetTree"/>
/// when the new tree still holds the same scroll container or focusable component.
/// </summary>
public sealed partial class UiView
{
    private const int MaxDepth = 64;

    private readonly ITextMeasurer _measurer;
    private readonly UiFont _title;
    private readonly UiFont _body;
    private readonly UiFont _caption;
    private readonly UiFont _button;
    private readonly FieldShaper _fieldShaper;

    private UiNode _root = null!;
    private List<UiNode> _focusables = [];
    private Dictionary<string, ScrollNode> _scrolls = new(StringComparer.Ordinal);
    private Dictionary<FieldKey, FieldNode> _fields = [];
    private FocusState _focus = FocusState.Nothing;

    private double _width;
    private double _height;
    private bool _layoutDirty = true;
    private int _generation;

    public UiView(ITextMeasurer measurer, Widget root, double width, double height)
    {
        ArgumentNullException.ThrowIfNull(measurer);
        _measurer = measurer;
        _title = new UiFont(measurer, UiTheme.TitleSize, UiTheme.Semibold, UiTheme.TitleLine);
        _body = new UiFont(measurer, UiTheme.BodySize, UiTheme.Regular, UiTheme.BodyLine);
        _caption = new UiFont(measurer, UiTheme.CaptionSize, UiTheme.Regular, UiTheme.CaptionLine);
        _button = new UiFont(measurer, UiTheme.BodySize, UiTheme.Semibold, UiTheme.BodyLine);
        _fieldShaper = new FieldShaper(measurer, _body);
        Resize(width, height);
        SetTree(root);
    }

    /// <summary>The key of the text field that has focus, or null when focus is elsewhere or nowhere.</summary>
    public FieldKey? FocusedFieldKey => _focus is FocusState.Field focused ? focused.Node.FieldKey : null;

    /// <summary>
    /// Replaces the component tree. A scroll container keeps its offset when the new tree has a scroll
    /// container at the same child-index path. Focus stays on a component of the same kind with the
    /// same action (button) or key (text field, list item), and is dropped when none exists.
    /// <para>
    /// The tree's value is authoritative for the focused text field. When it equals the field's current
    /// text, committed edits included and marked text excluded, the selection, scroll and any composition
    /// stay. Otherwise any composition is cancelled, the field takes the new value and each end of the
    /// selection is clamped into it, moved back to a grapheme cluster boundary. Line breaks in a field's
    /// value show as spaces.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentException">The tree nests deeper than 64 levels.</exception>
    public void SetTree(Widget root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var previousFocusables = _focusables;
        var previousScrolls = _scrolls;
        var previousFields = _fields;

        _focusables = [];
        _scrolls = new Dictionary<string, ScrollNode>(StringComparer.Ordinal);
        _fields = [];
        try
        {
            _root = Build(root, parent: null, indexInParent: 0, [], previousScrolls);
        }
        catch
        {
            // A rejected tree leaves the previous one in place, with its focus and scroll state.
            _focusables = previousFocusables;
            _scrolls = previousScrolls;
            _fields = previousFields;
            throw;
        }

        _focus = Carried(_focus);
        _layoutDirty = true;
    }

    /// <summary>Sets the view size in CSS px.</summary>
    public void Resize(double width, double height)
    {
        if (!(width >= 0) || !(height >= 0) || !double.IsFinite(width) || !double.IsFinite(height))
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"The view size must be finite and not negative; got {width}x{height}.");
        }

        _layoutDirty |= width != _width || height != _height;
        _width = width;
        _height = height;
    }

    /// <summary>Scrolls the innermost scroll container under the point by <paramref name="deltaY"/> px.</summary>
    /// <returns>Whether the offset changed.</returns>
    public bool Wheel(double x, double y, double deltaY)
    {
        EnsureLayout();
        var node = HitTest(_root, x, y);
        while (node is not null and not ScrollNode)
        {
            node = node.Parent;
        }

        if (node is not ScrollNode scroll || !double.IsFinite(deltaY))
        {
            return false;
        }

        var offset = Math.Clamp(scroll.Offset + deltaY, 0, scroll.MaxOffset);
        if (offset == scroll.Offset)
        {
            return false;
        }

        scroll.Offset = offset;
        _layoutDirty = true;

        return true;
    }

    /// <summary>
    /// Moves focus to the next or previous focusable component in tree order, wrapping at the ends,
    /// and scrolls it into view.
    /// </summary>
    /// <returns>Whether focus moved.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="direction"/> is not a named direction.</exception>
    public bool MoveFocus(FocusDirection direction)
    {
        var step = direction switch
        {
            FocusDirection.Forward => 1,
            FocusDirection.Backward => -1,
            _ => throw new ArgumentOutOfRangeException(nameof(direction), direction, "A focus move needs a direction."),
        };

        var count = _focusables.Count;
        if (count == 0)
        {
            return false;
        }

        int? current = _focus switch
        {
            FocusState.Component component => component.Index,
            FocusState.Field field => field.Index,
            _ => null,
        };

        var next = current is { } index
            ? (index + step + count) % count
            : (step > 0 ? 0 : count - 1);
        if (next == current)
        {
            return false;
        }

        FocusOn(_focusables[next]);
        EnsureLayout();
        ScrollIntoView(_focusables[next]);

        return true;
    }

    /// <summary>Activates the focused button or list item.</summary>
    /// <returns>The action to deliver, or null when nothing has focus or a text field has it.</returns>
    public UiAction? ActivateFocused() => _focus is FocusState.Component component ? Activate(component.Node.Widget) : null;

    /// <summary>
    /// Where the text field <paramref name="fieldKey"/> draws its value, in view coordinates. The rectangle is
    /// one body line high. When several fields share a key, the first in tree order counts.
    /// </summary>
    /// <returns>The rectangle, or null when no such field is laid out on screen.</returns>
    public Rect? FieldContentRect(FieldKey fieldKey)
    {
        ArgumentNullException.ThrowIfNull(fieldKey);
        EnsureLayout();
        if (!_fields.TryGetValue(fieldKey, out var node) || node.Generation != _generation)
        {
            return null;
        }

        return FieldContent(node);
    }

    private static UiAction.Pressed? Activate(Widget widget) => widget switch
    {
        Widget.Button button => new UiAction.Pressed(button.ActionName),
        Widget.ListItem { ActionName: { } actionName } => new UiAction.Pressed(actionName),
        _ => null,
    };

    private static bool SameFocusIdentity(Widget a, Widget b) => (a, b) switch
    {
        (Widget.Button x, Widget.Button y) => x.ActionName == y.ActionName,
        (Widget.TextField x, Widget.TextField y) => x.FieldKey == y.FieldKey,
        (Widget.ListItem x, Widget.ListItem y) => x.ItemKey == y.ItemKey,
        _ => false,
    };

    // The focus a new tree keeps: on the first component in tree order with the identity of the focused one.
    private FocusState Carried(FocusState previous)
    {
        var widget = previous switch
        {
            FocusState.Component component => component.Node.Widget,
            FocusState.Field field => field.Node.Widget,
            _ => null,
        };

        if (widget is null)
        {
            return FocusState.Nothing;
        }

        foreach (var node in _focusables)
        {
            if (SameFocusIdentity(widget, node.Widget))
            {
                return previous is FocusState.Field field && node is FieldNode fieldNode
                    ? field.CarriedTo(fieldNode)
                    : FocusState.On(node);
            }
        }

        return FocusState.Nothing;
    }

    private UiNode Build(Widget widget, UiNode? parent, int indexInParent, List<int> path, Dictionary<string, ScrollNode> previousScrolls)
    {
        if (path.Count > MaxDepth)
        {
            throw new ArgumentException($"The widget tree nests deeper than {MaxDepth} levels.", nameof(widget));
        }

        ArgumentNullException.ThrowIfNull(widget);
        int? focusIndex = widget is Widget.Button or Widget.ListItem { ActionName: not null } ? _focusables.Count : null;
        UiNode node;
        var children = ImmutableArray<Widget>.Empty;
        switch (widget)
        {
            case Widget.Scroll scroll:
                var scrollNode = new ScrollNode(scroll, parent, indexInParent, PathKey(path));
                if (previousScrolls.TryGetValue(scrollNode.Path, out var previous))
                {
                    scrollNode.Offset = previous.Offset;
                }

                _scrolls.TryAdd(scrollNode.Path, scrollNode);
                node = scrollNode;
                children = scroll.Children;
                break;
            case Widget.Column column:
                node = new UiNode(widget, parent, indexInParent, focusIndex);
                children = column.Children;
                break;
            case Widget.Row row:
                node = new UiNode(widget, parent, indexInParent, focusIndex);
                children = row.Children;
                break;
            case Widget.Section section:
                node = new UiNode(widget, parent, indexInParent, focusIndex);
                children = section.Children;
                break;
            case Widget.TextField textField:
                var fieldNode = new FieldNode(textField, parent, indexInParent, _focusables.Count);
                _fields.TryAdd(textField.FieldKey, fieldNode);
                node = fieldNode;
                break;
            default:
                node = new UiNode(widget, parent, indexInParent, focusIndex);
                break;
        }

        if (node.FocusIndex is not null)
        {
            _focusables.Add(node);
        }

        if (children.Length > 0)
        {
            var nodes = new UiNode[children.Length];
            for (var i = 0; i < nodes.Length; i++)
            {
                path.Add(i);
                nodes[i] = Build(children[i], node, i, path, previousScrolls);
                path.RemoveAt(path.Count - 1);
            }

            node.Children = nodes;
        }

        Measure(node);

        return node;
    }

    private static string PathKey(List<int> path)
    {
        if (path.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        for (var i = 0; i < path.Count; i++)
        {
            if (i > 0)
            {
                builder.Append('/');
            }

            builder.Append(path[i]);
        }

        return builder.ToString();
    }

    private void ScrollIntoView(UiNode node)
    {
        var child = node;
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is ScrollNode scroll && scroll.Generation >= 0)
            {
                var top = scroll.ChildTops[child.IndexInParent];
                var bottom = top + child.FitHeight;
                var viewport = scroll.Bounds.Height;
                var offset = scroll.Offset;
                if (bottom > offset + viewport)
                {
                    offset = bottom - viewport;
                }

                if (top < offset)
                {
                    offset = top;
                }

                if (offset != scroll.Offset)
                {
                    scroll.Offset = Math.Clamp(offset, 0, scroll.MaxOffset);
                    _layoutDirty = true;
                }
            }

            child = parent;
        }
    }
}
