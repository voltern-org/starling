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
    public static FocusState On(UiNode node) => node is FieldNode field
        ? new Field(field, new FieldEditor(TextEditState.Create(field.Value, 0, 0).SelectAll()))
        : new Component(node);

    public sealed class None : FocusState
    {
        internal None()
        {
        }
    }

    public sealed class Component : FocusState
    {
        internal Component(UiNode node)
        {
            if (node is FieldNode)
            {
                throw new ArgumentException("A text field takes focus with its editing state.", nameof(node));
            }

            Node = node;
            Index = FocusIndexOf(node);
        }

        public UiNode Node { get; }

        /// <summary>The node's place in focus order.</summary>
        public int Index { get; }
    }

    public sealed class Field : FocusState
    {
        internal Field(FieldNode node, FieldEditor editor)
        {
            Node = node;
            Index = FocusIndexOf(node);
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
        public Field CarriedTo(FieldNode node)
        {
            Editor.Adopt(node.Value);

            return new Field(node, Editor);
        }
    }

    private static int FocusIndexOf(UiNode node) =>
        node.FocusIndex ?? throw new ArgumentException("The node cannot take focus.", nameof(node));
}
