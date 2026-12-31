// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using System.Text;
using Starling.Common.Encoding;
using Starling.Common.Text;
using Starling.Url;

namespace Starling.Dom;

public sealed record FormEntry(string Name, string Value);

public sealed record FormValidityState(
    bool ValueMissing,
    bool TypeMismatch,
    bool PatternMismatch,
    bool TooLong,
    bool TooShort,
    bool RangeUnderflow,
    bool RangeOverflow,
    bool StepMismatch,
    bool BadInput,
    bool CustomError)
{
    public static readonly FormValidityState None = new(false, false, false, false, false, false, false, false, false, false);

    public bool Valid => !(ValueMissing || TypeMismatch || PatternMismatch || TooLong || TooShort
        || RangeUnderflow || RangeOverflow || StepMismatch || BadInput || CustomError);
}

/// <summary>HTML form controls (HTML §4.10): values, checkedness, option selectedness, form
/// owners and the entry list.</summary>
public static partial class HtmlFormControls
{
    /// <summary>A listed element (HTML §4.10.2).</summary>
    public static bool IsFormControl(Element element) => (element.IsFormAssociatedCustomElement && element.CustomElementState == CustomElementState.Custom)
        || (element.Namespace == Element.HtmlNamespace && element.LocalName switch
        {
            "button" or "fieldset" or "input" or "object" or "output" or "select" or "textarea" => true,
            _ => false,
        });

    /// <summary>A submittable element (HTML §4.10.2).</summary>
    public static bool IsSubmittable(Element element) => element.IsFormAssociatedCustomElement
        || (element.Namespace == Element.HtmlNamespace && element.LocalName is "button" or "input" or "select" or "textarea");

    /// <summary>A labelable element (HTML §4.10.2).</summary>
    public static bool IsLabelable(Element element) => element.IsFormAssociatedCustomElement
        || (element.Namespace == Element.HtmlNamespace && element.LocalName switch
        {
            "input" => InputType(element) != "hidden",
            "button" or "meter" or "output" or "progress" or "select" or "textarea" => true,
            _ => false,
        });

    /// <summary>A control whose text the user edits.</summary>
    public static bool IsTextControl(Element element)
        => element.LocalName == "textarea"
            || (element.LocalName == "input" && HtmlInputTypes.OnEnter(element) == HtmlInputTypes.EnterAction.Field);

    /// <summary>An HTML input in the Password state.</summary>
    public static bool IsPasswordField(Element element)
        => element.Namespace == Element.HtmlNamespace && element.LocalName == "input" && InputType(element) == "password";

    /// <summary>The type state keyword of an input or button element.</summary>
    public static string InputType(Element element) => element.LocalName switch
    {
        "input" => HtmlInputTypes.TypeOf(element),
        "button" => HtmlInputTypes.TypeOf(element) switch
        {
            "reset" => "reset",
            "button" => "button",
            "submit" => "submit",
            // HTML §4.10.6. An Auto button can be a select's internal button or a command invoker.
            _ => element.ParentElement is { Namespace: Element.HtmlNamespace, LocalName: "select" }
                || element.HasAttributeNS(null, "commandfor") || element.HasAttributeNS(null, "command") ? "button" : "submit",
        },
        _ => (element.GetAttribute("type") ?? "text").Trim().ToLowerInvariant(),
    };

    /// <summary>HTML §4.10.2 submit button: a button in the Submit Button state, or an input
    /// whose type is submit or image.</summary>
    public static bool IsSubmitButton(Element element) =>
        element.Namespace == Element.HtmlNamespace
        && element.LocalName switch
        {
            "button" => InputType(element) == "submit",
            "input" => InputType(element) is "submit" or "image",
            _ => false,
        };

    // ---- values -------------------------------------------------------------------------

    public static string Value(Element element) => element.LocalName switch
    {
        "textarea" => NormalizeNewlines(element.InputValue ?? element.ChildText),
        "select" => SelectValue(element),
        "option" => OptionValue(element),
        "button" => element.GetAttribute("value") ?? element.TextContent.Trim(),
        "output" => element.TextContent,
        "input" => InputValue(element),
        _ => element.InputValue ?? element.GetAttribute("value") ?? string.Empty,
    };

    /// <summary>The text a text control shows and the user edits: the typed text while it differs from the
    /// sanitized value, else the value. Selection offsets count in it.</summary>
    public static string EditText(Element element) => element.UserText ?? Value(element);

    private static string InputValue(Element input)
    {
        var type = HtmlInputTypes.TypeOf(input);
        return HtmlInputTypes.ValueMode(type) switch
        {
            InputValueMode.Value => input.InputValue ?? DisplayedInputValue(input, type, input.GetAttribute("value") ?? "", out _),
            InputValueMode.DefaultOn => input.GetAttribute("value") ?? "on",
            InputValueMode.Filename => input.FormStateIfAny?.SelectedFiles?.FirstName is { } name ? @"C:\fakepath\" + name : "",
            _ => input.GetAttribute("value") ?? "",
        };
    }

    /// <summary>The value IDL setter of input, textarea and select.</summary>
    /// <exception cref="DomException">InvalidStateError for a non-empty value on a file input.</exception>
    public static void SetValue(Element element, string value)
    {
        switch (element.LocalName)
        {
            case "select":
                SelectOptionByValue(element, value);
                return;
            case "textarea":
                SetTextValue(element, value);
                element.FormStateIfAny?.ValueRanges?.ValueChanged(element);
                return;
            case "output":
                SetOutputValue(element, value);
                return;
            case "input":
                SetInputValue(element, value);
                element.FormStateIfAny?.ValueRanges?.ValueChanged(element);
                return;
            default:
                element.InputValue = value;
                return;
        }
    }

    private static void SetInputValue(Element input, string value)
    {
        var type = HtmlInputTypes.TypeOf(input);
        switch (HtmlInputTypes.ValueMode(type))
        {
            case InputValueMode.Value:
                SetTextValue(input, HtmlInputTypes.Sanitize(input, type, value));
                return;
            case InputValueMode.Filename:
                if (value.Length != 0)
                {
                    throw DomException.Create("InvalidStateError", "A file input's value can only be set to the empty string.");
                }

                if (input.FormStateIfAny?.SelectedFiles?.FirstName is not null)
                {
                    input.FormState.SelectedFiles = null;
                    input.NoteFormStateChanged();
                }

                return;
            default:
                input.SetAttribute("value", value);
                return;
        }
    }

    // Sets the dirty value and moves the cursor to the end when the value changed.
    private static void SetTextValue(Element control, string stored)
    {
        var old = EditText(control);
        control.InputValue = stored;
        var current = EditText(control);
        if (!string.Equals(old, current, StringComparison.Ordinal) && ApplySelection(control, current.Length, current.Length, "none"))
        {
            NoteSelectionChanged(control, fireSelect: false);
        }
    }

    /// <summary>A value change from user editing. Unlike the script setter it enables the
    /// tooLong and tooShort constraints.</summary>
    public static void SetValueFromUser(Element element, string value)
    {
        StoreUserValue(element, value);
        element.FormState.ValueRanges?.ValueChanged(element);
    }

    // Sliders always expose the sanitized value, including during a drag. A
    // movement within the same step does not make a new edit.
    internal static bool SetRangeValueFromUser(Element input, double number)
    {
        if (!double.IsFinite(number))
        {
            return false;
        }

        var value = HtmlInputTypes.Sanitize(input, "range", HtmlInputTypes.FormatFloat(number));
        if (HtmlInputTypes.StringToNumber("range", value) == HtmlInputTypes.StringToNumber("range", Value(input)))
        {
            return false;
        }

        input.InputValue = value;
        input.FormState.UserEditedValue = true;
        input.FormState.UncommittedEditBaseline = null;
        return true;
    }

