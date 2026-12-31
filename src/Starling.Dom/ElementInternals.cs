// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;

namespace Starling.Dom;

/// <summary>A file held in a form entry or a form-associated custom element's
/// value. The module that owns <c>File</c> supplies the subclass.</summary>
public abstract class FormFile
{
    private sealed class EmptyFile : FormFile
    {
        public override string Name => "";
    }

    public static FormFile Empty { get; } = new EmptyFile();

    /// <summary>The file name that form encodings without file bodies send.</summary>
    public abstract string Name { get; }
}

/// <summary>An entry of an entry list (HTML §4.10.22.4): a name with a string
/// or a file.</summary>
public abstract record FormDataEntry
{
    private FormDataEntry(string name) => Name = Utf16.ToWellFormed(name);

    public string Name { get; }

    public sealed record Text : FormDataEntry
    {
        public Text(string name, string value)
            : base(name) => Value = Utf16.ToWellFormed(value);

        public string Value { get; }
    }

    public sealed record File : FormDataEntry
    {
        public File(string name, FormFile value)
            : base(name) => Value = value;

        public FormFile Value { get; }
    }
}

/// <summary>The submission value or state of a form-associated custom element
/// (HTML §4.13.7.4): a string, a file or an entry list.</summary>
public abstract record FormValue
{
    private FormValue()
    {
    }

    public sealed record Text(string Value) : FormValue;

    public sealed record File(FormFile Value) : FormValue;

    public sealed record Entries(IReadOnlyList<FormDataEntry> List) : FormValue;
}

/// <summary>HTML §4.13.7.5 <c>ValidityStateFlags</c>, the Web IDL dictionary
/// that <c>setValidity</c> takes.</summary>
public sealed record ValidityStateFlags(
    bool ValueMissing,
    bool TypeMismatch,
    bool PatternMismatch,
    bool TooLong,
    bool TooShort,
    bool RangeUnderflow,
    bool RangeOverflow,
    bool StepMismatch,
    bool BadInput,
    bool CustomError);

/// <summary>The form-associated custom element state of an element whose
/// definition is form-associated.</summary>
internal sealed class FormAssociatedState
{
    public FormValue? SubmissionValue { get; set; }

    public FormValue? State { get; set; }

    public FormValidityState Flags { get; set; } = FormValidityState.None;

    public string ValidationMessage { get; set; } = string.Empty;

    public Element? ValidationAnchor { get; set; }

    /// <summary>The form owner last reported through formAssociatedCallback.</summary>
    public Element? NotifiedFormOwner { get; set; }

    /// <summary>The disabled state last reported through formDisabledCallback.</summary>
    public bool NotifiedDisabled { get; set; }
}

/// <summary>HTML §4.13.7 <c>ElementInternals</c>: the internals of an autonomous
/// custom element, created once by <c>attachInternals()</c>. The form members
/// throw NotSupportedError when the target is not form-associated.</summary>
public sealed class ElementInternals
{
    private readonly Dictionary<string, string> _ariaStrings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Element> _ariaElements = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<Element>> _ariaElementLists = new(StringComparer.Ordinal);

    internal ElementInternals(Element target)
    {
        Target = target;
        States = new CustomStateSet(target);
    }

    public Element Target { get; }

    /// <summary>The target's shadow root when it was attached while the target
    /// was precustomized or custom, else null.</summary>
    public ShadowRoot? ShadowRoot => Target.ShadowRoot is { AvailableToElementInternals: true } shadow ? shadow : null;

    public CustomStateSet States { get; }

    public Element? Form
    {
        get
        {
            RequireFormAssociated();
            return HtmlFormControls.FormOwner(Target);
        }
    }

    public bool WillValidate
    {
        get
        {
            RequireFormAssociated();
            return HtmlFormControls.WillValidate(Target);
        }
    }

    public ValidityState Validity
    {
        get
        {
            RequireFormAssociated();
            return HtmlFormControls.ValidityStateOf(Target);
        }
    }

    public string ValidationMessage => RequireFormAssociated().ValidationMessage;

    /// <summary>The validation anchor set by <see cref="SetValidity"/>, or null.</summary>
    /// <exception cref="DomException">NotSupportedError when the target is not form-associated.</exception>
    public Element? ValidationAnchor => RequireFormAssociated().ValidationAnchor;

    public IReadOnlyList<Element> Labels
    {
        get
        {
            RequireFormAssociated();
            return HtmlFormControls.Labels(Target) ?? [];
        }
    }

    /// <summary>The submission value set by <see cref="SetFormValue(FormValue?, FormValue?)"/>.</summary>
    /// <exception cref="DomException">NotSupportedError when the target is not form-associated.</exception>
    public FormValue? SubmissionValue => RequireFormAssociated().SubmissionValue;

    /// <summary>The state set by <see cref="SetFormValue(FormValue?, FormValue?)"/>.</summary>
    /// <exception cref="DomException">NotSupportedError when the target is not form-associated.</exception>
    public FormValue? State => RequireFormAssociated().State;

    /// <summary>Fires a cancelable <c>invalid</c> event when the target is an
    /// invalid candidate for constraint validation.</summary>
    /// <exception cref="DomException">NotSupportedError when the target is not form-associated.</exception>
    public bool CheckValidity()
    {
        RequireFormAssociated();
        return HtmlFormControls.CheckValidity(Target);
    }

