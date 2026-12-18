// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;

namespace Starling.Dom;

/// <summary>The HTMLElement and form control members that the generated bindings call.</summary>
public static class HtmlElementMembers
{
    // Script elements whose "force async" flag is clear. A script starts
    // with the flag set unless a parser created it.
    private static readonly ConditionalWeakTable<Element, object> ParserOrdered = new();

    /// <summary>Clears the HTML "force async" flag of a script element.</summary>
    public static void ClearForceAsync(Element script)
    {
        ArgumentNullException.ThrowIfNull(script);
        ParserOrdered.AddOrUpdate(script, script);
    }

    /// <summary>Sets the HTML "force async" flag of a script element again,
    /// as "prepare the script element" does for a parser script that did not run.</summary>
    public static void SetForceAsync(Element script)
    {
        ArgumentNullException.ThrowIfNull(script);
        ParserOrdered.Remove(script);
    }

    extension(Element element)
    {
        public string Value
        {
            get => HtmlFormControls.Value(element);
            set => HtmlFormControls.SetValue(element, value);
        }

        public bool Checked
        {
            get => HtmlFormControls.Checked(element);
            set => HtmlFormControls.SetChecked(element, value);
        }

        public bool Indeterminate
        {
            get => HtmlFormControls.Indeterminate(element);
            set => HtmlFormControls.SetIndeterminate(element, value);
        }

        public bool Selected
        {
            get => HtmlFormControls.OptionSelected(element);
            set => HtmlFormControls.SetOptionSelected(element, value);
        }

        /// <summary>HTML <c>async</c>: true while the "force async" flag is set,
        /// otherwise the presence of the attribute. Setting it clears the flag.</summary>
        public bool Async
        {
            get => !ParserOrdered.TryGetValue(element, out _) || element.HasAttribute("async");
            set
            {
                ClearForceAsync(element);
                element.ToggleAttribute("async", value);
            }
        }

        public Element? Form => HtmlFormControls.FormOf(element);

        public string ControlType => element.LocalName switch
        {
            "select" => element.HasAttribute("multiple") ? "select-multiple" : "select-one",
            _ => element.LocalName,
        };

        public string ControlDefaultValue
        {
            get => HtmlFormControls.DefaultValue(element);
            set => HtmlFormControls.SetDefaultValue(element, value);
        }

        public int TextLength => HtmlFormControls.TextLength(element);

        public Element? SuggestionList => HtmlFormControls.List(element);

        public Element? LabelControl => HtmlFormControls.LabeledControl(element);

        // ---- constraint validation ------------------------------------------------------

        public bool WillValidate => HtmlFormControls.WillValidate(element);
        public ValidityState Validity => HtmlFormControls.ValidityStateOf(element);
        public string ValidationMessage => HtmlFormControls.ValidationMessage(element);
        public bool CheckValidity() => HtmlFormControls.CheckValidity(element);
        public bool ReportValidity() => HtmlFormControls.ReportValidity(element);
        public void SetCustomValidity(string message) => HtmlFormControls.SetCustomValidity(element, message);

        // ---- text selection -------------------------------------------------------------

        public int? ControlSelectionStart
        {
            get => HtmlFormControls.SelectionStartOf(element);
            set => HtmlFormControls.SetSelectionStart(element, value ?? 0);
        }

        public int? ControlSelectionEnd
        {
            get => HtmlFormControls.SelectionEndOf(element);
            set => HtmlFormControls.SetSelectionEnd(element, value ?? 0);
        }

        public string? ControlSelectionDirection
        {
            get => HtmlFormControls.SelectionDirectionOf(element);
            set => HtmlFormControls.SetSelectionDirection(element, value ?? "none");
        }

        public int TextAreaSelectionStart
        {
            get => element.SelectionStart;
            set => HtmlFormControls.SetSelectionStart(element, value);
        }

        public int TextAreaSelectionEnd
        {
            get => element.SelectionEnd;
            set => HtmlFormControls.SetSelectionEnd(element, value);
        }

        public string TextAreaSelectionDirection
        {
            get => element.SelectionDirection;
            set => HtmlFormControls.SetSelectionDirection(element, value);
        }