    public static void ReplaceFromUser(Element element, string value, int start, int count)
        => TryReplaceFromUser(element, value, start, count, rejectInvalidNumber: false);

    internal static bool TryReplaceFromUser(Element element, string value, int start, int count, bool rejectInvalidNumber)
    {
        if (!StoreUserValue(element, value, rejectInvalidNumber))
        {
            return false;
        }
        element.FormState.ValueRanges?.Replace(Value(element), start, count);
        return true;
    }

    private static bool StoreUserValue(Element element, string value, bool rejectInvalidNumber = false)
    {
        var type = element.LocalName == "input" ? HtmlInputTypes.TypeOf(element) : null;
        string? number = null;
        if (type == "number" && !HtmlInputTypes.TryNumberEdit(value, out number) && rejectInvalidNumber)
        {
            return false;
        }
        element.FormState.UncommittedEditBaseline ??= Value(element);
        if (type is not null)
        {
            if (HtmlInputTypes.ValueMode(type) == InputValueMode.Value)
            {
                var badEmail = false;
                var stored = number ?? DisplayedInputValue(element, type, value, out badEmail);
                element.SetUserInput(stored, value, badEmail);
            }
            else
            {
                element.InputValue = value;
            }
        }
        else if (element.LocalName == "textarea")
        {
            SetTextValue(element, value);
        }
        else
        {
            SetValue(element, value);
        }

        element.FormState.UserEditedValue = true;
        return true;
    }

    /// <summary>Sets the value with the dirty flag but without moving the cursor, as
    /// setRangeText does.</summary>
    internal static void SetRelevantValue(Element control, string value)
    {
        if (control.LocalName == "input")
        {
            var type = HtmlInputTypes.TypeOf(control);
            control.InputValue = HtmlInputTypes.Sanitize(control, type, value);
        }
        else
        {
            control.InputValue = value;
        }
    }

    public static string NormalizeNewlines(string value) =>
        HtmlDocumentMembers.NormalizeLineEndings(value, HtmlLineEnding.LineFeed);

    /// <summary>The defaultValue of textarea and output.</summary>
    public static string DefaultValue(Element element) => element.LocalName switch
    {
        "output" => element.FormStateIfAny?.OutputDefaultOverride ?? element.TextContent,
        "textarea" => element.ChildText,
        _ => element.GetAttribute("value") ?? "",
    };

    public static void SetDefaultValue(Element element, string value)
    {
        switch (element.LocalName)
        {
            case "output":
                if (element.FormStateIfAny?.OutputDefaultOverride is null)
                {
                    element.TextContent = value;
                }
                else
                {
                    element.FormState.OutputDefaultOverride = value;
                }

                return;
            case "textarea":
                element.TextContent = value;
                return;
            default:
                element.SetAttribute("value", value);
                return;
        }
    }

    private static void SetOutputValue(Element output, string value)
    {
        output.FormState.OutputDefaultOverride ??= DefaultValue(output);
        output.TextContent = value;
    }

    // ---- checkedness ----------------------------------------------------------------------

    public static bool Checked(Element element)
        => element.LocalName == "input" && (element.FormStateIfAny?.Checkedness ?? element.HasAttribute("checked"));

    /// <summary>The checked IDL setter: sets checkedness and the dirty checkedness flag.</summary>
    public static void SetChecked(Element element, bool value)
    {
        if (element.LocalName != "input")
        {
            return;
        }

        var radio = InputType(element) == "radio";
        var groupHadChecked = radio && RadioGroupHasChecked(element);
        var was = Checked(element);
        element.FormState.Checkedness = value;
        CancelSwitchDrag(element);
        if (was != value)
        {
            NoteCheckednessChanged(element);
        }

        if (value && radio)
        {
            UncheckOtherRadios(element);
        }

        if (radio && groupHadChecked != RadioGroupHasChecked(element))
        {
            NoteRadioGroupCheckedChanged(element);
        }
    }

    private static void UncheckOtherRadios(Element radio)
    {
        foreach (var other in OtherRadioGroupMembers(radio))
        {
            if (Checked(other))
            {
                other.FormState.Checkedness = false;
                NoteCheckednessChanged(other);
            }
        }
    }

    private static bool RadioGroupHasChecked(Element radio) => Checked(radio) || OtherRadioGroupMembers(radio).Any(Checked);

    // [HTML] 4.16.3 :checked and 4.10.5.1.17 checkbox state: checkedness decides the input's :checked and, for a
    // required checkbox, its validity. A radio button's validity follows its whole group.
    private static void NoteCheckednessChanged(Element input)
    {
        input.NoteStatePseudoClassChange(ElementStatePseudoClass.Checked);
        input.OwnerDocument?.RecordLayoutMutation(input, LayoutChangeKind.LayoutRelevantAttr);
        if (InputType(input) == "checkbox" && input.HasAttribute("required"))
        {
            NoteValidityChanged(input);
        }
    }

    // [HTML] 4.16.3 :indeterminate and 4.10.5.1.18 radio button state: while no button of a group is checked,
    // every button of it matches :indeterminate, and suffers from being missing when one of them is required.
    private static void NoteRadioGroupCheckedChanged(Element radio)
    {
        var members = OtherRadioGroupMembers(radio).Prepend(radio).ToList();
        var required = members.Exists(member => member.HasAttribute("required"));
        foreach (var member in members)
        {
            member.NoteStatePseudoClassChange(ElementStatePseudoClass.Indeterminate);
            if (required)
            {
                NoteValidityChanged(member);
            }
        }
    }

    // [HTML] 4.16.3 :valid and :invalid: a form reads the controls it owns and a fieldset its descendants.
    private static void NoteValidityChanged(Element control)
    {
        control.NoteStatePseudoClassChange(ElementStatePseudoClass.Validity);
        FormOwner(control)?.NoteStatePseudoClassChange(ElementStatePseudoClass.Validity);
        for (var ancestor = control.ParentElement; ancestor is not null; ancestor = ancestor.ParentElement)
        {
            if (ancestor.LocalName == "fieldset" && ancestor.Namespace == Element.HtmlNamespace)
            {
                ancestor.NoteStatePseudoClassChange(ElementStatePseudoClass.Validity);
            }
        }
    }

    internal static void CancelSwitchDrag(Element element)
    {
        if (element.FormStateIfAny is { SwitchPosition: not null } state)
        {
            state.SwitchPosition = null;
            element.NoteFormStateChanged();
        }
    }

    public static bool Indeterminate(Element element) => element.FormStateIfAny?.Indeterminate ?? false;

    public static void SetIndeterminate(Element element, bool value)
    {
        if (Indeterminate(element) == value)
        {
            return;
        }

        element.FormState.Indeterminate = value;
        element.NoteFormStateChanged();
    }

    /// <summary>HTML §4.16.3 :indeterminate: a checkbox whose indeterminate flag is set, a radio
    /// button whose group has no checked button, or a progress element without a value.</summary>
    public static bool MatchesIndeterminate(Element element)
    {
        if (element.Namespace != Element.HtmlNamespace)
        {
            return false;
        }

        return element.LocalName switch
        {
            "input" => InputType(element) switch
            {
                "checkbox" => !element.HasAttribute("switch") && Indeterminate(element),
                "radio" => !Checked(element) && !OtherRadioGroupMembers(element).Any(Checked),
                _ => false,
            },
            "progress" => !element.HasAttribute("value"),
            _ => false,
        };
    }

