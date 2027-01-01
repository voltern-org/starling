namespace Starling.Css.Selectors;

public sealed record SelectorList(IReadOnlyList<ComplexSelector> Selectors)
{
    public static SelectorList Empty { get; } = new([]);

    // Forgiven items have no selector. Only the CSSOM serializer needs them.
    internal IReadOnlyList<(int Index, string Text)>? InvalidItems { get; init; }
}

public sealed record ComplexSelector(IReadOnlyList<ComplexSelectorPart> Parts)
{
    public CompoundSelector RightmostCompound => Parts[^1].Compound;

    public Specificity Specificity => SpecificityCalculator.Calculate(this);

    /// <summary>The first pseudo-element in the rightmost compound. The
    /// selector index uses it to find the originating slot or host.</summary>
    public PseudoElement? TargetPseudoElement
    {
        get
        {
            if (Parts.Count == 0)
            {
                return null;
            }
            // Indexed loop: this property is read once per selector match, and foreach
            // over the interface-typed list boxes a List enumerator each time.
            var simples = RightmostCompound.SimpleSelectors;
            for (var i = 0; i < simples.Count; i++)
            {
                if (simples[i] is PseudoElementSelector pe)
                {
                    return pe.Kind;
                }
            }
            return null;
        }
    }

    /// <summary>The last pseudo-element, which takes the declarations. For
    /// example, a slot originates <c>::slotted(em)::before</c>, but the
    /// declarations style the assigned element's <c>::before</c>.</summary>
    internal PseudoElement? FinalPseudoElement
    {
        get
        {
            if (Parts.Count > 0)
            {
                var simples = RightmostCompound.SimpleSelectors;
                for (var i = simples.Count - 1; i >= 0; i--)
                {
                    if (simples[i] is PseudoElementSelector pe)
                    {
                        return pe.Kind;
                    }
                }
            }
            return null;
        }
    }
}

public sealed record ComplexSelectorPart(
    CompoundSelector Compound,
    SelectorCombinator CombinatorFromPrevious);

public sealed record CompoundSelector(IReadOnlyList<SimpleSelector> SimpleSelectors);

public enum SelectorCombinator
{
    None,
    Descendant,
    Child,
    NextSibling,
    SubsequentSibling,
    Column,
}

public abstract record SimpleSelector;

/// <summary>The nesting selector <c>&amp;</c> before a parent rule is substituted.
/// In the absence of a parent style rule it matches as <c>:where(:scope)</c>.</summary>
public sealed record NestingSelector : SimpleSelector
{
    internal static NestingSelector Instance { get; } = new();
}

/// <summary>A type selector. <c>Namespace</c> is the prefix as written: null
/// for none, <c>*</c> for any, empty for <c>|</c>.</summary>
public sealed record TypeSelector(string LocalName, string? Namespace = null) : SimpleSelector
{
    /// <summary>The namespace an element must be in: null for any, empty for none.</summary>
    public string? NamespaceUri { get; init; }
    internal string HtmlLocalName { get; } = Starling.Common.Text.AsciiCase.Lowercase(LocalName);
    internal string? SerializedPrefix { get; init; } = Namespace;
}

/// <summary>A universal selector. <c>Namespace</c> is the prefix as written:
/// null for none, <c>*</c> for any, empty for <c>|</c>.</summary>
public sealed record UniversalSelector(string? Namespace = null) : SimpleSelector
{
    /// <summary>The namespace an element must be in: null for any, empty for none.</summary>
    public string? NamespaceUri { get; init; }
    internal string? SerializedPrefix { get; init; } = Namespace;

    // Omitting this star would remove a namespace constraint inside :is(), :where() or :not().
    internal bool KeepStar { get; init; }
}

public sealed record IdSelector(string Id) : SimpleSelector;

public sealed record ClassSelector(string ClassName) : SimpleSelector;

/// <summary>Selectors 5 §2.1. The prefix includes the trailing hyphens
/// and excludes the asterisk.</summary>
public sealed record ClassPrefixSelector(string Prefix) : SimpleSelector;

public sealed record AttributeSelector(
    string Name,
    AttributeOperator Operator,
    string? Value,
    AttributeValueCase Case) : SimpleSelector
{
    /// <summary>The name as the selector wrote it; <see cref="Name"/> is lower-cased. Attributes of elements outside
    /// the HTML namespace, or in a non-HTML document, match it case-sensitively.</summary>
    public required string WrittenName { get; init; }

    /// <summary>CSS Namespaces 3 §6.4: null for <c>[*|name]</c>, which matches any namespace; empty for no
    /// namespace (<c>[|name]</c> or no prefix); otherwise the URI of the declared prefix.</summary>
    public required string? NamespaceUri { get; init; }

    /// <summary>The prefix as written: null when there is none, <c>*</c> or empty for <c>[*|name]</c> and
    /// <c>[|name]</c>.</summary>
    public string? Prefix { get; init; }
}

