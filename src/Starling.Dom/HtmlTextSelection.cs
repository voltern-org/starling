// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom.Events;

namespace Starling.Dom;

/// <summary>The setRangeText selection modes (HTML §4.10.6).</summary>
public enum SelectionMode
{
    Unknown = 0,
    Select,
    Start,
    End,
    Preserve,
}

/// <summary>The text selection API of input and textarea (HTML §4.10.6) and the numeric
/// value members of input (HTML §4.10.5.4).</summary>
public static partial class HtmlFormControls
{
    /// <summary>True when the selection API applies: textarea, and input in the Text, Search,
    /// URL, Telephone and Password states.</summary>
    public static bool SupportsSelectionApi(Element element) => element.LocalName switch
    {
        "textarea" => true,
        "input" => HtmlInputTypes.SupportsSelection(HtmlInputTypes.TypeOf(element)),
        _ => false,
    };

    /// <summary>The visual line a collapsed caret is drawn on where a soft wrap makes its offset
    /// both the end of one line and the start of the next.</summary>
    public static Editing.CaretAffinity SelectionAffinity(Element element)
        => element.FormStateIfAny?.CaretAffinity ?? Editing.CaretAffinity.Downstream;

    /// <summary>Collapses the selection of text control <paramref name="element"/> at
    /// <paramref name="offset"/> on the visual line <paramref name="affinity"/> picks, as a click
    /// does.</summary>
    public static void CollapseSelectionFromUser(Element element, int offset, Editing.CaretAffinity affinity)
    {
        ArgumentNullException.ThrowIfNull(element);
        SetSelectionRange(element, offset, offset, "none");
        SetSelectionAffinity(element, affinity);
    }

    internal static void SetSelectionAffinity(Element element, Editing.CaretAffinity affinity)
    {
        if (affinity != Editing.CaretAffinity.Downstream || element.FormStateIfAny is not null)
        {
            element.FormState.CaretAffinity = affinity;
        }
    }

    private static void RequireSelectionApi(Element element)
    {
        if (!SupportsSelectionApi(element))
        {
            throw DomException.Create("InvalidStateError", "The selection API does not apply to this element.");
        }
    }

    /// <summary>Sets the selection from user input without type checks, clamped to the text. A change schedules
    /// <c>selectionchange</c>, and a change to a selection that is not collapsed also fires <c>select</c>, as
    /// in browsers.</summary>
    public static void SetSelectionRange(Element element, int start, int end, string direction)
    {
        if (ApplySelection(element, start, end, direction))
        {
            NoteSelectionChanged(element, fireSelect: element.SelectionStart != element.SelectionEnd);
        }
    }

    // [HTML] "set the selection range": every change from the selection API fires select.
    private static void SetSelectionRangeFromApi(Element element, int start, int end, string direction)
    {
        if (ApplySelection(element, start, end, direction))
        {
            NoteSelectionChanged(element, fireSelect: true);
        }
    }

    // Returns true when the selection or its direction changed.
    private static bool ApplySelection(Element element, int start, int end, string direction)
    {
        if (element.FormStateIfAny is { } state)
        {
            state.CaretAffinity = Editing.CaretAffinity.Downstream;
        }

        var length = EditText(element).Length;
        var e = Math.Clamp(end, 0, length);
        var s = Math.Clamp(start, 0, length);
        if (s > e)
        {
            s = e;
        }

        var d = direction is "forward" or "backward" ? direction : "none";
        if (element.SelectionStart == s && element.SelectionEnd == e && element.SelectionDirection == d)
        {
            return false;
        }

        element.SelectionStart = s;
        element.SelectionEnd = e;
        element.SelectionDirection = d;
        return true;
    }

    private static readonly ConditionalWeakTable<Element, object> PendingSelectionChange = [];

    // [HTML] 4.10.6 queues select as an element task. [Selection API] "schedule a selectionchange event" fires
    // one bubbling selectionchange at the control however many changes happen before its task runs.
    private static void NoteSelectionChanged(Element element, bool fireSelect)
    {
        if (element.OwnerDocument is not { } document)
        {
            return;
        }

        if (fireSelect)
        {
            HtmlPopover.QueueTask(document, () => element.DispatchEvent(
                new Event("select", new EventInit(Bubbles: true)) { IsTrusted = true }));
        }

        if (!PendingSelectionChange.TryGetValue(element, out _) && HtmlPopover.QueueTask(document, () =>
            {
                PendingSelectionChange.Remove(element);
                element.DispatchEvent(new Event("selectionchange", new EventInit(Bubbles: true)) { IsTrusted = true });
            }))
        {
            PendingSelectionChange.AddOrUpdate(element, PendingSelectionChange);
        }
    }

