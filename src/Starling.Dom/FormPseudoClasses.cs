// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>The form-state pseudo-classes of HTML §4.16.3.</summary>
public static partial class HtmlFormControls
{
    /// <summary>:valid: a candidate for constraint validation that satisfies its
    /// constraints, a form that owns no invalid candidate, or a fieldset with no
    /// invalid candidate among its descendants.</summary>
    public static bool MatchesValid(Element element) => ValidityMatch(element) == true;

    /// <summary>:invalid: the opposite of <see cref="MatchesValid"/> for the
    /// same elements. Other elements match neither.</summary>
    public static bool MatchesInvalid(Element element) => ValidityMatch(element) == false;

    /// <summary>:user-valid: a valid candidate whose user validity is true.</summary>
    public static bool MatchesUserValid(Element element)
        => element.FormStateIfAny?.UserValidity == true && IsCandidate(element) && Validity(element).Valid;

    /// <summary>:user-invalid: an invalid candidate whose user validity is true.</summary>
    public static bool MatchesUserInvalid(Element element)
        => element.FormStateIfAny?.UserValidity == true && IsCandidate(element) && !Validity(element).Valid;

    /// <summary>:in-range: a candidate input with range limitations that
    /// suffers from neither underflow nor overflow.</summary>
    public static bool MatchesInRange(Element element)
        => HasRangeLimitations(element) && Validity(element) is { RangeUnderflow: false, RangeOverflow: false };

    /// <summary>:out-of-range: a candidate input with range limitations that
    /// suffers from underflow or overflow.</summary>
    public static bool MatchesOutOfRange(Element element)
        => HasRangeLimitations(element) && Validity(element) is { RangeUnderflow: true } or { RangeOverflow: true };

    /// <summary>:required: an input, select or textarea that the required
    /// attribute applies to and that has it.</summary>
    public static bool MatchesRequired(Element element) => RequiredApplies(element) && element.HasAttribute("required");

    /// <summary>:optional: an input, select or textarea that the required
    /// attribute applies to and that does not have it.</summary>
    public static bool MatchesOptional(Element element) => RequiredApplies(element) && !element.HasAttribute("required");

    /// <summary>Whether an input or textarea is mutable for :read-write. Null
    /// for other elements, whose editability decides.</summary>
    public static bool? IsMutableTextField(Element element)
    {
        if (element.Namespace != Element.HtmlNamespace)
        {
            return null;
        }

        return element.LocalName switch
        {
            "input" => HtmlInputTypes.SupportsReadOnly(InputType(element))
                && !element.HasAttribute("readonly") && !IsActuallyDisabled(element),
            "textarea" => !element.HasAttribute("readonly") && !IsActuallyDisabled(element),
            _ => null,
        };
    }

    /// <summary>:placeholder-shown: an input or textarea with a placeholder
    /// that applies, presented because the current value is empty.</summary>
    public static bool MatchesPlaceholderShown(Element element)
    {
        if (element.Namespace != Element.HtmlNamespace || !element.HasAttribute("placeholder"))
        {
            return false;
        }

        var applies = element.LocalName switch
        {
            "input" => InputType(element) is "text" or "search" or "url" or "tel" or "email" or "password" or "number",
            "textarea" => true,
            _ => false,
        };
        return applies && EditText(element).Length == 0;
    }

    /// <summary>Sets the user validity of each of <paramref name="form"/>'s
    /// controls, as a submission attempt does.</summary>
    internal static void SetUserValidity(Element form, bool value)
    {
        foreach (var control in FormControls(form))
        {
            if (IsSubmittable(control))
            {
                SetUserValidityOf(control, value);
            }
        }
    }

    /// <summary>The user committed a value to <paramref name="control"/>: its
    /// user validity becomes true.</summary>
    internal static void SetUserValidityOf(Element control, bool value)
    {
        if ((control.FormStateIfAny?.UserValidity ?? false) == value)
        {
            return;
        }

        control.FormState.UserValidity = value;
        control.NoteStatePseudoClassChange(ElementStatePseudoClass.Validity);
    }

    private static bool? ValidityMatch(Element element)
    {
        if (element.Namespace == Element.HtmlNamespace && element.LocalName is "form" or "fieldset")
        {
            IEnumerable<Element> controls = element.LocalName == "form" ? FormControls(element) : element.DescendantElements();
            foreach (var control in controls)
            {
                if (IsCandidate(control) && !Validity(control).Valid)
                {
                    return false;
                }
            }

            return true;
        }

        return IsCandidate(element) ? Validity(element).Valid : null;
    }

    private static bool IsCandidate(Element element) => IsSubmittable(element) && WillValidate(element);

    private static bool HasRangeLimitations(Element element)
    {
        if (element.Namespace != Element.HtmlNamespace || element.LocalName != "input")
        {
            return false;
        }

        var type = InputType(element);
        return type is "date" or "month" or "week" or "time" or "datetime-local" or "number" or "range"
            && IsCandidate(element)
            && (HtmlInputTypes.Minimum(element, type) is not null || HtmlInputTypes.Maximum(element, type) is not null);
    }

    private static bool RequiredApplies(Element element)
        => element.Namespace == Element.HtmlNamespace && element.LocalName switch
        {
            "input" => HtmlInputTypes.SupportsRequired(InputType(element)),
            "select" or "textarea" => true,
            _ => false,
        };
}