        public void SetSelectionRange(int start, int end, string? direction) =>
            HtmlFormControls.SetSelectionRangeChecked(element, unchecked((uint)start), unchecked((uint)end), direction);

        public void SelectText() => HtmlFormControls.SelectAll(element);

        // ---- numbers --------------------------------------------------------------------

        public void StepUp(int n) => HtmlFormControls.StepBy(element, n, up: true);

        public void StepDown(int n) => HtmlFormControls.StepBy(element, n, up: false);

        public double ProgressValue
        {
            get => HtmlElementAttributes.ProgressValue(element);
            set => element.SetAttribute("value", HtmlInputTypes.FormatFloat(value));
        }

        public double ProgressPosition => HtmlElementAttributes.ProgressPosition(element);

        // ---- select and option ----------------------------------------------------------

        public int SelectedIndex
        {
            get => HtmlFormControls.SelectedIndex(element);
            set => HtmlFormControls.SetSelectedIndex(element, value);
        }

        public int SelectLength
        {
            get => HtmlFormControls.Options(element).Count;
            set => HtmlOptionsCollection.For(element).SetLength(value);
        }

        public Element? SelectItem(int index) => HtmlOptionsCollection.For(element).Item(index);

        public Element? SelectNamedItem(string name) => HtmlOptionsCollection.For(element).NamedItem(name);

        public string OptionTextContent
        {
            get => HtmlFormControls.OptionText(element);
            set => element.TextContent = value;
        }

        public int OptionIndex => HtmlFormControls.OptionIndex(element);

        // ---- forms ------------------------------------------------------------------------

        public int FormLength => HtmlFormControls.FormElements(element).Count;

        public void Submit()
        {
            if (element.LocalName == "form")
            {
                HtmlActivation.Submit(element, element, submittedFromSubmitMethod: true, userInvolved: false);
            }
        }

        /// <summary>requestSubmit(). A null submitter means the form submits itself.</summary>
        /// <exception cref="DomException">NotFoundError when the submitter's form owner is another form.</exception>
        public void RequestSubmit(Element? submitter)
        {
            if (submitter is not null && !ReferenceEquals(HtmlFormControls.FormOwner(submitter), element))
            {
                throw DomException.Create("NotFoundError", "The submitter is not owned by this form.");
            }

            HtmlActivation.Submit(element, submitter ?? element, submittedFromSubmitMethod: false, userInvolved: false);
        }

        public void Reset() => HtmlActivation.Reset(element);

        // ---- HTMLElement --------------------------------------------------------------------

        public void Click() => HtmlActivation.Click(element);

        public void Focus(FocusOptions options) => HtmlFocus.FocusFromScript(element, options);

        public void Blur() => HtmlFocus.Unfocus(element);

        public bool Translate
        {
            get => HtmlElementAttributes.TranslationEnabled(element);
            set => element.SetAttribute("translate", value ? "yes" : "no");
        }

        public bool Draggable
        {
            get => HtmlElementAttributes.Draggable(element);
            set => element.SetAttribute("draggable", value ? "true" : "false");
        }

        public bool Spellcheck
        {
            get => HtmlElementAttributes.Spellcheck(element);
            set => element.SetAttribute("spellcheck", value ? "true" : "false");
        }

        public bool Autocorrect
        {
            get => HtmlElementAttributes.Autocorrect(element);
            set => element.SetAttribute("autocorrect", value ? "on" : "off");
        }

        public string WritingSuggestions
        {
            get => HtmlElementAttributes.WritingSuggestions(element) ? "true" : "false";
            set => element.SetAttribute("writingsuggestions", value);
        }

        public string Autocapitalize
        {
            get => HtmlElementAttributes.Autocapitalize(element);
            set => element.SetAttribute("autocapitalize", value);
        }

        public string ContentEditable
        {
            get => HtmlElementAttributes.ContentEditable(element);
            set => HtmlElementAttributes.SetContentEditable(element, value);
        }

        public bool IsContentEditable => HtmlElementAttributes.IsContentEditable(element);
    }
}
