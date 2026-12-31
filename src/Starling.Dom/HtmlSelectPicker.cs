// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom.Events;

namespace Starling.Dom;

/// <summary>The picker of a document's drop-down select: closed, or open over one select.</summary>
public abstract record SelectPicker
{
    private SelectPicker()
    {
    }

    /// <summary>No picker shows.</summary>
    public sealed record Closed : SelectPicker
    {
        public static Closed Instance { get; } = new();
    }

    /// <summary>The picker of <see cref="Select"/> shows. <see cref="Highlighted"/> is the option the pointer or the
    /// keys last pointed at, or null. <see cref="FirstRow"/> is the index in <see cref="HtmlSelectPicker.Rows"/> of the
    /// row at its top, before the engine clamps it to the rows that fit.</summary>
    public sealed record Open(Element Select, Element? Highlighted, int FirstRow) : SelectPicker;
}

/// <summary>[HTML] 4.10.7 the drop-down box of a select. The engine paints the picker and routes input to it; this
/// class holds its state, which <c>:open</c> reads.</summary>
public static class HtmlSelectPicker
{
    private static readonly ConditionalWeakTable<Document, SelectPicker.Open> OpenPickers = [];

    /// <summary>The picker of <paramref name="document"/>.</summary>
    public static SelectPicker Of(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return OpenPickers.TryGetValue(document, out var open) ? open : SelectPicker.Closed.Instance;
    }

    /// <summary>True when <paramref name="select"/>'s picker shows.</summary>
    public static bool IsOpen(Element select)
        => select.OwnerDocument is { } document && OpenPickers.TryGetValue(document, out var open) && ReferenceEquals(open.Select, select);

    /// <summary>True when <paramref name="select"/> is a drop-down whose picker can show: connected, not disabled
    /// and not inert.</summary>
    public static bool CanShow(Element select)
        => select is { LocalName: "select", Namespace: Element.HtmlNamespace, IsConnectedToDocument: true }
            && !HtmlFormControls.IsListBox(select) && !HtmlFormControls.IsActuallyDisabled(select) && !HtmlDialog.IsInert(select);

    /// <summary>Shows <paramref name="select"/>'s picker with its selected option highlighted, or its first enabled
    /// option when none is selected. Closes any other picker of the document. Does nothing when
    /// <see cref="CanShow"/> is false.</summary>
    public static void Show(Element select)
    {
        ArgumentNullException.ThrowIfNull(select);
        if (!CanShow(select) || IsOpen(select))
        {
            return;
        }

        var highlighted = HtmlFormControls.FirstSelectedOption(select) ?? Step(select, null, 1);
        var rows = Rows(select);
        Set(select.OwnerDocument!, new SelectPicker.Open(select, highlighted, highlighted is null ? 0 : IndexOf(rows, highlighted)));
    }

    /// <summary>Closes the picker of <paramref name="document"/>, without choosing.</summary>
    public static void Close(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Set(document, SelectPicker.Closed.Instance);
    }

    /// <summary>Points the open picker of <paramref name="document"/> at <paramref name="option"/> and scrolls it so
    /// that its row is at <paramref name="firstRow"/> or below.</summary>
    public static void Update(Document document, Element? option, int firstRow)
    {
        if (Of(document) is SelectPicker.Open open)
        {
            Set(document, open with { Highlighted = option, FirstRow = Math.Max(0, firstRow) });
        }
    }

    /// <summary>Closes the picker of <paramref name="document"/> when its select can no longer show one: it left the
    /// document, became disabled, inert or a list box. Returns true when it closed.</summary>
    public static bool CloseIfInvalid(Document document)
    {
        if (Of(document) is SelectPicker.Open open && !CanShow(open.Select))
        {
            Close(document);
            return true;
        }

        return false;
    }

    /// <summary>The focus moved from <paramref name="old"/>, so its picker closes.</summary>
    internal static void FocusLeft(Document document, Element? old)
    {
        if (old is not null && Of(document) is SelectPicker.Open open && ReferenceEquals(open.Select, old))
        {
            Close(document);
        }
    }

    /// <summary>Chooses <paramref name="option"/> from the open picker of its select: the picker closes, and when
    /// the option was not selected it becomes the selection and <c>input</c> and <c>change</c> fire. A disabled
    /// option chooses nothing and keeps the picker open. Returns false then.</summary>
    public static bool Choose(Element option, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(option);
        ArgumentNullException.ThrowIfNull(dispatch);
        if (HtmlFormControls.SelectOf(option) is not { } select || !IsOpen(select) || HtmlFormControls.IsOptionDisabled(option))
        {
            return false;
        }

        Close(select.OwnerDocument!);
        if (!HtmlFormControls.OptionSelected(option) || HtmlFormControls.SelectedOptions(select).Count != 1)
        {
            HtmlFormControls.SetSelectedIndex(select, HtmlFormControls.OptionIndex(option));
            HtmlActivation.FireInputAndChange(select, dispatch);
        }

        return true;
    }

    /// <summary>The picker's rows in tree order: each option of <paramref name="select"/>'s list, and each optgroup
    /// in the list, whose label heads its options.</summary>
    public static IReadOnlyList<Element> Rows(Element select)
    {
        ArgumentNullException.ThrowIfNull(select);
        return HtmlFormControls.Options(select, includeGroups: true);
    }

    /// <summary>The enabled option <paramref name="steps"/> enabled options after <paramref name="from"/> in
    /// <paramref name="select"/>'s list, or before it for a negative count, stopping at the first or last enabled
    /// option. A null <paramref name="from"/> counts from before the first option for a positive count and after
    /// the last for a negative one. Null when the list has no enabled option.</summary>
    public static Element? Step(Element select, Element? from, int steps)
    {
        ArgumentNullException.ThrowIfNull(select);
        var options = HtmlFormControls.Options(select);
        var forward = steps > 0;
        var start = from is null ? (forward ? -1 : options.Count) : IndexOf(options, from);
        Element? reached = null;
        var left = Math.Abs(steps);
        for (var i = start + (forward ? 1 : -1); i >= 0 && i < options.Count && left > 0; i += forward ? 1 : -1)
        {
            if (!HtmlFormControls.IsOptionDisabled(options[i]))
            {
                reached = options[i];
                left--;
            }
        }

        return reached ?? (from is not null && !HtmlFormControls.IsOptionDisabled(from) ? from : null);
    }

    private static void Set(Document document, SelectPicker state)
    {
        var before = Of(document);
        if (before == state)
        {
            return;
        }

        if (state is SelectPicker.Open open)
        {
            OpenPickers.AddOrUpdate(document, open);
        }
        else
        {
            OpenPickers.Remove(document);
        }

        var beforeSelect = (before as SelectPicker.Open)?.Select;
        var afterSelect = (state as SelectPicker.Open)?.Select;
        if (!ReferenceEquals(beforeSelect, afterSelect))
        {
            beforeSelect?.NoteStatePseudoClassChange(ElementStatePseudoClass.Open);
            afterSelect?.NoteStatePseudoClassChange(ElementStatePseudoClass.Open);
        }
    }

    private static int IndexOf(IReadOnlyList<Element> list, Element item)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], item))
            {
                return i;
            }
        }

        return -1;
    }
}
