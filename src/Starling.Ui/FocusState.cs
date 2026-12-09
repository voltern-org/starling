// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;

namespace Starling.Ui;

/// <summary>What has keyboard focus in a view: nothing, a button or list item, or a text field with its
/// editing state.</summary>
internal abstract class FocusState
{
    private FocusState()
    {
    }

    public static FocusState Nothing { get; } = new None();

    /// <summary>
    /// Focus on <paramref name="node"/>. A text field starts with its value selected.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="node"/> cannot take focus.</exception>
    public static FocusState On(UiNode node)
    {
        if (node.FocusIndex is not { } index)
        {
            throw new ArgumentException("The node cannot take focus.", nameof(node));
        }

        return node is FieldNode field
            ? new Field(field, index, new FieldEditor(TextEditState.Create(field.Value, 0, 0).SelectAll()))
            : new Component(node, index);
    }

    public sealed class None : FocusState
    {
        internal None()
        {
        }
    }

    public sealed class Component : FocusState
    {
        internal Component(UiNode node, int index)
        {
            Node = node;
            Index = index;
        }

        public UiNode Node { get; }

        /// <summary>The node's place in focus order.</summary>
        public int Index { get; }
    }

    public sealed class Field : FocusState
    {
        internal Field(FieldNode node, int index, FieldEditor editor)
        {
            Node = node;
            Index = index;
            Editor = editor;
        }

        public FieldNode Node { get; }

        /// <summary>The node's place in focus order.</summary>
        public int Index { get; }

        public FieldEditor Editor { get; }

        /// <summary>
        /// The same focus on the node a new tree holds for this field. The editor takes the node's value as
        /// <see cref="FieldEditor.Adopt"/> describes.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="node"/> cannot take focus.</exception>
        public Field CarriedTo(FieldNode node)
        {
            if (node.FocusIndex is not { } index)
            {
                throw new ArgumentException("The node cannot take focus.", nameof(node));
            }

            Editor.Adopt(node.Value);

            return new Field(node, index, Editor);
        }
    }
}