/// <summary>How an attribute selector compares values (Selectors 4 §6.3).</summary>
public enum AttributeValueCase
{
    /// <summary>No flag: the document language decides. HTML compares some
    /// attributes of its elements without case.</summary>
    DocumentDefault = 0,

    /// <summary>The <c>i</c> flag.</summary>
    Insensitive,

    /// <summary>The <c>s</c> flag.</summary>
    Sensitive,
}

public enum AttributeOperator
{
    Exists,
    Equals,
    Includes,
    DashMatch,
    Prefix,
    Suffix,
    Substring,
}

public sealed record PseudoClassSelector(string Name, object? Argument = null) : SimpleSelector;

public record PseudoElementSelector(PseudoElement Kind, string Name) : SimpleSelector
{
    public PseudoElementSelector(string name)
        : this(PseudoElementHelpers.FromName(name), name.ToLowerInvariant()) { }
}

/// <summary>A functional pseudo-element selected by name. A null argument
/// denotes the universal argument, distinct from an escaped asterisk.</summary>
public sealed record NamedPseudoElementSelector(PseudoElement Kind, string? Argument)
    : PseudoElementSelector(Kind, Kind.ToCssName())
{
    /// <summary>The transition classes required by this selector.</summary>
    public IReadOnlyList<string> Classes { get; init; } = [];

    internal bool ImplicitWildcard { get; init; }
}

/// <summary>CSS Overflow 5 §3.2 <c>::scroll-button()</c> with its canonical
/// direction keyword or <c>*</c>.</summary>
public sealed record ScrollButtonSelector(string Direction)
    : PseudoElementSelector(PseudoElement.ScrollButton, "scroll-button");

/// <summary>CSS Shadow 1 §5.4 <c>::part()</c>: the elements of the
/// originating host's shadow tree that carry every one of
/// <paramref name="Names"/> in their part element map.</summary>
public sealed record PartSelector(IReadOnlyList<string> Names) : PseudoElementSelector(PseudoElement.Part, "part");

/// <summary>CSS Shadow 1 §3.2.4 <c>::slotted()</c>: the elements assigned,
/// after flattening, to the originating slot that match
/// <paramref name="Argument"/>.</summary>
public sealed record SlottedSelector(CompoundSelector Argument) : PseudoElementSelector(PseudoElement.Slotted, "slotted");

public enum PseudoElement
{
    Before,
    After,
    Marker,
    Placeholder,
    FirstLine,
    FirstLetter,
    Selection,
    Backdrop,
    FileSelectorButton,
    DetailsContent,
    Cue,
    // Functional pseudo-elements of CSS Shadow 1, whose subject is a real element.
    Part,
    Slotted,
    Unknown,
    Highlight,
    GrammarError,
    SpellingError,
    TargetText,
    SearchText,
    Picker,
    PickerIcon,
    Checkmark,
    ViewTransition,
    ViewTransitionGroup,
    ViewTransitionGroupChildren,
    ViewTransitionImagePair,
    ViewTransitionOld,
    ViewTransitionNew,
    ScrollMarker,
    ScrollMarkerGroup,
    ScrollButton,
}

public static class PseudoElementHelpers
{
    public static PseudoElement FromName(string name) => name.ToLowerInvariant() switch
    {
        "before" => PseudoElement.Before,
        "after" => PseudoElement.After,
        "marker" => PseudoElement.Marker,
        "placeholder" => PseudoElement.Placeholder,
        "first-line" => PseudoElement.FirstLine,
        "first-letter" => PseudoElement.FirstLetter,
        "selection" => PseudoElement.Selection,
        "backdrop" => PseudoElement.Backdrop,
        "file-selector-button" => PseudoElement.FileSelectorButton,
        "details-content" => PseudoElement.DetailsContent,
        "cue" => PseudoElement.Cue,
        "part" => PseudoElement.Part,
        "slotted" => PseudoElement.Slotted,
        "highlight" => PseudoElement.Highlight,
        "grammar-error" => PseudoElement.GrammarError,
        "spelling-error" => PseudoElement.SpellingError,
        "target-text" => PseudoElement.TargetText,
        "search-text" => PseudoElement.SearchText,
        "picker" => PseudoElement.Picker,
        "picker-icon" => PseudoElement.PickerIcon,
        "checkmark" => PseudoElement.Checkmark,
        "view-transition" => PseudoElement.ViewTransition,
        "view-transition-group" => PseudoElement.ViewTransitionGroup,
        "view-transition-group-children" => PseudoElement.ViewTransitionGroupChildren,
        "view-transition-image-pair" => PseudoElement.ViewTransitionImagePair,
        "view-transition-old" => PseudoElement.ViewTransitionOld,
        "view-transition-new" => PseudoElement.ViewTransitionNew,
        "scroll-marker" => PseudoElement.ScrollMarker,
        "scroll-marker-group" => PseudoElement.ScrollMarkerGroup,
        "scroll-button" => PseudoElement.ScrollButton,
        _ => PseudoElement.Unknown,
    };

