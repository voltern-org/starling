// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Starling.Dom.Events;
using Starling.RegExp;

namespace Starling.Dom;

/// <summary>A live view of an element's validity states (HTML §4.10.21.3). Each read
/// evaluates the constraints again.</summary>
public sealed class ValidityState
{
    private readonly Element _element;

    internal ValidityState(Element element) => _element = element;

    private FormValidityState Current => HtmlFormControls.Validity(_element);

    public bool ValueMissing => Current.ValueMissing;
    public bool TypeMismatch => Current.TypeMismatch;
    public bool PatternMismatch => Current.PatternMismatch;
    public bool TooLong => Current.TooLong;
    public bool TooShort => Current.TooShort;
    public bool RangeUnderflow => Current.RangeUnderflow;
    public bool RangeOverflow => Current.RangeOverflow;
    public bool StepMismatch => Current.StepMismatch;
    public bool BadInput => Current.BadInput;
    public bool CustomError => Current.CustomError;
    public bool Valid => Current.Valid;
}

/// <summary>Constraint validation (HTML §4.10.21).</summary>
public static partial class HtmlFormControls
{
    // A compiled pattern, or null when the pattern does not compile with the v flag.
    private static readonly ConcurrentDictionary<string, CompiledRegex?> Patterns = new(StringComparer.Ordinal);

    public static ValidityState ValidityStateOf(Element element) =>
        element.FormState.Validity ??= new ValidityState(element);

    /// <summary>True for a candidate for constraint validation: a submittable element that is
    /// not barred.</summary>
    public static bool WillValidate(Element element)
    {
        if (!IsSubmittable(element) || IsActuallyDisabled(element) || HasDatalistAncestor(element))
        {
            return false;
        }

        if (element.IsFormAssociatedCustomElement)
        {
            return !element.HasAttribute("readonly");
        }

        switch (element.LocalName)
        {
            case "input":
                // HTML §4.10.5.3.3 bars even types where readonly does not affect mutability.
                return !element.HasAttribute("readonly") && InputType(element) is not ("hidden" or "reset" or "button");
            case "button":
                return InputType(element) == "submit";
            case "textarea":
                return !element.HasAttribute("readonly");
            default:
                return true;
        }
    }

    /// <summary>Validity states remain observable even when the control is barred from validation.</summary>
    public static FormValidityState Validity(Element element)
    {
        // A form-associated custom element suffers exactly from the flags its
        // internals set.
        if (element.FormAssociated is { } face)
        {
            return face.Flags;
        }

        var customError = element.CustomValidationMessage.Length > 0;
        switch (element.LocalName)
        {
            case "input":
                return InputValidity(element, customError);
            case "textarea":
                {
                    var value = Value(element);
                    var (tooLong, tooShort) = LengthMismatch(element, value);
                    return FormValidityState.None with
                    {
                        ValueMissing = element.HasAttribute("required") && value.Length == 0
                            && !element.HasAttribute("readonly") && !IsActuallyDisabled(element),
                        TooLong = tooLong,
                        TooShort = tooShort,
                        CustomError = customError,
                    };
                }
            case "select":
                return FormValidityState.None with { ValueMissing = SelectValueMissing(element), CustomError = customError };
            default:
                return FormValidityState.None with { CustomError = customError };
        }
    }

    private static FormValidityState InputValidity(Element input, bool customError)
    {
        var type = HtmlInputTypes.TypeOf(input);
        if (type == "file")
        {
            return FormValidityState.None with
            {
                ValueMissing = input.HasAttribute("required") && input.FormStateIfAny?.SelectedFiles?.FirstName is null,
                CustomError = customError,
            };
        }

        var value = Value(input);
        var (tooLong, tooShort) = HtmlInputTypes.SupportsLength(type) ? LengthMismatch(input, value) : (false, false);
        var (underflow, overflow, stepMismatch) = RangeAndStep(input, type, value);
        var badInput = HasBadInput(input, type, value);
        return new FormValidityState(
            ValueMissing: !badInput && InputValueMissing(input, type, value),
            TypeMismatch: TypeMismatch(input, type, value),
            PatternMismatch: HtmlInputTypes.SupportsPattern(type) && PatternMismatch(input, type, value),
            TooLong: tooLong,
            TooShort: tooShort,
            RangeUnderflow: underflow,
            RangeOverflow: overflow,
            StepMismatch: stepMismatch,
            BadInput: badInput,
            CustomError: customError);
    }