    /// <summary>HTML §4.16.3 :default: a form's default button, a checkbox or radio button with
    /// a checked attribute, or an option with a selected attribute.</summary>
    public static bool IsDefault(Element element)
    {
        if (element.Namespace != Element.HtmlNamespace)
        {
            return false;
        }

        if (element.LocalName == "option")
        {
            return element.HasAttribute("selected");
        }

        if (element.LocalName == "input" && InputType(element) is "checkbox" or "radio")
        {
            return element.HasAttribute("checked");
        }

        return IsSubmitButton(element)
            && FormOwner(element) is { } form
            && ReferenceEquals(FormControls(form).FirstOrDefault(IsSubmitButton), element);
    }

    /// <summary>The other radio buttons in <paramref name="radio"/>'s group. A radio without a name has no group.</summary>
    internal static IEnumerable<Element> OtherRadioGroupMembers(Element radio)
    {
        var name = radio.GetAttribute("name") ?? string.Empty;
        if (name.Length == 0)
        {
            yield break;
        }

        var owner = FormOwner(radio);
        var root = TreeRoot(radio);
        for (Node? node = root; node is not null; node = node.NextInSubtree(root))
        {
            if (node is not Element { Namespace: Element.HtmlNamespace, LocalName: "input" } other || ReferenceEquals(other, radio))
            {
                continue;
            }

            if (InputType(other) != "radio")
            {
                continue;
            }

            if (!string.Equals(other.GetAttribute("name") ?? string.Empty, name, StringComparison.Ordinal))
            {
                continue;
            }

            if (!ReferenceEquals(FormOwner(other), owner))
            {
                continue;
            }

            yield return other;
        }
    }

    // ---- attribute and tree changes -------------------------------------------------------

    private static void UpdateRadioGroup(Element input)
    {
        if (InputType(input) != "radio")
        {
            return;
        }

        if (input.HasAttributeNS(null, "form") && input.OwnerDocument is { } document)
        {
            document.HasRadiosWithFormAttribute = true;
        }

        if (Checked(input))
        {
            UncheckOtherRadios(input);
        }
    }

    // Resolve the final owner directly. A temporary ownerless group would clear
    // the checked radio in a group the reassociated control never joined.
    private static void RadioTargetChanged(Node context, string? id)
    {
        if (string.IsNullOrEmpty(id) || !context.IsConnected
            || (context.OwnerDocument ?? context as Document)?.HasRadiosWithFormAttribute != true)
        {
            return;
        }

        var root = TreeRoot(context);
        for (Node? node = root; node is not null; node = node.NextInSubtree(root))
        {
            if (node is Element { Namespace: Element.HtmlNamespace, LocalName: "input" } input
                && input.GetAttributeNS(null, "form") == id && Checked(input) && InputType(input) == "radio")
            {
                UncheckOtherRadios(input);
            }
        }
    }

    internal static void AttributeChanged(Element element, string name, string? oldValue)
    {
        if (element.LocalName == "input" && name is "checked" or "disabled" or "type" or "switch")
        {
            CancelSwitchDrag(element);
        }

        if (name == "form" && element.LocalName != "img")
        {
            ClearParserFormOwner(element);
        }

        switch (element.LocalName, name)
        {
            case ("input", "checked"):
                if (element.FormStateIfAny?.Checkedness is null && element.HasAttribute("checked") && InputType(element) == "radio")
                {
                    UncheckOtherRadios(element);
                }

                break;
            case ("input", "type"):
                TypeChanged(element, oldValue);
                UpdateRadioGroup(element);
                break;
            case ("input", "name" or "form"):
                UpdateRadioGroup(element);
                break;
            case (_, "id"):
                RadioTargetChanged(element, oldValue);
                RadioTargetChanged(element, element.Id);
                break;
            case ("input", "value"):
                if (element.InputValue is null)
                {
                    ClampSelection(element);
                }

                element.FormStateIfAny?.ValueRanges?.ValueChanged(element);
                break;
            case ("input", "colorspace" or "alpha") when element.InputValue is { } color && InputType(element) == "color":
                // Without a dirty value the getter still reads the original value attribute.
                element.InputValue = HtmlInputTypes.Sanitize(element, "color", color);
                break;
            case ("input", "multiple") when element.InputValue is { } value && InputType(element) == "email":
                element.InputValue = HtmlInputTypes.Sanitize(element, "email", value);
                element.FormStateIfAny?.ValueRanges?.ValueChanged(element);
                break;
            case ("option", "selected") when oldValue is null || !element.HasAttribute("selected"):
                SelectedAttributeChanged(element, oldValue is not null);
                break;
            case ("select", "size"):
                ResetSelectedness(element, changed: false);
                break;
            case ("select", "multiple") when oldValue is null || !element.HasAttribute("multiple"):
                MultipleChanged(element);
                break;
            case ("option" or "optgroup", "disabled") when oldValue is null || !element.HasAttribute("disabled"):
                FormControlState.AdvanceSelectednessEpoch();
                if (ListOwner(element.ParentElement, out _) is { } owner)
                {
                    ResetSelectedness(owner, changed: false);
                }

                break;
        }
    }

    // HTML §4.10.5: the type attribute's change steps move the value between value modes.
    private static void TypeChanged(Element input, string? oldValue)
    {
        var oldType = HtmlInputTypes.TypeKeyword(oldValue);
        var newType = HtmlInputTypes.TypeOf(input);
        if (oldType == newType)
        {
            return;
        }

        OpaqueRange.DisconnectFrom(input);
        if (oldType == "file" && input.FormStateIfAny is { } state)
        {
            state.SelectedFiles = null;
        }

        var oldMode = HtmlInputTypes.ValueMode(oldType);
        var newMode = HtmlInputTypes.ValueMode(newType);
        if (oldMode == InputValueMode.Value && newMode is InputValueMode.Default or InputValueMode.DefaultOn)
        {
            if (input.InputValue is { Length: > 0 } value)
            {
                input.InputValue = null;
                input.SetAttribute("value", value);
            }

            input.InputValue = null;
        }
        else if (oldMode != InputValueMode.Value && newMode == InputValueMode.Value)
        {
            input.InputValue = null;
        }
        else if (newMode == InputValueMode.Filename)
        {
            input.InputValue = null;
        }
        else if (input.InputValue is { } dirty)
        {
            input.InputValue = HtmlInputTypes.Sanitize(input, newType, dirty);
        }

        if (!HtmlInputTypes.SupportsSelection(oldType) && HtmlInputTypes.SupportsSelection(newType))
        {
            input.SelectionStart = 0;
            input.SelectionEnd = 0;
            input.SelectionDirection = "none";
        }
        else
        {
            ClampSelection(input);
        }
    }

    private static void UpdateRadioGroups(Node parent, Node child, bool inserted)
    {
        // The fragment parser's synthetic root is not the radios' destination.
        if (child.OwnerDocument is { IsFragmentParserDocument: true })
        {
            return;
        }

        // In a detached tree only acquiring an ancestor form can change a group.
        // Do not rescan a detached subtree each time a wrapper is added.
        if (!parent.IsConnected && (!inserted || parent is not Element container
            || (container.LocalName != "form" && FormOwner(container) is null)))
        {
            return;
        }

        for (Node? node = child; node is not null; node = node.NextInSubtree(child))
        {
            if (node is not Element element)
            {
                continue;
            }

            if (element is { Namespace: Element.HtmlNamespace, LocalName: "input" }
                && (inserted || element.HasAttributeNS(null, "form")))
            {
                UpdateRadioGroup(element);
            }

            if (element.HasAttribute("id"))
            {
                RadioTargetChanged(parent, element.Id);
            }
        }
    }