    public static string ToCssName(this PseudoElement element) => element switch
    {
        PseudoElement.Before => "before",
        PseudoElement.After => "after",
        PseudoElement.Marker => "marker",
        PseudoElement.Placeholder => "placeholder",
        PseudoElement.FirstLine => "first-line",
        PseudoElement.FirstLetter => "first-letter",
        PseudoElement.Selection => "selection",
        PseudoElement.Backdrop => "backdrop",
        PseudoElement.FileSelectorButton => "file-selector-button",
        PseudoElement.DetailsContent => "details-content",
        PseudoElement.Cue => "cue",
        PseudoElement.Part => "part",
        PseudoElement.Slotted => "slotted",
        PseudoElement.Highlight => "highlight",
        PseudoElement.GrammarError => "grammar-error",
        PseudoElement.SpellingError => "spelling-error",
        PseudoElement.TargetText => "target-text",
        PseudoElement.SearchText => "search-text",
        PseudoElement.Picker => "picker",
        PseudoElement.PickerIcon => "picker-icon",
        PseudoElement.Checkmark => "checkmark",
        PseudoElement.ViewTransition => "view-transition",
        PseudoElement.ViewTransitionGroup => "view-transition-group",
        PseudoElement.ViewTransitionGroupChildren => "view-transition-group-children",
        PseudoElement.ViewTransitionImagePair => "view-transition-image-pair",
        PseudoElement.ViewTransitionOld => "view-transition-old",
        PseudoElement.ViewTransitionNew => "view-transition-new",
        PseudoElement.ScrollMarker => "scroll-marker",
        PseudoElement.ScrollMarkerGroup => "scroll-marker-group",
        PseudoElement.ScrollButton => "scroll-button",
        _ => "unknown",
    };

    internal static bool IsNamedViewTransition(this PseudoElement kind)
        => kind is PseudoElement.ViewTransitionGroup or PseudoElement.ViewTransitionGroupChildren
            or PseudoElement.ViewTransitionImagePair or PseudoElement.ViewTransitionOld or PseudoElement.ViewTransitionNew;
}

/// <summary>Argument for nth-style pseudos with optional "of S" filter (Selectors 4 §15.3).
/// <paramref name="IsValid"/> is false when the An+B microsyntax failed to parse — the
/// pattern then degrades to 0n+0 for matching, but CSSOM selectorText treats the whole
/// selector as a parse error.</summary>
public sealed record NthArgument(NthPattern Pattern, SelectorList? OfSelector = null, bool IsValid = true);

/// <summary>Argument for the functional <c>:heading()</c> pseudo-class (Selectors 5 §heading).
/// The argument is a comma-separated list of plain integers — each names a heading level to
/// match. <paramref name="IsValid"/> is false when the list failed to parse (e.g. An+B forms,
/// non-integers, an empty list); the selector then matches nothing.</summary>
public sealed record HeadingArgument(IReadOnlyList<int> Levels, bool IsValid = true);

public readonly record struct Specificity(int Ids, int Classes, int Types) : IComparable<Specificity>
{
    public static Specificity Zero => new(0, 0, 0);

    public int CompareTo(Specificity other)
    {
        var ids = Ids.CompareTo(other.Ids);
        if (ids != 0)
        {
            return ids;
        }

        var classes = Classes.CompareTo(other.Classes);
        if (classes != 0)
        {
            return classes;
        }

        return Types.CompareTo(other.Types);
    }

    public static Specificity operator +(Specificity left, Specificity right)
        => new(left.Ids + right.Ids, left.Classes + right.Classes, left.Types + right.Types);
}

public sealed record NthPattern(int A, int B)
{
    public bool Matches(int oneBasedIndex)
    {
        if (A == 0)
        {
            return oneBasedIndex == B;
        }

        // A negative offset can make this difference larger than int.MaxValue.
        var difference = (long)oneBasedIndex - B;
        if (difference % A != 0)
        {
            return false;
        }

        return difference / A >= 0;
    }
}