    public static int? SelectionStartOf(Element element) => SupportsSelectionApi(element) ? element.SelectionStart : null;

    public static int? SelectionEndOf(Element element) => SupportsSelectionApi(element) ? element.SelectionEnd : null;

    public static string? SelectionDirectionOf(Element element) => SupportsSelectionApi(element) ? element.SelectionDirection : null;

    /// <summary>The selectionStart setter. The end moves up to the start when it is smaller.</summary>
    /// <exception cref="DomException">InvalidStateError when the selection API does not apply.</exception>
    public static void SetSelectionStart(Element element, int start)
    {
        RequireSelectionApi(element);
        SetSelectionRangeFromApi(element, start, Math.Max(start, element.SelectionEnd), element.SelectionDirection);
    }

    /// <summary>The selectionEnd setter.</summary>
    /// <exception cref="DomException">InvalidStateError when the selection API does not apply.</exception>
    public static void SetSelectionEnd(Element element, int end)
    {
        RequireSelectionApi(element);
        SetSelectionRangeFromApi(element, element.SelectionStart, end, element.SelectionDirection);
    }

    /// <summary>The selectionDirection setter. A value other than forward or backward is none.</summary>
    /// <exception cref="DomException">InvalidStateError when the selection API does not apply.</exception>
    public static void SetSelectionDirection(Element element, string direction)
    {
        RequireSelectionApi(element);
        SetSelectionRangeFromApi(element, element.SelectionStart, element.SelectionEnd, direction);
    }

    /// <summary>setSelectionRange(). The start and end are unsigned long values.</summary>
    /// <exception cref="DomException">InvalidStateError when the selection API does not apply.</exception>
    public static void SetSelectionRangeChecked(Element element, uint start, uint end, string? direction)
    {
        RequireSelectionApi(element);
        SetSelectionRangeFromApi(element, Clamp(start), Clamp(end), direction ?? "none");
    }

    private static int Clamp(uint value) => value > int.MaxValue ? int.MaxValue : (int)value;

    /// <summary>select(): selects the whole value. An input type without a selection does nothing.</summary>
    public static void SelectAll(Element element)
    {
        if (SupportsSelectionApi(element))
        {
            SetSelectionRangeFromApi(element, 0, EditText(element).Length, "none");
        }
    }

    /// <summary>setRangeText(). Without a start and end it replaces the selection.</summary>
    /// <exception cref="DomException">InvalidStateError when the selection API does not apply;
    /// IndexSizeError when start is greater than end.</exception>
    public static void SetRangeText(Element element, string replacement, uint? start, uint? end, SelectionMode mode)
    {
        RequireSelectionApi(element);
        var value = EditText(element);
        long rangeStart = start ?? (uint)element.SelectionStart;
        long rangeEnd = end ?? (uint)element.SelectionEnd;
        if (rangeStart > rangeEnd)
        {
            throw DomException.Create("IndexSizeError", "The start offset is greater than the end offset.");
        }

        var s = (int)Math.Min(rangeStart, value.Length);
        var e = (int)Math.Min(rangeEnd, value.Length);
        var selectionStart = element.SelectionStart;
        var selectionEnd = element.SelectionEnd;
        SetRelevantValue(element, string.Concat(value.AsSpan(0, s), replacement, value.AsSpan(e)));
        element.FormStateIfAny?.ValueRanges?.Replace(Value(element), s, e - s);
        var newEnd = s + replacement.Length;
        switch (mode)
        {
            case SelectionMode.Select:
                selectionStart = s;
                selectionEnd = newEnd;
                break;
            case SelectionMode.Start:
                selectionStart = s;
                selectionEnd = s;
                break;
            case SelectionMode.End:
                selectionStart = newEnd;
                selectionEnd = newEnd;
                break;
            default:
                var delta = replacement.Length - (e - s);
                selectionStart = selectionStart > e ? selectionStart + delta : selectionStart > s ? s : selectionStart;
                selectionEnd = selectionEnd > e ? selectionEnd + delta : selectionEnd > s ? newEnd : selectionEnd;
                break;
        }

        SetSelectionRangeFromApi(element, selectionStart, selectionEnd, "none");
    }