    internal static void ChildrenChanged(Node parent, Node child, bool inserted, bool moving = false, bool replacingAll = false)
    {
        if (!inserted && child is Element subtree && subtree.OwnerDocument is { MayHaveParserFormOwners: true })
        {
            ResetSeparatedParserOwners(subtree, moving);
        }

        UpdateRadioGroups(parent, child, inserted);
        if (parent is Element { LocalName: "textarea", InputValue: null } textarea)
        {
            ClampSelection(textarea);
            textarea.FormStateIfAny?.ValueRanges?.ValueChanged(textarea);
        }

        if (moving || child is not Element root)
        {
            return;
        }

        if (root.OwnerDocument?.MayHoldSelectedContent != false
            && ((inserted && root.IsConnected) || AffectsContentOwner(parent)))
        {
            UpdateContentOwners(root, inserted, moving: false);
        }
        if (CanHoldOptions(root) && ListOwner(parent as Element, out var inGroup) is { } select)
        {
            var options = ChangedOptions.Of(root, inGroup);
            if (replacingAll && parent == select)
            {
                // No surviving option can become the fallback. Selecting one
                // on the way out would change its detached selectedness.
                select.FormState.LastReset = null;
                if (options.Selected != 0 || select.HasAttribute("multiple"))
                {
                    UpdateSelectedContent(select, SelectOperation.Queue);
                }
            }
            else if (options.Count != 0)
            {
                UpdateOptionList(select, root, options, inserted, moving: false);
            }
        }
    }

    internal static void SelectSubtreeMoved(Node child, Node oldParent)
    {
        if (child is not Element root)
        {
            return;
        }

        if (root.OwnerDocument?.MayHoldSelectedContent != false
            && (AffectsContentOwner(oldParent) || AffectsContentOwner(root.ParentNode)))
        {
            UpdateContentOwners(root, inserted: true, moving: true);
        }
        if (!CanHoldOptions(root))
        {
            return;
        }

        var before = ListOwner(oldParent as Element, out var oldGroup);
        var after = ListOwner(root.ParentElement, out var newGroup);
        var removed = before is null ? default : ChangedOptions.Of(root, oldGroup);
        var added = after is null ? default : ChangedOptions.Of(root, newGroup);
        if (before == after)
        {
            // Moving within a select keeps the selected option. A multiple select
            // must still put its clones into the new order.
            if (after is not null && (removed.Count != 0 || added.Count != 0))
            {
                var changed = removed.Count != added.Count && AskForReset(after);
                if (changed || removed.Selected != added.Selected || after.HasAttribute("multiple"))
                {
                    UpdateSelectedContent(after, SelectOperation.Queue);
                }
            }

            return;
        }

        if (before is not null && removed.Count != 0)
        {
            UpdateOptionList(before, root, removed, inserted: false, moving: true);
        }

        if (after is not null && added.Count != 0)
        {
            UpdateOptionList(after, root, added, inserted: true, moving: true);
        }
    }

    private static bool CanHoldOptions(Element root) => root is { Namespace: Element.HtmlNamespace, LocalName: "option" }
        || (root.FirstElementChild is not null && !StopsOptionList(root));

    private static void UpdateOptionList(Element select, Element root, ChangedOptions options, bool inserted, bool moving)
    {
        var changed = false;
        if (!(inserted ? ResetAfterInsertion(select, root, options, out changed) : ResetAfterRemoval(select, options)))
        {
            changed = AskForReset(select);
        }

        if ((!inserted || moving || root.IsConnected)
            && (changed || options.Selected != 0 || select.HasAttribute("multiple")))
        {
            UpdateSelectedContent(select, SelectOperation.Queue, postConnection: inserted && !moving);
        }
    }

    // The options an inserted or removed child brings to or takes from a list of options.
    private struct ChangedOptions
    {
        public int Count;
        public int Selected;
        public Element? LastSelected;
        public Element? FirstEnabled;
        public bool InGroup;

        public static ChangedOptions Of(Element child, bool inGroup)
        {
            var result = new ChangedOptions { InGroup = inGroup };
            var traversal = new OptionTraversal(child, includeRoot: true, inGroup);
            while (traversal.Next() is { } option)
            {
                result.Add(option);
            }

            return result;
        }

        private void Add(Element option)
        {
            Count++;
            if (OptionSelected(option))
            {
                Selected++;
                LastSelected = option;
            }

            if (FirstEnabled is null && !IsOptionDisabled(option))
            {
                FirstEnabled = option;
            }
        }
    }

    // The select's last reset result while no option's selectedness or disabledness changed since. After a reset, a
    // select without multiple has at most one selected option, and one with a display size of 1 has none only when
    // no option is enabled.
    private static SelectReset? CurrentReset(Element select)
        => select.FormStateIfAny?.LastReset is { } last && last.Epoch == FormControlState.SelectednessEpoch ? last : null;

    private static void RecordReset(Element select, Element? selected)
        => select.FormState.LastReset = new SelectReset(FormControlState.SelectednessEpoch, selected);

    // HTML §4.10.7. Inserting an already selected option deselects all
    // others, even if the new one precedes them in tree order.
    private static bool ResetAfterInsertion(Element select, Element child, ChangedOptions added, out bool changed)
    {
        changed = false;
        if (select.HasAttribute("multiple"))
        {
            return false;
        }

        var before = CurrentReset(select);
        if (added.LastSelected is { } selected)
        {
            if (before is null)
            {
                DeselectOthers(select, selected);
            }
            else
            {
                before.Value.Selected?.FormState.SetSelectedness(false, dirty: false);
                if (added.Selected > 1)
                {
                    DeselectAddedBut(child, selected, added.InGroup);
                }
            }

            RecordReset(select, selected);
            changed = true;
            return true;
        }

        if (before is null)
        {
            return false;
        }

        // After a reset without a selection in a drop-down, the first
        // enabled option added is also the first enabled one in the list.
        if (before.Value.Selected is null && DisplaySize(select) == 1 && added.FirstEnabled is { } first)
        {
            first.FormState.SetSelectedness(true, dirty: false);
            RecordReset(select, first);
            changed = true;
        }

        return true;
    }

    // The selectedness setting algorithm after a removal, from the select's last result.
    private static bool ResetAfterRemoval(Element select, ChangedOptions removed)
    {
        if (select.HasAttribute("multiple") || CurrentReset(select) is not { } before)
        {
            return false;
        }

        if (removed.Selected == 0)
        {
            return true;
        }

        if (removed.Selected > 1 || before.Selected is null)
        {
            return false;
        }

        Element? kept = null;
        if (DisplaySize(select) == 1 && FirstEnabledOption(select) is { } first)
        {
            first.FormState.SetSelectedness(true, dirty: false);
            kept = first;
        }

        RecordReset(select, kept);
        return true;
    }


    private static void DeselectAddedBut(Element child, Element kept, bool inGroup)
    {
        var traversal = new OptionTraversal(child, includeRoot: true, inGroup);
        while (traversal.Next() is { } option)
        {
            if (!ReferenceEquals(option, kept) && OptionSelected(option))
            {
                option.FormState.SetSelectedness(false, dirty: false);
            }
        }
    }

    private static Element? FirstEnabledOption(Element select)
    {
        var traversal = new OptionTraversal(select);
        while (traversal.Next() is { } option)
        {
            if (!IsOptionDisabled(option))
            {
                return option;
            }
        }

        return null;
    }

