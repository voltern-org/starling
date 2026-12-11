// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Starling.Dom.Events;
using Starling.RegExp;

namespace Starling.Dom;

/// <summary>A live view of an element's validity states (HTML §4.10.20.3). Each read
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

/// <summary>Constraint validation (HTML §4.10.20).</summary>
public static partial class HtmlFormControls
{
    // Pike program plus an optional .NET regex, or null when the pattern does not compile with the v flag.
    private static readonly ConcurrentDictionary<string, CompiledPattern?> Patterns = new(StringComparer.Ordinal);

    private sealed record CompiledPattern(CompiledRegex Pike, Regex? DotNet);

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
                var type = InputType(element);
                if (type is "hidden" or "reset" or "button")
                {
                    return false;
                }

                return !(HtmlInputTypes.SupportsReadOnly(type) && element.HasAttribute("readonly"));
            case "button":
                return InputType(element) == "submit";
            case "textarea":
                return !element.HasAttribute("readonly");
            default:
                return true;
        }
    }

    public static FormValidityState Validity(Element element)
    {
        // A form-associated custom element suffers exactly from the flags its
        // internals set.
        if (element.FormAssociated is { } face)
        {
            return face.Flags;
        }

        if (!WillValidate(element))
        {
            return FormValidityState.None;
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
                        ValueMissing = element.HasAttribute("required") && value.Length == 0,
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

    // [HTML] §4.10.20.3 badInput: the user agent cannot convert the typed text to a value. Only the types whose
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
            case "file":
                return input.HasAttribute("required");
            default:
                return HtmlInputTypes.SupportsRequired(type) && input.HasAttribute("required") && value.Length == 0;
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
    // pattern that does not compile sets no constraint. Safe patterns also match with the
    // .NET interpreter; anything else stays on the Pike VM and its step budget.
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

    private static CompiledPattern? Compile(string pattern)
    {
        var wrapped = "^(?:" + pattern + ")$";
        CompiledRegex pike;
        try
        {
            pike = CompiledRegex.Compile(wrapped, RegexFlags.UnicodeSets);
        }
        catch (RegexSyntaxException)
        {
            return null;
        }

        return new CompiledPattern(pike, TryCompileDotNet(wrapped));
    }

    // Script controls both the pattern and the value. The Pike VM runs with a step budget, and
    // the .NET interpreter with a match timeout. Exhausting either counts as not matching, so
    // the control stays invalid.
    private const long PatternStepBudget = 1_000_000;

    private static readonly TimeSpan PatternMatchTimeout = TimeSpan.FromMilliseconds(100);

    private static bool Matches(CompiledPattern compiled, string value)
    {
        if (compiled.DotNet is { } dotNet)
        {
            try
            {
                return dotNet.IsMatch(value);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        try
        {
            return compiled.Pike.Exec(value, 0, PatternStepBudget) is not null;
        }
        catch (Exception ex) when (ex is RegexBacktrackLimitException or RegexStepLimitException)
        {
            return false;
        }
    }

    private static Regex? TryCompileDotNet(string wrapped)
    {
        if (RewriteForDotNet(wrapped) is not { } source)
        {
            return null;
        }

        try
        {
            return new Regex(source, RegexOptions.ECMAScript | RegexOptions.CultureInvariant, PatternMatchTimeout);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // ECMAScript \w also contains U+0130 and U+0131. \s there is ASCII-only.
    private const string AsciiWordChars = "0-9A-Za-z_";

    private const string JsWhitespaceSet =
        "\\t-\\r \\u00a0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000\\ufeff";

    // .NET's ECMAScript \b and \B include U+0130 and U+0131. These lookarounds use the ASCII word set.
    private const string WordBoundary =
        "(?:(?<=^|[^0-9A-Za-z_])(?=[0-9A-Za-z_])|(?<=[0-9A-Za-z_])(?=$|[^0-9A-Za-z_]))";

    private const string NonWordBoundary =
        "(?:(?<=^|[^0-9A-Za-z_])(?=$|[^0-9A-Za-z_])|(?<=[0-9A-Za-z_])(?=[0-9A-Za-z_]))";

    // Null when the pattern is outside the single-code-unit subset. The caller keeps Pike.
    private static string? RewriteForDotNet(string source)
    {
        var sb = new StringBuilder(source.Length + 32);
        var inClass = false;
        var shorthandBefore = false;
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            if (c == '\\')
            {
                if (!TryAppendEscape(source, ref i, sb, inClass, ref shorthandBefore))
                {
                    return null;
                }

                continue;
            }

            if (char.IsSurrogate(c))
            {
                return null;
            }

            if (!inClass && c == '.')
            {
                return null;
            }

            if (c == '[')
            {
                if (inClass || (i + 1 < source.Length && source[i + 1] == '^'))
                {
                    return null;
                }

                inClass = true;
                shorthandBefore = false;
                sb.Append('[');
                continue;
            }

            if (inClass && c == ']')
            {
                inClass = false;
                shorthandBefore = false;
                sb.Append(']');
                continue;
            }

            // Intersection and subtraction. .NET reads both as ranges or literals.
            if (inClass && i + 1 < source.Length
                && ((c == '&' && source[i + 1] == '&') || (c == '-' && source[i + 1] == '-')))
            {
                return null;
            }

            if (!inClass && c == '(' && IsModifierGroup(source, i))
            {
                return null;
            }

            // .NET $ matches before a final newline. Non-multiline JS $ does not.
            if (!inClass && c == '$')
            {
                sb.Append("\\z");
                shorthandBefore = false;
                continue;
            }

            if (inClass && c == '-')
            {
                var besideShorthand = shorthandBefore || IsClassShorthand(source, i + 1);
                sb.Append(besideShorthand ? "\\-" : "-");
                shorthandBefore = false;
                continue;
            }

            sb.Append(c);
            shorthandBefore = false;
        }

        return sb.ToString();
    }

    private static bool TryAppendEscape(string source, ref int i, StringBuilder sb, bool inClass, ref bool shorthandBefore)
    {
        if (i + 1 >= source.Length)
        {
            return false;
        }

        var n = source[i + 1];
        switch (n)
        {
            case 'd':
                sb.Append("\\d");
                shorthandBefore = inClass;
                i++;
                return true;
            case 'w':
                AppendSet(sb, inClass, AsciiWordChars);
                shorthandBefore = inClass;
                i++;
                return true;
            case 's':
                AppendSet(sb, inClass, JsWhitespaceSet);
                shorthandBefore = inClass;
                i++;
                return true;
            case 'D' or 'W' or 'S' or 'p' or 'P' or 'q':
                return false;
            case 'b' when !inClass:
                sb.Append(WordBoundary);
                shorthandBefore = false;
                i++;
                return true;
            case 'B' when !inClass:
                sb.Append(NonWordBoundary);
                shorthandBefore = false;
                i++;
                return true;
            case 'u':
                if (!TryAppendUnicodeEscape(source, ref i, sb))
                {
                    return false;
                }

                shorthandBefore = false;
                return true;
            // .NET keeps a capture across iterations; JS clears it. Named refs too.
            case >= '1' and <= '9':
            case 'k':
                return false;
            default:
                if (char.IsSurrogate(n))
                {
                    return false;
                }

                sb.Append('\\').Append(n);
                shorthandBefore = false;
                i++;
                return true;
        }
    }

    private static void AppendSet(StringBuilder sb, bool inClass, string contents)
    {
        if (inClass)
        {
            sb.Append(contents);
            return;
        }

        sb.Append('[').Append(contents).Append(']');
    }

    private static bool IsClassShorthand(string source, int index)
        => index + 1 < source.Length && source[index] == '\\' && source[index + 1] is 'd' or 'w' or 's';

    private static bool IsModifierGroup(string source, int open)
        => open + 2 < source.Length && source[open + 1] == '?' && source[open + 2] is 'i' or 'm' or 's' or '-';

    // \u{…} above U+FFFF is a non-BMP atom. A surrogate escape can pair into one too.
    private static bool TryAppendUnicodeEscape(string source, ref int i, StringBuilder sb)
    {
        var start = i + 2;
        if (start >= source.Length)
        {
            return false;
        }

        int value;
        int last;
        if (source[start] == '{')
        {
            var j = start + 1;
            value = 0;
            var digits = 0;
            while (j < source.Length && Hex(source[j]) is >= 0 and var digit)
            {
                digits++;
                if (digits > 6)
                {
                    return false;
                }

                value = (value << 4) + digit;
                j++;
            }

            if (digits == 0 || j >= source.Length || source[j] != '}')
            {
                return false;
            }

            last = j;
        }
        else
        {
            if (start + 4 > source.Length)
            {
                return false;
            }

            value = 0;
            for (var k = 0; k < 4; k++)
            {
                if (Hex(source[start + k]) is not (>= 0 and var digit))
                {
                    return false;
                }

                value = (value << 4) + digit;
            }

            last = start + 3;
        }

        if (value > 0xFFFF || (value >= 0xD800 && value <= 0xDFFF))
        {
            return false;
        }

        sb.Append("\\u");
        sb.Append(value.ToString("x4"));
        i = last;
        return true;
    }

    private static int Hex(char c)
    {
        if (c is >= '0' and <= '9')
        {
            return c - '0';
        }

        if (c is >= 'a' and <= 'f')
        {
            return c - 'a' + 10;
        }

        if (c is >= 'A' and <= 'F')
        {
            return c - 'A' + 10;
        }

        return -1;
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
            && !HtmlInputTypes.IsStepAligned(number, HtmlInputTypes.StepBase(input, type), step);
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

    /// <summary>HTML §4.10.20.2: statically validate the constraints of a form. Fires invalid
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