    public bool ReportValidity()
    {
        RequireFormAssociated();
        return HtmlFormControls.ReportValidity(Target);
    }

    /// <summary><c>setFormValue(value)</c>: the state becomes the value too.
    /// The caller copies an entry list, so later changes to the source do not
    /// reach the element.</summary>
    /// <exception cref="DomException">NotSupportedError when the target is not form-associated.</exception>
    public void SetFormValue(FormValue? value) => SetFormValue(value, value);

    public void SetFormValue(FormValue? value, FormValue? state)
    {
        var face = RequireFormAssociated();
        face.SubmissionValue = value;
        face.State = state;
    }

    /// <summary>HTML §4.13.7.5 <c>setValidity</c>. A null message is an
    /// omitted one; a null anchor clears the validation anchor.</summary>
    /// <exception cref="DomException">NotSupportedError when the target is not
    /// form-associated, NotFoundError when the anchor is not a shadow-including
    /// inclusive descendant of the target.</exception>
    /// <exception cref="WebIdlTypeError">A flag is set and the message is empty.</exception>
    public void SetValidity(ValidityStateFlags validityFlags, string? message, Element? anchor)
    {
        ArgumentNullException.ThrowIfNull(validityFlags);
        var face = RequireFormAssociated();
        var flags = new FormValidityState(
            validityFlags.ValueMissing, validityFlags.TypeMismatch, validityFlags.PatternMismatch,
            validityFlags.TooLong, validityFlags.TooShort, validityFlags.RangeUnderflow,
            validityFlags.RangeOverflow, validityFlags.StepMismatch, validityFlags.BadInput, validityFlags.CustomError);
        var anyFlag = !flags.Valid;
        if (anyFlag && string.IsNullOrEmpty(message))
        {
            throw new WebIdlTypeError("A validity flag is set, so the message must not be empty.");
        }

        face.Flags = flags;
        face.ValidationMessage = anyFlag ? HtmlFormControls.NormalizeNewlines(message!) : string.Empty;
        Target.CustomValidationMessage = flags.CustomError ? face.ValidationMessage : string.Empty;
        Target.NoteFormStateChanged();

        // The flags stay set when the anchor is rejected.
        if (anchor is not null && !IsShadowIncludingInclusiveDescendant(anchor, Target))
        {
            throw DomException.Create("NotFoundError", "The validation anchor is not a shadow-including descendant of the element.");
        }

        face.ValidationAnchor = anchor;
    }

    public string? GetAriaString(string name) => _ariaStrings.GetValueOrDefault(name);

    /// <summary>Stores the default ARIA semantics value; null removes it.</summary>
    public void SetAriaString(string name, string? value)
    {
        if (value is null)
        {
            _ariaStrings.Remove(name);
        }
        else
        {
            _ariaStrings[name] = value;
        }
    }

    public Element? GetAriaElement(string name) => _ariaElements.GetValueOrDefault(name);

    public void SetAriaElement(string name, Element? value)
    {
        if (value is null)
        {
            _ariaElements.Remove(name);
        }
        else
        {
            _ariaElements[name] = value;
        }
    }

    public IReadOnlyList<Element>? GetAriaElements(string name) => _ariaElementLists.GetValueOrDefault(name);

    public void SetAriaElements(string name, IReadOnlyList<Element>? value)
    {
        if (value is null)
        {
            _ariaElementLists.Remove(name);
        }
        else
        {
            _ariaElementLists[name] = value.ToArray();
        }
    }

    private FormAssociatedState RequireFormAssociated() =>
        Target.FormAssociated ?? throw DomException.Create("NotSupportedError", "The target element is not a form-associated custom element.");

    private static bool IsShadowIncludingInclusiveDescendant(Node node, Node ancestor)
    {
        for (Node? current = node; current is not null; current = current is ShadowRoot shadow ? shadow.Host : current.ParentNode)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>HTML §4.13.7.6 <c>CustomStateSet</c>: the custom states of an
/// element, which <c>:state()</c> matches. Values keep insertion order.</summary>
public sealed class CustomStateSet
{
    private readonly Element _owner;
    private readonly List<string> _values = [];
    private readonly HashSet<string> _lookup = new(StringComparer.Ordinal);

    internal CustomStateSet(Element owner) => _owner = owner;

    public int Count => _values.Count;

    public IReadOnlyList<string> Values => _values;

    public bool Contains(string state) => _lookup.Contains(state);

    /// <summary>Adds a state and restyles the element. Returns false when the
    /// set already held it.</summary>
    public bool Add(string state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!_lookup.Add(state))
        {
            return false;
        }

        _values.Add(state);
        _owner.NoteStatePseudoClassChange(ElementStatePseudoClass.State);
        return true;
    }

    public bool Remove(string state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!_lookup.Remove(state))
        {
            return false;
        }

        _values.Remove(state);
        _owner.NoteStatePseudoClassChange(ElementStatePseudoClass.State);
        return true;
    }

    public void Clear()
    {
        if (_values.Count == 0)
        {
            return;
        }

        _values.Clear();
        _lookup.Clear();
        _owner.NoteStatePseudoClassChange(ElementStatePseudoClass.State);
    }
}