    public static int TextLength(Element textarea) => Value(textarea).Length;

    // ---- valueAsNumber, valueAsDate, stepUp and stepDown -----------------------------------

    public static double ValueAsNumber(Element input)
    {
        var type = HtmlInputTypes.TypeOf(input);
        return HtmlInputTypes.SupportsValueAsNumber(type) && HtmlInputTypes.StringToNumber(type, Value(input)) is { } number
            ? number
            : double.NaN;
    }

    /// <summary>The valueAsNumber setter for a finite number or NaN. NaN clears the value.</summary>
    /// <exception cref="DomException">InvalidStateError when valueAsNumber does not apply.</exception>
    public static void SetValueAsNumber(Element input, double number)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(double.IsInfinity(number), true, nameof(number));
        var type = HtmlInputTypes.TypeOf(input);
        if (!HtmlInputTypes.SupportsValueAsNumber(type))
        {
            throw DomException.Create("InvalidStateError", "valueAsNumber does not apply to this input type.");
        }

        SetValue(input, double.IsNaN(number) ? "" : HtmlInputTypes.NumberToString(type, number) ?? "");
    }

    /// <summary>valueAsDate as a time value in milliseconds since the epoch, or null.</summary>
    public static double? ValueAsDate(Element input)
    {
        var type = HtmlInputTypes.TypeOf(input);
        return HtmlInputTypes.SupportsValueAsDate(type) ? HtmlInputTypes.StringToDate(type, Value(input)) : null;
    }

    /// <summary>Sets valueAsDate from a time value. Null and NaN clear the value.</summary>
    /// <exception cref="DomException">InvalidStateError when valueAsDate does not apply.</exception>
    public static void SetValueAsDate(Element input, double? time)
    {
        var type = HtmlInputTypes.TypeOf(input);
        if (!HtmlInputTypes.SupportsValueAsDate(type))
        {
            throw DomException.Create("InvalidStateError", "valueAsDate does not apply to this input type.");
        }

        SetValue(input, time is { } t && !double.IsNaN(t) ? HtmlInputTypes.DateToString(type, t) ?? "" : "");
    }

    /// <summary>stepUp() and stepDown() (HTML §4.10.5.4). A negative <paramref name="n"/> steps
    /// the other way.</summary>
    /// <exception cref="DomException">InvalidStateError when the type has no step or step is "any".</exception>
    public static void StepBy(Element input, int n, bool up)
    {
        var type = HtmlInputTypes.TypeOf(input);
        if (!HtmlInputTypes.SupportsValueAsNumber(type) || HtmlInputTypes.AllowedStep(input, type) is not { } step)
        {
            throw DomException.Create("InvalidStateError", "This input has no allowed value step.");
        }

        var min = HtmlInputTypes.Minimum(input, type);
        var max = HtmlInputTypes.Maximum(input, type);
        if (min is { } lo && max is { } hi && lo > hi)
        {
            return;
        }

        var stepBase = HtmlInputTypes.StepBase(input, type);
        if (min is { } low && max is { } high && Math.Ceiling((low - stepBase) / step) * step + stepBase > high)
        {
            return;
        }

        var value = HtmlInputTypes.StringToNumber(type, Value(input)) ?? 0;
        var before = value;
        if (!HtmlInputTypes.IsStepAligned(value, stepBase, step))
        {
            var steps = (value - stepBase) / step;
            value = stepBase + (up ? Math.Ceiling(steps) : Math.Floor(steps)) * step;
        }
        else
        {
            value += (up ? step : -step) * n;
        }

        if (min is { } minimum && value < minimum)
        {
            value = stepBase + Math.Ceiling((minimum - stepBase) / step) * step;
        }

        if (max is { } maximum && value > maximum)
        {
            value = stepBase + Math.Floor((maximum - stepBase) / step) * step;
        }

        // A step count large enough to overflow a double has no value to write.
        if (!double.IsFinite(value) || (up && before > value) || (!up && before < value))
        {
            return;
        }

        if (HtmlInputTypes.NumberToString(type, value) is { } text)
        {
            SetValue(input, text);
        }
    }
}
