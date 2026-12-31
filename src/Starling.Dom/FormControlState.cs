// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

internal abstract class FormFileList
{
    public abstract string? FirstName { get; }

    public abstract IEnumerable<FormFile> Files { get; }
}

internal sealed record SubmissionData(Element Submitter, bool FromSubmitMethod, string Encoding, IReadOnlyList<FormDataEntry> Entries);

/// <summary>
/// HTML form control state that lives outside content attributes. A null checkedness or
/// selectedness means the control still follows its content attribute.
/// </summary>
internal sealed class FormControlState
{
    public OpaqueRange.Tracker? ValueRanges { get; set; }

    public FormFileList? SelectedFiles { get; set; }

    public (int X, int Y) ImageCoordinates { get; set; }

    /// <summary>The checkedness of an input once script or the user changed it. Setting it
    /// sets the dirty checkedness flag.</summary>
    public bool? Checkedness { get; set; }

    public bool Indeterminate { get; set; }

    // A transient drag position is neither a value nor part of the input's cloning steps.
    public double? SwitchPosition { get; set; }

    /// <summary>The selectedness of an option once script, the user or the select's
    /// selectedness algorithm changed it.</summary>
    public bool? Selectedness { get; private set; }

    /// <summary>An option's dirtiness: true once script or the user set its selectedness.</summary>
    public bool SelectednessDirty { get; private set; }

    /// <summary>True once the user edited the value. The tooLong and tooShort constraints
    /// apply only then.</summary>
    public bool UserEditedValue { get; set; }

    public bool BadEmailInput { get; set; }

    /// <summary>A text control's value before the first user edit since the user last committed it, or null when
    /// no user edit is uncommitted. A commit fires <c>change</c> only when the value now differs.</summary>
    public string? UncommittedEditBaseline { get; set; }

    /// <summary>Which visual line a text control's collapsed caret is on where a soft wrap makes
    /// its offset both the end of one line and the start of the next. Every selection change
    /// resets it to downstream.</summary>
    public Editing.CaretAffinity CaretAffinity { get; set; }

    public int SelectionApiVersion { get; set; }

    /// <summary>The user validity flag: true once the user committed a value or
    /// tried to submit the form, false again after a reset.</summary>
    public bool UserValidity { get; set; }

    /// <summary>A form's constructing entry list flag, set while its formdata
    /// event dispatches.</summary>
    public bool ConstructingEntryList { get; set; }

    public bool FiringSubmissionEvents { get; set; }

    // Available to the navigation handler only during the corresponding submission.
    public SubmissionData? Submission { get; set; }

    /// <summary>The output element's default value override, set once script assigned its value.</summary>
    public string? OutputDefaultOverride { get; set; }

    /// <summary>The element's ValidityState, which reads live state on each access.</summary>
    public ValidityState? Validity { get; set; }

    /// <summary>A select's options collection.</summary>
    public HtmlOptionsCollection? OptionsCollection { get; set; }

    /// <summary>The element's dataset map.</summary>
    public DomStringMap? Dataset { get; set; }

    /// <summary>A form's elements collection.</summary>
    public HtmlFormControlsCollection? ControlsCollection { get; set; }

    // A malformed document can leave a parser-associated control outside
    // its form. Cloning carries neither end of this association.
    public Element? ParserFormOwner { get; set; }
    public HashSet<Element>? ParserControls { get; set; }

    /// <summary>A form's past names map (HTML §4.10.3): the element each name last
    /// resolved to through the form's named getter.</summary>
    public Dictionary<string, Element>? PastNames { get; set; }

    /// <summary>The option a select's last selectedness setting algorithm left selected, or null for none, and the
    /// <see cref="SelectednessEpoch"/> after it ran.</summary>
    public SelectReset? LastReset { get; set; }

    public SelectedContentState? SelectedContent { get; set; }

    // These links are local to the select and are never copied by cloneNode().
    public Element? SelectedContentOwner { get; set; }
    public Element? SourceOption { get; set; }

    // Advances whenever any option's selectedness or disabledness may change, so a select's last reset result is
    // current only while it has not moved.
    private static long s_selectednessEpoch;

    public static long SelectednessEpoch => Volatile.Read(ref s_selectednessEpoch);

    public static void AdvanceSelectednessEpoch() => Interlocked.Increment(ref s_selectednessEpoch);

    public void SetSelectedness(bool selected, bool dirty)
    {
        if (Selectedness != selected)
        {
            AdvanceSelectednessEpoch();
        }

        Selectedness = selected;
        SelectednessDirty |= dirty;
    }

    /// <summary>Returns a clean option to its selected content attribute.</summary>
    public void ResetSelectedness()
    {
        AdvanceSelectednessEpoch();
        Selectedness = null;
        SelectednessDirty = false;
    }

    /// <summary>HTML cloning steps of input and option: checkedness, selectedness and their
    /// dirty flags carry over.</summary>
    public void CopyFrom(FormControlState source)
    {
        AdvanceSelectednessEpoch();
        Checkedness = source.Checkedness;
        Indeterminate = source.Indeterminate;
        Selectedness = source.Selectedness;
        SelectednessDirty = source.SelectednessDirty;
    }
}

/// <summary>The outcome of a select's selectedness setting algorithm: the one option it left selected, or null for
/// none, at <see cref="Epoch"/>.</summary>
internal readonly record struct SelectReset(long Epoch, Element? Selected);
