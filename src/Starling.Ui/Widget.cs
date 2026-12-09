// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;

namespace Starling.Ui;

/// <summary>The font size, weight and color of a <see cref="Widget.Text"/>.</summary>
public enum TextRole
{
    Unknown = 0,
    Body,
    Title,
    Caption,
}

/// <summary>The fill and label color of a <see cref="Widget.Button"/>.</summary>
public enum ButtonRole
{
    Unknown = 0,
    Normal,
    Primary,
    Destructive,
}

/// <summary>One component of a view. Containers hold their children.</summary>
public abstract record Widget
{
    private Widget()
    {
    }

    /// <summary>Stacks its children vertically.</summary>
    public sealed record Column(ImmutableArray<Widget> Children) : Widget
    {
        public ImmutableArray<Widget> Children { get; } = RequireChildren(Children);
    }

    /// <summary>Places its children side by side.</summary>
    public sealed record Row(ImmutableArray<Widget> Children) : Widget
    {
        public ImmutableArray<Widget> Children { get; } = RequireChildren(Children);
    }

    /// <summary>A titled, bordered group whose children stack vertically.</summary>
    public sealed record Section(string Title, ImmutableArray<Widget> Children) : Widget
    {
        public ImmutableArray<Widget> Children { get; } = RequireChildren(Children);
    }

    /// <summary>A vertically scrolling stack of children.</summary>
    public sealed record Scroll(ImmutableArray<Widget> Children) : Widget
    {
        public ImmutableArray<Widget> Children { get; } = RequireChildren(Children);
    }

    /// <summary>A single line of text; it ends with an ellipsis when it is too wide.</summary>
    public sealed record Text(string Value, TextRole Role) : Widget
    {
        public TextRole Role { get; } = RequireRole(Role, TextRole.Unknown);
    }

    /// <summary>A button. Pressing it delivers <paramref name="ActionName"/>.</summary>
    public sealed record Button(ActionName ActionName, string Label, ButtonRole Role) : Widget
    {
        public ActionName ActionName { get; } = ActionName ?? throw new ArgumentNullException(nameof(ActionName));

        public ButtonRole Role { get; } = RequireRole(Role, ButtonRole.Unknown);
    }

    /// <summary>A single-line text field identified by <paramref name="FieldKey"/>.</summary>
    public sealed record TextField(FieldKey FieldKey, string Label, string Placeholder, string Value) : Widget
    {
        public FieldKey FieldKey { get; } = FieldKey ?? throw new ArgumentNullException(nameof(FieldKey));
    }

    /// <summary>A list row. It is focusable and pressable only when it has an <see cref="ActionName"/>.</summary>
    public sealed record ListItem(ItemKey ItemKey, string Title) : Widget
    {
        public ItemKey ItemKey { get; } = ItemKey ?? throw new ArgumentNullException(nameof(ItemKey));

        /// <summary>A second line under the title, or null for a one-line row.</summary>
        public string? Detail { get; init; }

        /// <summary>The action pressing the row delivers, or null when the row is inert.</summary>
        public ActionName? ActionName { get; init; }
    }

    /// <summary>An error message in place of content.</summary>
    public sealed record Error(string Message) : Widget;

    private static ImmutableArray<Widget> RequireChildren(ImmutableArray<Widget> children)
    {
        if (children.IsDefault)
        {
            throw new ArgumentException("A container needs a children array; use an empty one for none.", nameof(children));
        }

        return children;
    }

    private static TRole RequireRole<TRole>(TRole role, TRole unknown)
        where TRole : struct, Enum
    {
        if (!Enum.IsDefined(role) || EqualityComparer<TRole>.Default.Equals(role, unknown))
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, "A widget needs one of the named roles.");
        }

        return role;
    }
}

/// <summary>What a pointer press, an activation or text input asks the host to do.</summary>
public abstract record UiAction
{
    private UiAction()
    {
    }

    /// <summary>The button or list item that delivers <paramref name="ActionName"/> was pressed or activated.</summary>
    public sealed record Pressed(ActionName ActionName) : UiAction;

    /// <summary>The text field <paramref name="FieldKey"/> took focus, so text input goes to it.</summary>
    public sealed record FieldFocused(FieldKey FieldKey) : UiAction;

    /// <summary>Input changed the value of the text field <paramref name="FieldKey"/> to <paramref name="Value"/>.</summary>
    public sealed record Edited(FieldKey FieldKey, string Value) : UiAction;

    /// <summary>The user submitted the text field <paramref name="FieldKey"/>, as with the Enter key.</summary>
    public sealed record Submitted(FieldKey FieldKey) : UiAction;
}

/// <summary>The direction keyboard focus moves in tree order.</summary>
public enum FocusDirection
{
    Unknown = 0,
    Forward,
    Backward,
}