    // [HTML] §4.10.21.3 badInput: the user agent cannot convert the typed text to a value. Only the types whose
    // sanitization empties unparseable text can hold such text; Chrome and Firefox report no valueMissing for it.
    private static bool HasBadInput(Element input, string type, string value)
        => value.Length == 0 && input.UserText is { Length: > 0 }
            && type is "number" or "date" or "time" or "datetime-local" or "month" or "week";

    private static bool InputValueMissing(Element input, string type, string value)
    {
        switch (type)
        {
            case "checkbox":
                return input.HasAttribute("required") && !Checked(input);
            case "radio":
                {
                    var required = input.HasAttribute("required");
                    if (Checked(input))
                    {
                        return false;
                    }

                    foreach (var other in OtherRadioGroupMembers(input))
                    {
                        if (Checked(other))
                        {
                            return false;
                        }

                        required |= other.HasAttribute("required");
                    }

                    return required;
                }
            default:
                return HtmlInputTypes.SupportsRequired(type) && input.HasAttribute("required") && value.Length == 0 && IsMutable(input);
        }
    }

    // HTML §4.10.7: a required select is missing a value when no option other than the
    // placeholder label option is selected.
    private static bool SelectValueMissing(Element select)
    {
        if (!select.HasAttribute("required"))
        {
            return false;
        }

        var selected = SelectedOptions(select);
        if (selected.Count == 0)
        {
            return true;
        }

        return selected.Count == 1 && ReferenceEquals(selected[0], PlaceholderLabelOption(select));
    }

    private static Element? PlaceholderLabelOption(Element select)
    {
        if (select.HasAttribute("multiple") || DisplaySize(select) != 1)
        {
            return null;
        }

        var options = Options(select);
        return options.Count > 0 && ReferenceEquals(options[0].ParentElement, select) && OptionValue(options[0]).Length == 0 ? options[0] : null;
    }

