// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>One change to the connected tree that
/// <see cref="Document.TryDrainStyleChanges"/> reports. The cases are closed:
/// any other change to an input of a computed style marks the log
/// incomplete.</summary>
public abstract record StyleChange
{
    private protected StyleChange()
    {
    }
}

/// <summary>The element's <c>style</c> attribute changed.</summary>
public sealed record InlineStyleChange(Element Element) : StyleChange;

/// <summary>An attribute of the element without a namespace changed, other
/// than <c>style</c> and <c>id</c>. <paramref name="OldValue"/> is null when
/// the attribute was absent.</summary>
public sealed record AttributeChange(Element Element, string Name, string? OldValue) : StyleChange;

/// <summary><paramref name="Child"/> was inserted into <paramref name="Parent"/>.
/// It may have moved or left again since.</summary>
public sealed record ChildInsertedChange(Node Parent, Node Child) : StyleChange;

/// <summary><paramref name="Child"/> was removed from <paramref name="Parent"/>.
/// Unless it was inserted again, its subtree holds every node it held at the
/// removal, except nodes that left it, which the log reports as removed from
/// the same parent.</summary>
public sealed record ChildRemovedChange(Node Parent, Node Child) : StyleChange;

/// <summary>The text node's data changed. <paramref name="WasEmpty"/> tells
/// whether the data was empty before the change.</summary>
public sealed record TextChange(Text Text, bool WasEmpty) : StyleChange;

/// <summary>The element's custom element state changed, which decides whether
/// it matches <c>:defined</c>.</summary>
public sealed record CustomElementStateChange(Element Element) : StyleChange;

/// <summary>A pseudo-class that matches element state outside the tree.</summary>
public enum ElementStatePseudoClass
{
    Unknown = 0,

    /// <summary><c>:state()</c>, which reads the element's custom states.</summary>
    State,

    /// <summary><c>:popover-open</c>.</summary>
    PopoverOpen,

    /// <summary><c>:modal</c>.</summary>
    Modal,

    /// <summary>The pseudo-classes that read a control's value: <c>:valid</c>,
    /// <c>:invalid</c>, their user forms, <c>:in-range</c>, <c>:out-of-range</c>
    /// and <c>:placeholder-shown</c>.</summary>
    FormValue,

    /// <summary><c>:focus</c>, <c>:focus-visible</c> and <c>:focus-within</c>.</summary>
    Focus,

    /// <summary><c>:target</c> and <c>:target-within</c>.</summary>
    Target,

    /// <summary><c>:checked</c> of an option whose selectedness changed, or of
    /// an input whose checkedness changed.</summary>
    Checked,

    /// <summary><c>:open</c> of a select whose picker opened or closed.</summary>
    Open,

    /// <summary><c>:indeterminate</c> of a radio button whose group gained or
    /// lost its checked button.</summary>
    Indeterminate,

    /// <summary><c>:valid</c>, <c>:invalid</c>, <c>:user-valid</c> and
    /// <c>:user-invalid</c> of a control whose validity or user validity
    /// changed without a value change, or of its form or a fieldset that
    /// holds it.</summary>
    Validity,

    /// <summary>A fullscreen element or a shadow host that retargets it.</summary>
    Fullscreen,
}

/// <summary>The element may have started or stopped matching
/// <paramref name="PseudoClass"/>.</summary>
public sealed record StatePseudoClassChange(Element Element, ElementStatePseudoClass PseudoClass) : StyleChange;

/// <summary>The flat tree under <paramref name="Host"/> changed without a
/// change to the host's children: it gained a shadow root, or its slots take
/// other nodes.</summary>
public sealed record FlatTreeChange(Element Host) : StyleChange;