    /// <summary>HTML cloning steps of input, textarea, option and output.</summary>
    internal static void CloneState(Element source, Element clone)
    {
        clone.InputValue = source.InputValue;
        if (source.FormStateIfAny is { } state)
        {
            clone.FormState.CopyFrom(state);
        }
    }

    // ---- form owners and listed elements ---------------------------------------------------

    /// <summary>Only connected controls use an explicit form ID. Detached controls use their nearest ancestor form.</summary>
    public static Element? FormOwner(Element element)
    {
        if (element.Namespace != Element.HtmlNamespace)
        {
            return null;
        }

        if (element.FormStateIfAny?.ParserFormOwner is { } assigned)
        {
            return assigned;
        }

        if (element.IsConnected && IsFormControl(element) && element.GetAttributeNS(null, "form") is { } formId)
        {
            return formId.Length > 0 && FindById(element, formId) is { LocalName: "form", Namespace: Element.HtmlNamespace } explicitOwner
                ? explicitOwner
                : null;
        }

        for (Node? n = element.ParentNode; n is not null; n = n.ParentNode)
        {
            if (n is Element { LocalName: "form", Namespace: Element.HtmlNamespace } form)
            {
                return form;
            }
        }

        return null;
    }

    /// <summary>The form-associated element whose form IDL attribute this is: the owner for
    /// listed elements, the select's owner for an option, and the control's owner for a label.</summary>
    public static Element? FormOf(Element element) => element.LocalName switch
    {
        "option" => SelectOf(element) is { } select ? FormOwner(select) : null,
        "label" => LabeledControl(element) is { } control && IsFormControl(control) ? FormOwner(control) : null,
        "legend" => element.ParentElement is { LocalName: "fieldset" } fieldset ? FormOwner(fieldset) : null,
        _ => FormOwner(element),
    };