    [GeneratedRegex(@"^[a-zA-Z0-9.!#$%&'*+/=?^_`{|}~-]+@[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?(?:\.[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)*$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidEmail();

    private static bool TypeMismatch(Element input, string type, string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        return type switch
        {
            "email" => input.HasAttribute("multiple")
                ? value.Split(',').Any(address => !ValidEmail().IsMatch(address))
                : !ValidEmail().IsMatch(value),
            "url" => !Starling.Url.UrlParser.Parse(value).IsOk,
            _ => false,
        };
    }

    // HTML §4.10.5.3.6: the pattern compiles as "^(?:" + pattern + ")$" with the v flag. A
    // pattern that does not compile sets no constraint.
    private static bool PatternMismatch(Element input, string type, string value)
    {
        if (value.Length == 0 || input.GetAttribute("pattern") is not { } pattern)
        {
            return false;
        }

        if (Patterns.GetOrAdd(pattern, Compile) is not { } regex)
        {
            return false;
        }

        if (type == "email" && input.HasAttribute("multiple"))
        {
            return value.Split(',').Any(address => !Matches(regex, address));
        }

        return !Matches(regex, value);
    }

    private static CompiledRegex? Compile(string pattern)
    {
        try
        {
            // The anchor group can balance unmatched parentheses in an invalid pattern.
            _ = new RegexParser(pattern, RegexFlags.UnicodeSets).Parse();
            return CompiledRegex.Compile("^(?:" + pattern + ")$", RegexFlags.UnicodeSets);
        }
        catch (RegexSyntaxException)
        {
            return null;
        }
    }

    // Script controls both the pattern and the value, so the match runs with a step budget. A
    // pattern that exhausts it counts as not matching, so the control stays invalid.
    private const long PatternStepBudget = 1_000_000;

    private static bool Matches(CompiledRegex regex, string value)
    {
        try
        {
            return regex.Exec(value, 0, PatternStepBudget) is not null;
        }
        catch (Exception ex) when (ex is RegexBacktrackLimitException or RegexStepLimitException)
        {
            return false;
        }
    }

    // HTML §4.10.5.3.1: maxlength and minlength constrain only a value the user edited.
    private static (bool TooLong, bool TooShort) LengthMismatch(Element control, string value)
    {
        if (control.InputValue is null || control.FormStateIfAny is not { UserEditedValue: true })
        {
            return (false, false);
        }

        var length = value.Length;
        var max = ReflectedAttributes.GetNonNegativeLong(control, "maxlength", -1);
        var min = ReflectedAttributes.GetNonNegativeLong(control, "minlength", -1);
        return (max >= 0 && length > max, min >= 0 && length > 0 && length < min);
    }

    private static (bool Underflow, bool Overflow, bool StepMismatch) RangeAndStep(Element input, string type, string value)
    {
        if (!HtmlInputTypes.SupportsValueAsNumber(type) || HtmlInputTypes.StringToNumber(type, value) is not { } number)
        {
            return (false, false, false);
        }

        var min = HtmlInputTypes.Minimum(input, type);
        var max = HtmlInputTypes.Maximum(input, type);
        bool underflow, overflow;
        if (type == "time" && min is { } low && max is { } high && low > high)
        {
            // A reversed time range wraps past midnight.
            var outside = number < low && number > high;
            underflow = outside;
            overflow = outside;
        }
        else
        {
            underflow = min is { } minimum && number < minimum;
            overflow = max is { } maximum && number > maximum;
        }

        var stepMismatch = HtmlInputTypes.AllowedStep(input, type) is { } step
            && !new HtmlInputTypes.StepPosition(number, HtmlInputTypes.StepBase(input, type), step).Aligned;
        return (underflow, overflow, stepMismatch);
    }

    public static string ValidationMessage(Element element)
    {
        if (!WillValidate(element))
        {
            return string.Empty;
        }

        var validity = Validity(element);
        if (validity.Valid)
        {
            return string.Empty;
        }

        if (element.FormAssociated is { } face)
        {
            return face.ValidationMessage;
        }

        if (validity.CustomError)
        {
            return element.CustomValidationMessage;
        }

        if (validity.ValueMissing)
        {
            return "Please fill out this field.";
        }

        if (validity.TypeMismatch)
        {
            return "Please enter a valid value.";
        }

        if (validity.PatternMismatch)
        {
            return "Please match the requested format.";
        }

        if (validity.TooLong)
        {
            return "Please shorten this text.";
        }

        if (validity.TooShort)
        {
            return "Please lengthen this text.";
        }

        if (validity.RangeUnderflow)
        {
            return "Please enter a larger value.";
        }

        if (validity.RangeOverflow)
        {
            return "Please enter a smaller value.";
        }

        return "Please enter a valid value.";
    }

    public static void SetCustomValidity(Element element, string message)
    {
        message = NormalizeNewlines(message);
        if (element.CustomValidationMessage != message)
        {
            element.CustomValidationMessage = message;
            element.NoteFormStateChanged();
        }
    }

    /// <summary>checkValidity(): fires a cancelable invalid event at an invalid candidate, or at
    /// each invalid control of a form, and returns whether all were valid.</summary>
    public static bool CheckValidity(Element element) =>
        element.LocalName == "form" ? StaticallyValidate(element).Count == 0 : CheckControl(element);

    /// <summary>reportValidity(). Starling shows no validation UI, so reporting is the same as
    /// checking.</summary>
    public static bool ReportValidity(Element element) => CheckValidity(element);

    private static bool CheckControl(Element control)
    {
        if (!WillValidate(control) || Validity(control).Valid)
        {
            return true;
        }

        control.DispatchEvent(new Event("invalid", new EventInit(Cancelable: true)));
        return false;
    }

    /// <summary>HTML §4.10.21.2: statically validate the constraints of a form. Fires invalid
    /// at each invalid control and returns those controls.</summary>
    public static IReadOnlyList<Element> StaticallyValidate(Element form)
    {
        var invalid = new List<Element>();
        foreach (var control in FormControls(form))
        {
            if (IsSubmittable(control) && WillValidate(control) && !Validity(control).Valid)
            {
                invalid.Add(control);
            }
        }

        foreach (var control in invalid)
        {
            control.DispatchEvent(new Event("invalid", new EventInit(Cancelable: true)));
        }

        return invalid;
    }
}