    /// <summary>The first element in tree order in <paramref name="context"/>'s tree with the ID.</summary>
    public static Element? FindById(Element context, string id)
    {
        if (id.Length == 0)
        {
            return null;
        }

        var root = TreeRoot(context);
        for (Node? node = root; node is not null; node = node.NextInSubtree(root))
        {
            if (node is Element candidate && candidate.Id == id)
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>The form's listed elements in tree order, including image buttons.</summary>
    public static IReadOnlyList<Element> FormControls(Element form)
    {
        if (form.LocalName != "form")
        {
            return Array.Empty<Element>();
        }

        var results = new List<Element>();
        foreach (var element in TreeRoot(form).DescendantElements())
        {
            if (IsFormControl(element) && ReferenceEquals(FormOwner(element), form))
            {
                results.Add(element);
            }
        }

        return results;
    }

    /// <summary>The elements of HTMLFormElement.elements: listed elements without image buttons.</summary>
    public static IReadOnlyList<Element> FormElements(Element form)
    {
        var controls = FormControls(form);
        var results = new List<Element>(controls.Count);
        foreach (var control in controls)
        {
            if (!(control.LocalName == "input" && InputType(control) == "image"))
            {
                results.Add(control);
            }
        }

        return results;
    }

    /// <summary>The listed elements that descend from a fieldset.</summary>
    public static IReadOnlyList<Element> FieldsetElements(Element fieldset)
    {
        var results = new List<Element>();
        foreach (var element in fieldset.DescendantElements())
        {
            if (IsFormControl(element))
            {
                results.Add(element);
            }
        }

        return results;
    }

    // ---- labels and lists -------------------------------------------------------------------

    /// <summary>The labeled control of a label element (HTML §4.10.4).</summary>
    public static Element? LabeledControl(Element label)
    {
        if (label.GetAttributeNS(null, "for") is { } id)
        {
            return FindById(label, id) is { } byId && IsLabelable(byId) ? byId : null;
        }

        foreach (var descendant in label.DescendantElements())
        {
            if (IsLabelable(descendant))
            {
                return descendant;
            }
        }

        return null;
    }

    /// <summary>The label elements whose labeled control is <paramref name="control"/>, in tree
    /// order, or null for an element that is not labelable.</summary>
    public static IReadOnlyList<Element>? Labels(Element control)
    {
        if (!IsLabelable(control))
        {
            return null;
        }

        var labels = new List<Element>();
        // A detached tree may itself be rooted at the label.
        var root = TreeRoot(control);
        for (Node? node = root; node is not null; node = node.NextInSubtree(root))
        {
            if (node is Element { LocalName: "label", Namespace: Element.HtmlNamespace } candidate
                && ReferenceEquals(LabeledControl(candidate), control))
            {
                labels.Add(candidate);
            }
        }

        return labels;
    }

    /// <summary>The input's suggestions source element, or null.</summary>
    public static Element? List(Element input)
    {
        if (!HtmlInputTypes.SupportsList(HtmlInputTypes.TypeOf(input)) || input.GetAttribute("list") is not { } id)
        {
            return null;
        }

        return FindById(input, id) is { LocalName: "datalist", Namespace: Element.HtmlNamespace } datalist ? datalist : null;
    }

    public static IReadOnlyList<Element> DatalistOptions(Element datalist)
    {
        var options = new List<Element>();
        foreach (var element in datalist.DescendantElements())
        {
            if (element.LocalName == "option")
            {
                options.Add(element);
            }
        }

        return options;
    }

    // ---- entry list and reset -----------------------------------------------------------

    // [Spec] HTML §4.10.11 textarea wrapping transformation: with wrap=hard, line feeds go into the
    // value so that no line is longer than cols characters. The spec leaves where to break to the
    // user agent. This breaks after the last space that fits, as soft wrapping does in a monospace
    // font, or at cols characters when a word is longer than the line.
    private static string TextareaWrappedValue(Element control)
    {
        var value = Value(control);
        if (!string.Equals(control.GetAttribute("wrap"), "hard", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        var cols = (int)ReflectedAttributes.GetUnsignedLong(control, "cols", 20);
        if (cols <= 0)
        {
            cols = 20;
        }

        var wrapped = new System.Text.StringBuilder(value.Length + (value.Length / cols));
        var lineStart = 0;
        var width = 0;
        var lastBreak = -1;
        for (var index = 0; index < value.Length;)
        {
            var c = value[index];
            if (c == '\n')
            {
                index++;
                wrapped.Append(value, lineStart, index - lineStart);
                lineStart = index;
                width = 0;
                lastBreak = -1;
                continue;
            }

            // Spaces at the end of a full line hang past it, as pre-wrap lets them.
            if (width == cols && c != ' ')
            {
                var breakAt = lastBreak > lineStart ? lastBreak : index;
                wrapped.Append(value, lineStart, breakAt - lineStart).Append('\n');
                lineStart = breakAt;
                index = breakAt;
                width = 0;
                lastBreak = -1;
                continue;
            }

            if (c == ' ')
            {
                lastBreak = index + 1;
            }

            width = Math.Min(width + 1, cols);
            index += char.IsSurrogatePair(value, index) ? 2 : 1;
        }

        return wrapped.Append(value, lineStart, value.Length - lineStart).ToString();
    }

    /// <summary>The entry list of <paramref name="form"/> with string values. A
    /// file value becomes its file name, as the URL-encoded and plain text
    /// encodings send it. Null while the form is already constructing its
    /// entry list.</summary>
    public static IReadOnlyList<FormEntry>? ConstructEntryList(Element form, Element? submitter = null)
    {
        if (ConstructFormDataEntries(form, submitter, WhatwgEncodingLabels.Canonical.Utf8) is not { } entries)
        {
            return null;
        }

        return ToNameValuePairs(entries);
    }

    public static IReadOnlyList<FormEntry> ToNameValuePairs(IReadOnlyList<FormDataEntry> entries)
    {
        var result = new List<FormEntry>(entries.Count);
        foreach (var entry in entries)
        {
            result.Add(entry switch
            {
                FormDataEntry.Text text => new FormEntry(text.Name, text.Value),
                FormDataEntry.File file => new FormEntry(file.Name, file.Value.Name),
                _ => throw new InvalidOperationException("Unknown form entry."),
            });
        }

        return result;
    }

    /// <summary>HTML §4.10.22.4 constructing the entry list. The document's
    /// formdata handler fires the formdata event and returns the entries the
    /// listeners left. Null while the form is already constructing its entry
    /// list, as from a formdata listener.</summary>
    public static IReadOnlyList<FormDataEntry>? ConstructFormDataEntries(Element form, Element? submitter, string encoding)
    {
        ArgumentNullException.ThrowIfNull(form);
        if (form.LocalName != "form")
        {
            return Array.Empty<FormDataEntry>();
        }

        if (form.FormState.ConstructingEntryList)
        {
            return null;
        }

        var entries = new List<FormDataEntry>();
        foreach (var control in FormControls(form))
        {
            AppendEntries(entries, control, submitter, encoding);
        }

        if (form.OwnerDocument is not { } document || !FormDataHandlers.TryGetValue(document, out var handler))
        {
            return entries;
        }

        form.FormState.ConstructingEntryList = true;
        try
        {
            return handler(form, entries);
        }
        finally
        {
            form.FormState.ConstructingEntryList = false;
        }
    }

    /// <summary>Sets how <paramref name="document"/> fires the formdata event:
    /// the handler takes a form and its entries and returns the entries after
    /// the event.</summary>
    public static void SetFormDataHandler(Document document,
        Func<Element, IReadOnlyList<FormDataEntry>, IReadOnlyList<FormDataEntry>> handler)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(handler);
        FormDataHandlers.AddOrUpdate(document, handler);
    }

    private static readonly ConditionalWeakTable<Document, Func<Element, IReadOnlyList<FormDataEntry>, IReadOnlyList<FormDataEntry>>> FormDataHandlers = [];

    // HTML §4.10.22.6. Entry-list observers see the original newlines.
    // Only encodings which use name-value pairs normalize file names, too.
    internal static (string Name, string Value) SubmissionPair(FormEntry entry)
        => (HtmlDocumentMembers.NormalizeLineEndings(entry.Name, HtmlLineEnding.Submission),
            HtmlDocumentMembers.NormalizeLineEndings(entry.Value, HtmlLineEnding.Submission));

    public static string UrlEncodedFormData(Element form)
    {
        var entries = ConstructEntryList(form) ?? [];
        using var builder = new UrlStringBuilder(stackalloc char[512]);
        foreach (var entry in entries)
        {
            var (name, value) = SubmissionPair(entry);
            builder.AppendFormField(name, value);
        }
        return builder.WrittenSpan.ToString();
    }

    /// <summary>The reset algorithm of a form (HTML §4.10.21.4), without the reset event.</summary>
    public static void ResetControls(Element form)
    {
        using var reactions = new CustomElementReactionScope(form);
        ResetControlValues(form);
    }

    internal static void ResetControlValues(Element form)
    {
        foreach (var control in FormControls(form))
        {
            ResetControl(control);
        }
    }

    private static void ResetControl(Element control)
    {
        SetUserValidityOf(control, value: false);
        if (control.IsFormAssociatedCustomElement)
        {
            control.OwnerDocument?.CustomElementReactionHost?.FormReset(control);
            return;
        }

        switch (control.LocalName)
        {
            case "input":
                control.InputValue = null;
                ClampSelection(control);
                if (control.FormStateIfAny is { } state)
                {
                    state.ValueRanges?.ValueChanged(control);
                    state.Checkedness = null;
                    state.SwitchPosition = null;
                    state.SelectedFiles = null;
                    state.UserEditedValue = false;
                    state.UncommittedEditBaseline = null;
                }

                control.NoteFormStateChanged();
                break;
            case "textarea":
                control.InputValue = null;
                ClampSelection(control);
                if (control.FormStateIfAny is { } textState)
                {
                    textState.ValueRanges?.ValueChanged(control);
                    textState.UserEditedValue = false;
                    textState.UncommittedEditBaseline = null;
                }

                break;
            case "select":
                foreach (var option in Options(control))
                {
                    option.FormState.ResetSelectedness();
                    option.FormState.SetSelectedness(option.HasAttribute("selected"), dirty: false);
                }

                AskForReset(control);
                UpdateSelectedContent(control, SelectOperation.Selection);
                control.NoteFormStateChanged();
                break;
            case "output":
                var value = DefaultValue(control);
                if (control.FormStateIfAny is { } outputState)
                {
                    outputState.OutputDefaultOverride = null;
                }

                control.TextContent = value;
                break;
        }
    }

    public static IReadOnlyList<string> AutocompleteSuggestions(Element element)
    {
        var values = new List<string>();
        if (element.GetAttribute("list") is { Length: > 0 } listId
            && element.OwnerDocument?.GetElementById(listId) is { LocalName: "datalist" } datalist)
        {
            foreach (var option in datalist.DescendantElements())
            {
                if (option.LocalName != "option")
                {
                    continue;
                }

                var value = OptionValue(option);
                if (value.Length > 0 && !values.Contains(value, StringComparer.Ordinal))
                {
                    values.Add(value);
                }
            }
        }

        var name = element.GetAttribute("name");
        if (!string.IsNullOrWhiteSpace(name) && AllowsAutocomplete(element))
        {
            foreach (var value in element.OwnerDocument?.GetAutocompleteValues(name) ?? Array.Empty<string>())
            {
                if (!values.Contains(value, StringComparer.Ordinal))
                {
                    values.Add(value);
                }
            }
        }
        return values;
    }

    public static void RecordAutocompleteSubmission(Element form)
    {
        if (form.LocalName != "form" || form.OwnerDocument is not { } document)
        {
            return;
        }

        foreach (var control in FormControls(form))
        {
            if (!AllowsAutocomplete(control))
            {
                continue;
            }

            var name = control.GetAttribute("name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            document.RecordAutocompleteValue(name, Value(control));
        }
    }


    // HTML §4.13.7.4 the entry construction algorithm of a form-associated custom element.
    private static void AppendFormAssociatedEntries(List<FormDataEntry> entries, Element control, FormValue? value)
    {
        if (value is FormValue.Entries list)
        {
            entries.AddRange(list.List);
            return;
        }

        if (value is null || control.GetAttribute("name") is not { Length: > 0 } name)
        {
            return;
        }

        entries.Add(value switch
        {
            FormValue.Text text => new FormDataEntry.Text(name, text.Value),
            FormValue.File file => new FormDataEntry.File(name, file.Value),
            _ => throw new InvalidOperationException("Unknown form value."),
        });
    }

    private static bool AllowsAutocomplete(Element element)
    {
        if (element.GetAttribute("autocomplete")?.Equals("off", StringComparison.OrdinalIgnoreCase) == true)
        {
            return false;
        }

        if (FormOwner(element)?.GetAttribute("autocomplete")?.Equals("off", StringComparison.OrdinalIgnoreCase) == true)
        {
            return false;
        }

        return !(element.LocalName == "input" && InputType(element) is "password" or "file");
    }

    /// <summary>HTML mutability of an input or select: not disabled, and for an input not
    /// readonly where readonly applies.</summary>
    public static bool IsMutable(Element element) =>
        !IsActuallyDisabled(element)
        && !(element.LocalName == "input"
            && HtmlInputTypes.SupportsReadOnly(InputType(element))
            && element.HasAttribute("readonly"));

    /// <summary>HTML §4.16.3: actual disabledness includes the nearest select for options and groups.</summary>
    public static bool IsActuallyDisabled(Element element)
    {
        var formAssociated = element.IsFormAssociatedCustomElement;
        if ((formAssociated || element.LocalName is "button" or "input" or "select" or "textarea" or "fieldset" or "optgroup" or "option")
            && element.HasAttribute("disabled"))
        {
            return true;
        }

        if (element.LocalName is "option" or "optgroup")
        {
            if (element.LocalName == "option" && IsOptionDisabled(element))
            {
                return true;
            }

            for (var parent = element.ParentElement; parent is not null; parent = parent.ParentElement)
            {
                if (parent is { LocalName: "select", Namespace: Element.HtmlNamespace })
                {
                    return IsActuallyDisabled(parent);
                }
            }

            return false;
        }

        if (!formAssociated && element.LocalName is not ("button" or "input" or "select" or "textarea" or "fieldset" or "object" or "output"))
        {
            return false;
        }

        Element? child = element;
        for (var ancestor = element.ParentElement; ancestor is not null; child = ancestor, ancestor = ancestor.ParentElement)
        {
            if (ancestor is not { LocalName: "fieldset", Namespace: Element.HtmlNamespace } || !ancestor.HasAttribute("disabled"))
            {
                continue;
            }

            if (child is { LocalName: "legend" } && ReferenceEquals(FirstLegend(ancestor), child))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static Element? FirstLegend(Element fieldset)
    {
        foreach (var child in fieldset.Children)
        {
            if (child.LocalName == "legend")
            {
                return child;
            }
        }

        return null;
    }

    internal static bool HasDatalistAncestor(Element element)
    {
        for (var ancestor = element.ParentElement; ancestor is not null; ancestor = ancestor.ParentElement)
        {
            if (ancestor is { LocalName: "datalist", Namespace: Element.HtmlNamespace })
            {
                return true;
            }
        }

        return false;
    }

    // ---- select and option ------------------------------------------------------------------

    /// <summary>The select's list of options in tree order (HTML §4.10.7).</summary>
    public static IReadOnlyList<Element> Options(Element select) => Options(select, includeGroups: false);

    internal static IReadOnlyList<Element> Options(Element select, bool includeGroups)
    {
        var options = new List<Element>();
        var traversal = new OptionTraversal(select);
        while (traversal.Next(includeGroups) is { } option)
        {
            options.Add(option);
        }

        return options;
    }

    /// <summary>The select whose list of options contains <paramref name="option"/>, or null.</summary>
    public static Element? SelectOf(Element option) =>
        option is { LocalName: "option", Namespace: Element.HtmlNamespace } ? ListOwner(option.ParentElement, out _) : null;

    // HTML §4.10.10. The list and its reverse lookup must skip exactly the same subtrees.
    private static bool StopsOptionList(Element element) => element is
        { Namespace: Element.HtmlNamespace, LocalName: "datalist" or "hr" or "option" or "selectedcontent" or "select" };

    private static Element? ListOwner(Element? parent, out bool inGroup)
    {
        inGroup = false;
        for (var ancestor = parent; ancestor is not null; ancestor = ancestor.ParentElement)
        {
            if (StopsOptionList(ancestor))
            {
                return ancestor.LocalName == "select" ? ancestor : null;
            }

            if (ancestor is { Namespace: Element.HtmlNamespace, LocalName: "optgroup" })
            {
                if (inGroup)
                {
                    return null;
                }

                inGroup = true;
            }
        }

        return null;
    }

    // Iterative preorder with a single group boundary. Insertion and removal also walk
    // detached roots, where there is no select ancestor to consult for each option.
    private struct OptionTraversal(Element root, bool includeRoot = false, bool inGroup = false)
    {
        private Element? _next = includeRoot ? root : root.FirstElementChild;
        private Element? _group;

        public Element? Next(bool includeGroups = false)
        {
            while (_next is { } element)
            {
                var skip = StopsOptionList(element);
                if (element is { Namespace: Element.HtmlNamespace, LocalName: "optgroup" })
                {
                    skip = inGroup || _group is not null;
                    if (!skip)
                    {
                        _group = element;
                    }
                }

                _next = skip ? null : element.FirstElementChild;
                for (var cursor = element; _next is null && cursor != root; cursor = cursor.ParentElement!)
                {
                    if (cursor == _group)
                    {
                        _group = null;
                    }

                    _next = cursor.NextElementSibling;
                }

                if (element is { Namespace: Element.HtmlNamespace, LocalName: "option" }
                    || (includeGroups && !skip && element is { Namespace: Element.HtmlNamespace, LocalName: "optgroup" }))
                {
                    return element;
                }
            }

            return null;
        }
    }

    /// <summary>The Option() legacy factory function (HTML §4.10.10). A null value leaves the
    /// value attribute absent. The selectedness is <paramref name="selected"/> even when
    /// <paramref name="defaultSelected"/> sets the selected attribute.</summary>
    public static Element CreateOption(Document document, string text, string? value, bool defaultSelected, bool selected)
    {
        var option = document.CreateElement("option");
        if (text.Length > 0)
        {
            option.AppendChild(document.CreateTextNode(text));
        }

        if (value is not null)
        {
            option.SetAttribute("value", value);
        }

        if (defaultSelected)
        {
            option.SetAttribute("selected", "");
        }

        option.FormState.SetSelectedness(selected, dirty: false);
        return option;
    }

    public static bool OptionSelected(Element option) =>
        option.FormStateIfAny?.Selectedness ?? option.HasAttribute("selected");

    /// <summary>The selected IDL setter of option.</summary>
    public static void SetOptionSelected(Element option, bool value)
    {
        option.FormState.SetSelectedness(value, dirty: true);
        if (SelectOf(option) is { } select)
        {
            if (value && !select.HasAttribute("multiple"))
            {
                DeselectOthers(select, option);
            }

            AskForReset(select);
            UpdateSelectedContent(select, SelectOperation.Selection);
            select.NoteFormStateChanged();
        }
        else
        {
            option.NoteFormStateChanged();
        }
    }

    private static void MultipleChanged(Element select)
    {
        var multiple = select.HasAttribute("multiple");
        if (!multiple)
        {
            Element? first = null;
            var traversal = new OptionTraversal(select);
            while (traversal.Next() is { } option)
            {
                if (OptionSelected(option))
                {
                    if (first is null)
                    {
                        first = option;
                    }
                    else
                    {
                        option.FormState.SetSelectedness(false, dirty: false);
                    }
                }
            }
        }

        ResetSelectedness(select, changed: true);
        if (multiple)
        {
            UpdateSelectedContent(select, SelectOperation.ReplaceOptions);
        }
    }

    private static void SelectedAttributeChanged(Element option, bool hadAttribute)
    {
        var state = option.FormStateIfAny;
        var selected = option.HasAttribute("selected");
        var changed = state?.SelectednessDirty != true && (state?.Selectedness ?? hadAttribute) != selected;
        if (changed)
        {
            option.FormState.SetSelectedness(selected, dirty: false);
        }

        if (SelectOf(option) is { } select)
        {
            if (changed && selected && !select.HasAttribute("multiple"))
            {
                DeselectOthers(select, option);
            }

            ResetSelectedness(select, changed);
        }
    }

    private static void ResetSelectedness(Element select, bool changed)
    {
        if (AskForReset(select) || changed)
        {
            UpdateSelectedContent(select, SelectOperation.Selection);
        }
    }

    private static void DeselectOthers(Element select, Element keep)
    {
        foreach (var other in Options(select))
        {
            if (!ReferenceEquals(other, keep) && OptionSelected(other))
            {
                other.FormState.SetSelectedness(false, dirty: false);
            }
        }
    }

    /// <summary>The display size of a select (HTML §4.10.7).</summary>
    public static int DisplaySize(Element select)
    {
        var size = ReflectedAttributes.GetNonNegativeLong(select, "size", 0);
        if (size > 0)
        {
            return (int)size;
        }

        return select.HasAttribute("multiple") ? 4 : 1;
    }

    /// <summary>Sets the selectedness of the options of <paramref name="select"/> that the user picked or dropped,
    /// marking each dirty. Only the options that changed restyle, unless the select is a drop-down, whose label
    /// shows the selection, or <c>required</c>, whose validity follows it.</summary>
    internal static void SetSelectednessFromUser(Element select, IReadOnlyList<Element> options, ReadOnlySpan<bool> selected)
    {
        var changed = false;
        for (var i = 0; i < options.Count; i++)
        {
            if (OptionSelected(options[i]) == selected[i])
            {
                continue;
            }

            options[i].FormState.SetSelectedness(selected[i], dirty: true);
            options[i].NoteStatePseudoClassChange(ElementStatePseudoClass.Checked);
            changed = true;
        }

        if (changed)
        {
            UpdateSelectedContent(select, SelectOperation.Selection);
            if (!IsListBox(select) || select.HasAttribute("required"))
            {
                select.NoteFormStateChanged();
            }
        }
    }

    /// <summary>[HTML] 4.10.7: a select with <c>multiple</c> or a display size above 1 shows a list box, and any
    /// other select a drop-down box.</summary>
    public static bool IsListBox(Element select) => select.HasAttribute("multiple") || DisplaySize(select) > 1;

    /// <summary>HTML §4.10.7: the selectedness setting algorithm.</summary>
    internal static bool AskForReset(Element select)
    {
        if (select.HasAttribute("multiple"))
        {
            if (select.FormStateIfAny is { } multiple)
            {
                multiple.LastReset = null;
            }

            return false;
        }

        var options = Options(select);
        Element? last = null;
        var count = 0;
        foreach (var option in options)
        {
            if (OptionSelected(option))
            {
                last = option;
                count++;
            }
        }

        if (count == 0 && DisplaySize(select) == 1)
        {
            foreach (var option in options)
            {
                if (!IsOptionDisabled(option))
                {
                    option.FormState.SetSelectedness(true, dirty: false);
                    last = option;
                    break;
                }
            }
        }
        else if (count > 1 && last is not null)
        {
            DeselectOthers(select, last);
        }

        RecordReset(select, last);
        return count > 1 || (count == 0 && last is not null);
    }

    public static bool IsOptionDisabled(Element option)
    {
        if (option.HasAttribute("disabled"))
        {
            return true;
        }

        for (var ancestor = option.ParentElement; ancestor is not null; ancestor = ancestor.ParentElement)
        {
            if (ancestor is { Namespace: Element.HtmlNamespace, LocalName: "optgroup" })
            {
                return ancestor.HasAttribute("disabled");
            }

            if (ancestor is { Namespace: Element.HtmlNamespace, LocalName: "select" or "hr" or "option" or "datalist" })
            {
                break;
            }
        }

        return false;
    }

    public static IReadOnlyList<Element> SelectedOptions(Element select)
    {
        var selected = new List<Element>();
        foreach (var option in Options(select))
        {
            if (OptionSelected(option))
            {
                selected.Add(option);
            }
        }

        return selected;
    }

    public static int SelectedIndex(Element select)
    {
        var options = Options(select);
        for (var i = 0; i < options.Count; i++)
        {
            if (OptionSelected(options[i]))
            {
                return i;
            }
        }

        return -1;
    }

    public static void SetSelectedIndex(Element select, int index)
    {
        var options = Options(select);
        for (var i = 0; i < options.Count; i++)
        {
            if (i == index)
            {
                options[i].FormState.SetSelectedness(true, dirty: true);
            }
            else
            {
                options[i].FormState.SetSelectedness(false, dirty: false);
            }
        }

        UpdateSelectedContent(select, SelectOperation.Selection);
        select.NoteFormStateChanged();
    }

    internal static Element? FirstSelectedOption(Element select)
    {
        var traversal = new OptionTraversal(select);
        while (traversal.Next() is { } option)
        {
            if (OptionSelected(option))
            {
                return option;
            }
        }

        return null;
    }

    private static string SelectValue(Element select)
        => FirstSelectedOption(select) is { } option ? OptionValue(option) : string.Empty;

    private static void SelectOptionByValue(Element select, string value)
    {
        var matched = false;
        foreach (var option in Options(select))
        {
            if (!matched && string.Equals(OptionValue(option), value, StringComparison.Ordinal))
            {
                option.FormState.SetSelectedness(true, dirty: true);
                matched = true;
            }
            else
            {
                option.FormState.SetSelectedness(false, dirty: false);
            }
        }

        UpdateSelectedContent(select, SelectOperation.Selection);
        select.NoteFormStateChanged();
    }

    /// <summary>The option's index in its select's list of options, or 0.</summary>
    public static int OptionIndex(Element option)
    {
        if (SelectOf(option) is not { } select)
        {
            return 0;
        }

        var options = Options(select);
        for (var i = 0; i < options.Count; i++)
        {
            if (ReferenceEquals(options[i], option))
            {
                return i;
            }
        }

        return 0;
    }

    private static string OptionValue(Element option)
        => option.GetAttributeNS(null, "value") ?? OptionText(option);

    /// <summary>HTML §4.10.10. The rendered label includes image alternatives.</summary>
    public static string OptionLabel(Element option) =>
        option.GetAttributeNS(null, "label") is { Length: > 0 } label ? label : OptionText(option, includeAltText: true);

    /// <summary>The option's text IDL attribute excludes image alternatives.</summary>
    public static string OptionText(Element option) => OptionText(option, includeAltText: false);

    private static string OptionText(Element option, bool includeAltText)
    {
        if (option.FirstChild is Text { NextSibling: null } only)
        {
            return HtmlDocumentMembers.StripAndCollapseAsciiWhitespace(only.Data);
        }

        var text = new StringBuilder();
        for (var node = option.FirstChild; node is not null;)
        {
            switch (node)
            {
                case Text data:
                    text.Append(data.Data);
                    break;
                case Element { Namespace: Element.HtmlNamespace, LocalName: "img" } image:
                    if (includeAltText)
                    {
                        text.Append(image.GetAttributeNS(null, "alt"));
                    }

                    node = node.NextAfterSubtree(option);
                    continue;
                case Element { Namespace: Element.HtmlNamespace or Svg.SvgElement.SvgNamespace, LocalName: "script" }:
                    node = node.NextAfterSubtree(option);
                    continue;
            }

            node = node.NextInSubtree(option);
        }

        return HtmlDocumentMembers.StripAndCollapseAsciiWhitespace(text.ToString());
    }

    internal static Node TreeRoot(Node node)
    {
        var root = node;
        while (root.ParentNode is not null)
        {
            root = root.ParentNode;
        }

        return root;
    }
}
