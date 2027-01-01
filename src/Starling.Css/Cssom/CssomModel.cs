using System.Text;
using Starling.Css.CounterStyle;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;
using Starling.Css.Transforms;
using Starling.Css.Values;

namespace Starling.Css.Cssom;

/// <summary>What a declaration block holds, which decides the declarations
/// that are valid in it.</summary>
internal enum DeclarationContext
{
    Unknown = 0,

    /// <summary>Properties, as in a style rule.</summary>
    Style,

    /// <summary>The properties that a keyframe takes.</summary>
    Keyframe,

    /// <summary>The descriptors of <c>@font-face</c>.</summary>
    FontFace,

    /// <summary>The accepted positioning properties of <c>@position-try</c>.</summary>
    PositionTry,

    /// <summary>Local variables and the result of <c>@function</c>.</summary>
    Function,

    /// <summary>The descriptors of <c>@page</c> and properties.</summary>
    Page,
}

/// <summary>
/// A live, mutable CSSOM declaration block (CSSOM §6.6 CSSStyleDeclaration),
/// behind a style rule's <c>.style</c> and an element's inline style. The
/// block keeps its declarations as written, which the cascade reads, and
/// answers script from the longhands that they expand to.
/// </summary>
public sealed class CssomDeclarationBlock : CssStyleProperties
{
    private static readonly string[] LonghandNames = [.. PropertyRegistry.All.Select(PropertyRegistry.Name)];

    // A property that is a shorthand and also has a property ID, such as
    // text-decoration. The block holds its longhands, not the property.
    private static readonly bool[] IsShorthandId = [.. LonghandNames.Select(static name => PropertyRegistry.TryGetLonghands(name, out _))];

    private readonly DeclarationContext _context;
    private readonly Dom.Element? _inlineOwner;

    // The valid declarations in order. They feed the cascade unchanged, so
    // fallbacks such as `display:-webkit-box; display:flex` survive.
    private List<Written> _written;
    private IReadOnlyList<CssDeclaration> _declarations;
    private View? _view;
    private string? _cascadeKey;

    // Text is the value as setProperty stored it; null serializes the tokens.
    private sealed class Written(CssDeclaration declaration, string? text)
    {
        public CssDeclaration Declaration { get; } = declaration;

        public string? Text { get; } = text;

        /// <summary>What the declaration sets, kept so an edit of another
        /// declaration does not parse this one again.</summary>
        public Source? Source { get; set; }
    }

    // Value is what a shorthand sets the longhand to; null when the
    // declaration names the longhand, custom property or descriptor itself.
    // Reset marks a longhand that the shorthand's value leaves out.
    private readonly record struct Longhand(string Name, PropertyId? Id, CssValue? Value, string Text, bool Reset);

    // What one written declaration sets. Name has a legacy alias resolved.
    private sealed class Source(Written written, string name, string text, Longhand[] longhands)
    {
        public Written Written { get; } = written;

        public CssDeclaration Declaration => Written.Declaration;

        public string Name { get; } = name;

        public string Text { get; } = text;

        public Longhand[] Longhands { get; } = longhands;

        /// <summary>The number of <see cref="Longhands"/> whose value in the block is this declaration's.</summary>
        public int Live { get; set; }

        public bool Intact => Live == Longhands.Length;
    }

    private sealed class Entry(Longhand longhand, Source source)
    {
        public Longhand Longhand { get; } = longhand;

        public Source Source { get; } = source;

        /// <summary>The index in <see cref="View.Entries"/>.</summary>
        public int Position { get; set; }

        public string Name => Longhand.Name;

        // A system font has a shorthand name, but its UA-selected
        // longhands have no separate specified serialization.
        public string Text => Source.Declaration.PendingShorthand is not null
            || Source.Intact && Source.Name == "font" && PropertyRegistry.IsSystemFontKeyword(Source.Text)
            ? string.Empty : Longhand.Text;

        public bool Important => Source.Declaration.Important;

        // A longhand with a substitution function has no value until the cascade substitutes.
        public bool IsPending => Longhand.Value is null
            ? Longhand.Id is not null && CssValueParser.ContainsSubstitutionFunction(Source.Declaration.Value)
            : Longhand.Value is CssPendingSubstitution;
    }

    // CSSOM §6.6.1: the declarations of the block, one per longhand, custom
    // property or descriptor. Sources has one item per written declaration.
    private sealed record View(List<Source> Sources, List<Entry> Entries, Dictionary<string, Entry> ByName);

    /// <summary>An empty block of properties.</summary>
    public CssomDeclarationBlock()
        : this([], DeclarationContext.Style)
    {
    }

    /// <summary>A block of properties. A declaration whose name is not a
    /// property or whose value does not match the property's grammar is
    /// dropped.</summary>
    public CssomDeclarationBlock(IEnumerable<CssDeclaration> declarations)
        : this(declarations, DeclarationContext.Style)
    {
    }

    internal CssomDeclarationBlock(IEnumerable<CssDeclaration> declarations, DeclarationContext context, Dom.Element? inlineOwner = null)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        if (context == DeclarationContext.Unknown)
        {
            throw new ArgumentOutOfRangeException(nameof(context));
        }

        _context = context;
        _inlineOwner = inlineOwner;
        _written = [];
        foreach (var declaration in declarations)
        {
            if (IsValid(declaration))
            {
                var value = inlineOwner?.InlineStyleBaseUrl is { } url ? Cascade.ComputedUrls.WithBase(declaration, url) : declaration;
                _written.Add(new Written(value, null));
            }
        }

        _declarations = [.. _written.Select(static written => written.Declaration)];
    }

    private CssDeclaration ForEdit(CssDeclaration declaration)
        => _inlineOwner?.OwnerDocument?.BaseUrl is { } url ? Cascade.ComputedUrls.WithBase(declaration, url) : declaration;

    // CSS Syntax 3 §8.2, CSSOM §6.6: a declaration that is not valid in the
    // block's context is dropped.
    private bool IsValid(CssDeclaration declaration)
    {
        var name = declaration.Name.ToLowerInvariant();
        return _context switch
        {
            DeclarationContext.Style => IsValidProperty(declaration),
            DeclarationContext.PositionTry => !declaration.Important && CssomPositionTryDescriptors.Allows(name) && IsValidProperty(declaration),
            DeclarationContext.Function => !declaration.Important && (name == "result" || IsCustom(declaration.Name))
                && CssAttrArgument.ValidReferences(declaration.Value),
            DeclarationContext.Keyframe => !IsIgnoredInKeyframe(name) && IsValidProperty(declaration),
            DeclarationContext.FontFace => PropertyGrammar.MatchesDescriptor("@font-face", name, declaration.Value),
            DeclarationContext.Page => !TreeCounting.Contains(declaration.Value)
                && (PropertyGrammar.MatchesDescriptor("@page", name, declaration.Value) || name != "size" && IsValidProperty(declaration)),
            _ => false,
        };
    }

    // CSS Animations 1 §3: a keyframe ignores the properties that the
    // specification defines, except animation-timing-function.
    private static bool IsIgnoredInKeyframe(string name) => name is "animation" or "animation-name" or "animation-duration"
        or "animation-iteration-count" or "animation-direction" or "animation-play-state" or "animation-delay" or "animation-fill-mode";

    private static bool IsValidProperty(CssDeclaration declaration)
        => IsCustom(declaration.Name) || PropertyRegistry.Parse(declaration).Any();

    private static bool IsCustom(string name) => name.StartsWith("--", StringComparison.Ordinal);

    // view is the view of the new declarations when the caller has it, or null.
    private void Replace(List<Written> written, View? view)
    {
        _written = written;
        _declarations = [.. written.Select(static item => item.Declaration)];
        _view = view;
        _cascadeKey = null;
        Changed?.Invoke();
    }

    /// <summary>Runs after an edit changes the block. The owning rule sets it
    /// to update its sheet's cascade rules.</summary>
    internal Action? Changed { get; set; }

    /// <summary>The rule that owns the block. The rule sets it when it adopts the block.</summary>
    public override CssomRule? ParentRule => Owner;

    internal CssomRule? Owner { get; set; }

    /// <summary>The declarations in cascade form, as written. The list is
    /// the same object until an edit changes the block.</summary>
    internal IReadOnlyList<CssDeclaration> Declarations => _declarations;

    /// <summary>Text that is equal for two blocks only when
    /// <see cref="Declarations"/> gives the cascade the same input: the
    /// declarations as written. <see cref="CssText"/> cannot serve, because a
    /// longhand that waits for the substitution of its shorthand serializes
    /// as empty (CSS Variables 1 §3.2).</summary>
    internal string CascadeKey
    {
        get
        {
            if (_cascadeKey is { } key)
            {
                return key;
            }

            var sb = new StringBuilder();
            foreach (var written in _written)
            {
                if (written.Declaration.PendingShorthand is { } shorthand)
                {
                    // Distinguish a piece of one shorthand from an authored
                    // longhand with the same substitution text.
                    sb.Append('[').Append(shorthand).Append(']');
                }
                AppendDeclaration(sb, DeclaredName(written.Declaration), SourceOf(written).Text, written.Declaration.Important);
            }

            return _cascadeKey = sb.ToString();
        }
    }

    private Source SourceOf(Written written) => written.Source ??= Expand(written);

    private View Current => _view ??= BuildView();

    private View BuildView()
    {
        var sources = new List<Source>(_written.Count);
        var slots = new List<Entry?>();
        var byName = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var written in _written)
        {
            var source = SourceOf(written);
            source.Live = 0;
            sources.Add(source);
            foreach (var longhand in source.Longhands)
            {
                if (byName.TryGetValue(longhand.Name, out var existing))
                {
                    // CSS Cascade 5 §6.1: an important declaration wins over a later normal one.
                    if (existing.Important && !source.Declaration.Important)
                    {
                        continue;
                    }

                    existing.Source.Live--;
                    slots[existing.Position] = null;
                }

                var entry = new Entry(longhand, source) { Position = slots.Count };
                byName[longhand.Name] = entry;
                slots.Add(entry);
                source.Live++;
            }
        }

        var entries = new List<Entry>(byName.Count);
        foreach (var slot in slots)
        {
            if (slot is not null)
            {
                slot.Position = entries.Count;
                entries.Add(slot);
            }
        }

        return new View(sources, entries, byName);
    }

    private static string DeclaredName(CssDeclaration declaration)
        => IsCustom(declaration.Name) ? declaration.Name : declaration.Name.ToLowerInvariant();

    // The longhands that a declaration sets. A shorthand lists them in the
    // order of its grammar and resets those its value leaves out.
    private Source Expand(Written written)
    {
        var declaration = written.Declaration;
        var declared = DeclaredName(declaration);
        var text = written.Text ?? SerializeComponentValues(declared, declaration.Value);
        if (declared == "font-feature-settings" && !declaration.Value.Any(static item => item is CssFunction))
        {
            text = ValueText(OpenTypeSettings.SpecifiedFeatures(CssValueParser.Parse(declaration.Value)));
        }
        else if (declared == "font-language-override" && CssValueParser.Parse(declaration.Value) is CssString language)
        {
            text = ValueText(OpenTypeSettings.Language(language));
        }

        if (IsCustom(declared) || _context is DeclarationContext.FontFace or DeclarationContext.Function)
        {
            return Single(declared, null);
        }

        var name = PropertyRegistry.Unalias(declared);
        if (!CssValueParser.ContainsSubstitutionFunction(declaration.Value)
            && ImageSetParser.Normalize(CssRandom.Index(declaration.Value, name)) is { } normalized && !ReferenceEquals(normalized, declaration.Value))
        {
            declaration = declaration with { Value = normalized };
            text = SerializeComponentValues(declared, normalized);
        }
        text = PropertyRegistry.CssWideKeyword(declaration.Value) ?? CalculationText.Specified(declaration.Value) ?? text;
        if (!PropertyRegistry.IsCssWideKeyword(text)
            && !CssValueParser.ContainsSubstitutionFunction(declaration.Value)
            && name is "transform" or "translate" or "scale" or "rotate" or "transform-origin" or "perspective-origin" or "perspective"
            && TransformParser.CanonicalizeSpecified(declared, text) is { } transformText)
        {
            text = transformText;
        }
        if ((name is "list-style-type" or "counter-reset" or "counter-set" or "counter-increment"
                || name == "content" && CounterValues.HasCounter(declaration.Value))
            && !PropertyRegistry.IsCssWideKeyword(text)
            && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is { } counter and not CssPendingSubstitution)
        {
            text = CounterValues.Serialize(counter);
        }
        if (name is "animation-name" or "transition-property" or "animation-timeline" or "animation-range-start" or "animation-range-end"
            && PropertyRegistry.TryGetPropertyId(name, out var animation)
            && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is { } layer and not CssPendingSubstitution
            && !PropertyRegistry.IsCssWideKeyword(text))
        {
            text = AnimationText.Serialize(animation, layer);
        }
        if (name is "grid-template-rows" or "grid-template-columns" or "grid-auto-rows" or "grid-auto-columns"
            && !CssValueParser.ContainsSubstitutionFunction(declaration.Value))
        {
            text = ShorthandSerializer.GridTracks(text, declaration.Value);
        }
        if (name is "object-fit" or "object-position" && !PropertyRegistry.IsCssWideKeyword(text)
            && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is { } contentPosition and not CssPendingSubstitution)
        {
            text = ValueText(contentPosition);
        }
        if (name == "font-palette" && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is { } palette and not CssPendingSubstitution)
        {
            text = CssFontPalette.Serialize(palette);
        }
        if (name == "view-transition-name" && !PropertyRegistry.IsCssWideKeyword(text)
            && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is CssKeyword transitionName)
        {
            text = CssValueSerializer.TransitionName(transitionName);
        }
        if (name == "container-name" && !PropertyRegistry.IsCssWideKeyword(text)
            && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is { } names and not CssPendingSubstitution)
        {
            text = CssValueSerializer.ContainerName(names);
        }
        if (name is "position-area" or "anchor-name" or "anchor-scope" or "position-anchor"
            && !PropertyRegistry.IsCssWideKeyword(text)
            && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is { } anchorValue and not CssPendingSubstitution)
        {
            text = name == "position-area" ? CssAnchorArea.Serialize(anchorValue, computed: false) : CssValueSerializer.AnchorName(anchorValue);
        }
        if (name is "position-try-fallbacks" or "position-try-order" or "position-visibility"
            && !PropertyRegistry.IsCssWideKeyword(text)
            && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is { } option and not CssPendingSubstitution)
        {
            text = name == "position-try-fallbacks" ? CssPositionOption.Serialize(option, computed: false) : Cascade.ComputedStyle.ToCssText(option);
        }
        if (name == "grid-template-areas" && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is CssGridAreas areas)
        {
            text = areas.ToString();
        }
        if ((GridPlacement.IsLine(name) || name == "grid-auto-flow") && !PropertyRegistry.IsCssWideKeyword(text)
            && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is { } placement and not CssPendingSubstitution)
        {
            text = name == "grid-auto-flow" ? GridPlacement.AutoFlow(placement) : GridPlacement.Line(placement, declaration.Value);
        }
        if (name == "line-clamp" && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is CssLineClamp lineClamp)
        {
            text = lineClamp.Serialize(includeLegacy: declared == "line-clamp");
        }
        if (name == "d" && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is CssPathShape path)
        {
            text = path.ToString();
        }
        else if (name is "quotes" or "text-justify" && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is CssKeyword keyword)
        {
            text = keyword.Name;
        }
        else if (name is "text-box-edge" or "text-box-trim" && !PropertyRegistry.IsCssWideKeyword(text)
            && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is { } textBox and not CssPendingSubstitution)
        {
            text = ValueText(textBox);
        }
        else if (name == "hyphenate-limit-chars" && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is CssValueList limits
            && !text.Contains('('))
        {
            text = ValueText(CssHyphenationLimits.Specified(limits));
        }
        else if (name is "text-indent" or "white-space-trim" or "text-autospace" or "text-transform"
            && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is CssValueList ordered)
        {
            text = ValueText(ordered);
        }

        if ((name.StartsWith("font-variant-", StringComparison.Ordinal) || name is "text-decoration-line" or "text-underline-position"
            or "text-decoration-skip-self" or "text-decoration-skip-spaces" or "text-emphasis-style" or "text-emphasis-position" or "text-emphasis-skip")
            && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is { } variant and not CssPendingSubstitution)
        {
            text = ValueText(variant);
        }
        else if (name is "align-content" or "align-items" or "align-self" or "justify-items" or "justify-self" or "justify-content"
            or "row-gap" or "column-gap" or "flex-basis" or "flex-wrap" && !text.Contains('(')
            && PropertyRegistry.ParseSpecified(declaration).FirstOrDefault()?.Value is { } specifiedValue)
        {
            text = ValueText(specifiedValue);
        }
        else if (name is "ruby-align" or "ruby-position" or "ruby-merge" or "ruby-overhang" or "display" or "aspect-ratio" or "scroll-marker-group" or "margin-trim"
            && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is { } layout and not CssPendingSubstitution)
        {
            text = Cascade.ComputedStyle.ToCssText(name == "aspect-ratio" ? PropertyRegistry.ExpandRatio(layout) : layout);
        }
        else if (name == "text-shadow")
        {
            text = ShadowText.Specified(declaration.Value) ?? text;
        }
        else if (name == "text-decoration-inset" && PropertyRegistry.Parse(declaration).FirstOrDefault()?.Value is { } inset and not CssPendingSubstitution)
        {
            if (!text.Contains('('))
            {
                text = ValueText(inset);
            }
            else if (text.EndsWith(" 0", StringComparison.Ordinal))
            {
                text += "px";
            }
            else if (text.StartsWith("0 ", StringComparison.Ordinal))
            {
                text = "0px" + text[1..];
            }
        }
        else if (name == "font-size-adjust" && text.StartsWith("ex-height ", StringComparison.OrdinalIgnoreCase)
            && !CssValueParser.ContainsSubstitutionFunction(declaration.Value))
        {
            text = text["ex-height ".Length..];
        }

        if (_context == DeclarationContext.Page && name == "size")
        {
            return Single(declared, null);
        }
        if (!PropertyRegistry.TryGetLonghands(name, out var grammar))
        {
            return PropertyRegistry.TryGetPropertyId(name, out var id) ? Single(LonghandNames[(int)id], id) : Single(declared, null);
        }

        var values = new Dictionary<PropertyId, CssValue>();
        foreach (var parsed in PropertyRegistry.ParseSpecified(declaration))
        {
            if (!IsShorthandId[(int)parsed.Id])
            {
                values[parsed.Id] = parsed.Value;
            }
        }

        // An @page descriptor can share its name with a shorthand.
        if (values.Count == 0)
        {
            return Single(declared, null);
        }

        var colorName = name is "text-decoration" or "text-emphasis" ? DecorationColorName(declaration) : null;
        var longhands = new List<Longhand>(Math.Max(grammar.Count, values.Count));
        foreach (var id in grammar)
        {
            if (IsShorthandId[(int)id])
            {
                continue;
            }

            if (values.Remove(id, out var value))
            {
                var specified = id switch
                {
                    _ when name is "inset-inline" or "inset-block" && value is CssNumber { Value: 0 } => "0px",
                    PropertyId.TextDecorationColor or PropertyId.TextEmphasisColor when colorName is not null => colorName,
                    PropertyId.FontFamily when value is not CssPendingSubstitution => FontFamilyValueParser.Serialize(value),
                    _ when name == "font" && value is CssCalc calculation => CalculationText.SpecifiedFontTerm(calculation),
                    PropertyId.ContainerName when value is not CssPendingSubstitution => CssValueSerializer.ContainerName(value),
                    PropertyId.PositionTryFallbacks when value is not CssPendingSubstitution => CssPositionOption.Serialize(value, computed: false),
                    PropertyId.PositionTryOrder when value is CssKeyword order => order.Name,
                    PropertyId.ListStyleType when value is not CssPendingSubstitution => CounterValues.Serialize(value),
                    PropertyId.ListStyleImage when value is CssFunctionValue => CounterValues.SpecifiedImage(declaration.Value, value),
                    _ when AnimationText.Handles(id) && value is not CssPendingSubstitution => AnimationText.Serialize(id, value),
                    _ => ValueText(value),
                };
                longhands.Add(new Longhand(LonghandNames[(int)id], id, value, specified, Reset: false));
            }
            else
            {
                longhands.Add(new Longhand(LonghandNames[(int)id], id, PropertyRegistry.InitialValue(id), ShorthandSerializer.InitialText(id), Reset: true));
            }
        }

        foreach (var (id, value) in values)
        {
            longhands.Add(new Longhand(LonghandNames[(int)id], id, value, ValueText(value), Reset: false));
        }

        // CSSOM §6.7.2: a shorthand serializes in its shortest form. A value
        // with a substitution function keeps its tokens, as each can stand
        // for several components.
        if (longhands[0].Value is CssPendingSubstitution)
        {
            return new Source(written, name, text, [.. longhands]);
        }

        if (name == "gap" && !text.Contains('('))
        {
            text = longhands[0].Text == longhands[1].Text ? longhands[0].Text : $"{longhands[0].Text} {longhands[1].Text}";
        }

        if (name is "inset-inline" or "inset-block" && (longhands[0].Value is CssNumber || longhands[1].Value is CssNumber))
        {
            text = $"{longhands[0].Text} {longhands[1].Text}";
        }
        if (name == "list-style" && !PropertyRegistry.IsCssWideKeyword(longhands[0].Text))
        {
            text = ShorthandSerializer.ListStyle(longhands[0].Text, longhands[1].Text, longhands[2].Text);
        }
        if (name == "white-space" && !PropertyRegistry.IsCssWideKeyword(longhands[0].Text))
        {
            text = ShorthandSerializer.WhiteSpace(longhands[0].Text, longhands[1].Text, longhands[2].Text);
        }
        if (name == "text-spacing" && !PropertyRegistry.IsCssWideKeyword(longhands[0].Text))
        {
            text = ShorthandSerializer.TextSpacing(longhands[0].Text, longhands[1].Text);
        }
        if (name == "position-try" && !PropertyRegistry.IsCssWideKeyword(longhands[0].Text)
            && longhands[0].Value is not CssPendingSubstitution)
        {
            text = ShorthandSerializer.PositionTry(longhands[0].Text, longhands[1].Text);
        }
        if (name == "text-wrap" && !PropertyRegistry.IsCssWideKeyword(longhands[0].Text))
        {
            text = ShorthandSerializer.TextWrap(longhands[0].Text, longhands[1].Text);
        }

        if (name is "grid-row" or "grid-column" or "grid-area" && !PropertyRegistry.IsCssWideKeyword(longhands[0].Text))
        {
            for (var i = 0; i < longhands.Count; i++)
            {
                var line = longhands[i];
                longhands[i] = line with { Text = GridPlacement.Line(line.Value!, declaration.Value, i) };
            }
            text = name == "grid-area"
                ? ShorthandSerializer.GridArea([longhands[0].Text, longhands[1].Text, longhands[2].Text, longhands[3].Text])
                : ShorthandSerializer.GridLines(longhands[0].Text, longhands[1].Text);
        }

        if (name is "grid-template" or "grid" && !PropertyRegistry.IsCssWideKeyword(longhands[0].Text))
        {
            var parts = new string[longhands.Count];
            for (var i = 0; i < longhands.Count; i++)
            {
                var track = longhands[i];
                parts[i] = track.Id switch
                {
                    PropertyId.GridAutoFlow => GridPlacement.AutoFlow(track.Value!),
                    PropertyId.GridTemplateAreas => track.Text,
                    _ => ShorthandSerializer.GridTracks(track.Text, declaration.Value, track.Id),
                };
                longhands[i] = track with { Text = parts[i] };
            }
            text = name == "grid"
                ? ShorthandSerializer.Grid(parts)
                : ShorthandSerializer.GridTemplate(parts[0], parts[1], parts[2]);
        }

        if (name == "grid-lanes" && !PropertyRegistry.IsCssWideKeyword(longhands[0].Text))
        {
            text = ShorthandSerializer.GridLanes(longhands[0].Text, longhands[1].Text, longhands[2].Text, longhands[3].Text);
        }

        if (name == "contain-intrinsic-size" && longhands[0].Text == longhands[1].Text)
        {
            text = longhands[0].Text;
        }

        if (name == "transition" && !PropertyRegistry.IsCssWideKeyword(longhands[0].Text))
        {
            text = ShorthandSerializer.Transition(longhands[0].Text, longhands[1].Text, longhands[2].Text, longhands[3].Text, longhands[4].Text);
        }

        if (name is "animation" or "animation-range" && !PropertyRegistry.IsCssWideKeyword(longhands[0].Text)
            && longhands[0].Value is not CssPendingSubstitution)
        {
            var parts = new string[longhands.Count];
            for (var i = 0; i < longhands.Count; i++)
            {
                parts[i] = longhands[i].Text;
            }
            text = ShorthandSerializer.AnimationLayers(parts, range: name == "animation-range");
        }

        if (name != "flex" || longhands.Count != 3 || PropertyRegistry.IsCssWideKeyword(longhands[0].Text))
        {
            return new Source(written, name, ShorthandSerializer.Shortest(name, text), [.. longhands]);
        }

        // flex serializes its three longhands (CSS Flexbox 1 §7.1).
        if (text.Contains('('))
        {
            var (grow, shrink, basis) = ShorthandSerializer.FlexFunctions(text);
            longhands[0] = longhands[0] with { Text = grow ?? longhands[0].Text };
            longhands[1] = longhands[1] with { Text = shrink ?? longhands[1].Text };
            longhands[2] = longhands[2] with { Text = basis ?? longhands[2].Text };
        }

        return new Source(written, name, $"{longhands[0].Text} {longhands[1].Text} {longhands[2].Text}", [.. longhands]);

        Source Single(string single, PropertyId? id) => new(written, single, text, [new Longhand(single, id, null, text, Reset: false)]);
    }

    // A named color is specified as its keyword even though the cascade
    // stores its channels. Other keywords belong to a non-color longhand.
    private static string? DecorationColorName(CssDeclaration declaration)
    {
        foreach (var item in declaration.Value)
        {
            if (item is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var identifier } })
            {
                var key = identifier.ToLowerInvariant();
                if (CssTextDecoration.Component(key) < 0 && !PropertyRegistry.IsCssWideKeyword(key))
                {
                    return key;
                }
            }
        }

        return null;
    }

    // The specified value that a shorthand gave a longhand. A pending
    // substitution has none (CSS Variables 1 §3.2).
    internal static string ValueText(CssValue value)
    {
        if (value is CssPendingSubstitution)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        AppendValue(sb, value);
        return sb.ToString();
    }

    private static void AppendValue(StringBuilder sb, CssValue value)
    {
        switch (value)
        {
            case CssKeyword { Name: var name } when name.Equals("currentcolor", StringComparison.OrdinalIgnoreCase):
                sb.Append("currentcolor");
                break;
            case CssKeyword keyword:
                sb.Append(keyword.Ident);
                break;
            case CssString text:
                SelectorSerializer.AppendString(sb, text.Value);
                break;
            case CssUrl url:
                SelectorSerializer.AppendString(sb.Append("url("), url.Value);
                sb.Append(')');
                break;
            case CssValueList list:
                var start = sb.Length;
                foreach (var item in list.Values)
                {
                    // A top-level comma is stored as an empty keyword.
                    if (item is CssKeyword { Name: "" or "," })
                    {
                        sb.Append(',');
                        continue;
                    }

                    if (sb.Length > start)
                    {
                        sb.Append(' ');
                    }

                    AppendValue(sb, item);
                }

                break;
            case CssFunctionValue { Name: nameof(CssTokenType.LeftSquare) } group:
                CssValueSerializer.AppendSquareBlock(sb, group.Arguments, AppendValue);
                break;
            case CssFunctionValue function:
                sb.Append(function.Name).Append('(');
                for (var i = 0; i < function.Arguments.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(", ");
                    }

                    if (function.Name is "stylistic" or "styleset" or "character-variant" or "swash" or "ornaments" or "annotation"
                        && function.Arguments[i] is CssKeyword ident)
                    {
                        sb.Append(SelectorSerializer.SerializeIdent(ident.Ident));
                    }
                    else
                    {
                        AppendValue(sb, function.Arguments[i]);
                    }
                }

                sb.Append(')');
                break;
            default:
                sb.Append(Cascade.ComputedStyle.ToCssText(value));
                break;
        }
    }

    // CSSOM lowercases a property name unless it is a custom property, and a
    // legacy alias names its target.
    private string Key(string name)
    {
        name = name.Trim();
        if (IsCustom(name))
        {
            return name;
        }

        name = name.ToLowerInvariant();
        return _context == DeclarationContext.FontFace ? name : PropertyRegistry.Unalias(name);
    }

    private bool IsShorthand(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IReadOnlyList<PropertyId>? longhands)
    {
        longhands = null;
        return _context != DeclarationContext.FontFace && !(_context == DeclarationContext.Page && key == "size")
            && !IsCustom(key) && PropertyRegistry.TryGetLonghands(key, out longhands);
    }

    public override int Count => Current.Entries.Count;

    public override string ItemName(int index)
    {
        var entries = Current.Entries;
        return index >= 0 && index < entries.Count ? entries[index].Name : string.Empty;
    }

    public override string GetPropertyValue(string name)
    {
        var key = Key(name);
        var view = Current;
        var found = view.ByName.TryGetValue(key, out var entry);
        if (found && entry!.Longhand.Value is null)
        {
            return entry.Text;
        }

        if (IsShorthand(key, out var longhands))
        {
            return ShorthandValue(view, key, longhands, serialized: null, out _);
        }

        return found ? entry!.Text : string.Empty;
    }

    public override string GetPropertyPriority(string name)
    {
        var key = Key(name);
        var view = Current;
        var found = view.ByName.TryGetValue(key, out var entry);
        if (IsShorthand(key, out var longhands) && !(found && entry!.Longhand.Value is null))
        {
            // CSSOM §6.6.1: a shorthand is important when all of its longhands are.
            foreach (var id in longhands)
            {
                if (!IsShorthandId[(int)id] && (!view.ByName.TryGetValue(LonghandNames[(int)id], out var longhand) || !longhand.Important))
                {
                    return string.Empty;
                }
            }

            return "important";
        }

        return found && entry!.Important ? "important" : string.Empty;
    }

    // CSSOM §6.7.2 "serialize a CSS value" for a shorthand: its value from the
    // block's longhands; empty when the block lacks one, they differ in
    // importance or the shorthand cannot express them. A longhand in
    // `serialized` counts as missing.
    private string ShorthandValue(View view, string name, IReadOnlyList<PropertyId> longhands, HashSet<string>? serialized, out Entry[] entries)
    {
        // Most shorthands lack a longhand, so the check comes before the array.
        entries = [];
        var count = 0;
        foreach (var id in longhands)
        {
            if (IsShorthandId[(int)id])
            {
                continue;
            }

            if (!view.ByName.TryGetValue(LonghandNames[(int)id], out var entry) || serialized?.Contains(entry.Name) == true)
            {
                return string.Empty;
            }

            count++;
        }

        if (count == 0)
        {
            return string.Empty;
        }

        entries = new Entry[count];
        count = 0;
        foreach (var id in longhands)
        {
            if (!IsShorthandId[(int)id])
            {
                entries[count++] = view.ByName[LonghandNames[(int)id]];
            }
        }

        var wide = 0;
        foreach (var entry in entries)
        {
            if (entry.Important != entries[0].Important)
            {
                return string.Empty;
            }

            if (PropertyRegistry.IsCssWideKeyword(entry.Text))
            {
                wide++;
            }
        }

        // A CSS-wide keyword stands for a shorthand only when every longhand has it.
        if (wide > 0)
        {
            foreach (var entry in entries)
            {
                if (wide != entries.Length || !entry.Text.Equals(entries[0].Text, StringComparison.OrdinalIgnoreCase))
                {
                    return string.Empty;
                }
            }

            return entries[0].Text.ToLowerInvariant();
        }

        // The declaration of this shorthand still sets every longhand.
        var own = entries[0].Source is { Intact: true } source && source.Name == name ? source : null;
        foreach (var entry in entries)
        {
            // A value with a substitution function serializes only as its own declaration.
            if (entry.IsPending)
            {
                return own?.Text ?? string.Empty;
            }
        }

        // Its own text keeps what a longhand's value does not, such as a color name.
        if (own is not null && name is not ("font-variant" or "font-synthesis" or "text-decoration" or "text-emphasis"
            or "text-box" or "place-items" or "place-content" or "place-self" or "flex-flow")
            && (name != "font" || PropertyRegistry.IsSystemFontKeyword(own.Text)))
        {
            return own.Text;
        }

        var specified = ShorthandSerializer.SerializeSpecified(name, longhands, Text);
        if (specified.Length > 0)
        {
            return specified;
        }

        // The serializer of resolved values has no rules for specified ones,
        // so its text counts only when it sets the longhands to these values.
        var resolved = ShorthandSerializer.Serialize(name, longhands, Text);
        return resolved.Length > 0 && ExpandsTo(view, name, resolved) ? resolved : string.Empty;

        string Text(PropertyId id) => view.ByName.TryGetValue(LonghandNames[(int)id], out var longhand) ? longhand.Text : string.Empty;
    }

    // True when a declaration of the shorthand with this value gives each
    // longhand the text that the block holds for it.
    private bool ExpandsTo(View view, string shorthand, string value)
    {
        if (new CssParser($"{shorthand}: {value}").ParseDeclarationList() is not [var declaration] || !IsValid(declaration))
        {
            return false;
        }

        foreach (var longhand in Expand(new Written(declaration, null)).Longhands)
        {
            if (longhand.Id is not { } id || !view.ByName.TryGetValue(longhand.Name, out var entry)
                || !ShorthandSerializer.SameValue(id, entry.Text, longhand.Text))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>CSSOM §6.6.1 setProperty: stores a value that parses for the
    /// property; any other value leaves the block unchanged.</summary>
    public override void SetProperty(string name, string value, string? priority)
    {
        name = name.Trim();
        var key = IsCustom(name) ? name : name.ToLowerInvariant();
        var important = string.Equals(priority?.Trim(), "important", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrEmpty(value))
        {
            RemoveProperty(key);
            return;
        }

        // Custom properties take the value verbatim (trimmed); known properties
        // are canonicalized and validated.
        string stored;
        if (IsCustom(key))
        {
            stored = value.Trim();
        }
        else if (key.Equals("unicode-range", StringComparison.OrdinalIgnoreCase))
        {
            if (_context != DeclarationContext.FontFace)
            {
                return;
            }

            // CSS Syntax §4.3.10 <urange> — special canonicalization.
            var canonical = UrangeParser.Canonicalize(value);
            if (canonical is null)
            {
                return;
            }

            stored = canonical;
        }
        else
        {
            var canonical = Canonicalize(key, value);
            if (canonical is null)
            {
                return;
            }

            stored = canonical;
        }

        // A <urange> is checked on its text above, as its numeric tokens keep
        // no representation.
        var parsed = new CssParser($"{key}: {value}").ParseDeclarationList();
        if (parsed.Count == 0)
        {
            return;
        }

        var declaration = new CssDeclaration(key, parsed[0].Value, important);
        if (key != "unicode-range" && !IsValid(declaration))
        {
            return;
        }

        if (IsCustom(key))
        {
            if (CustomValueText(stored, declaration.Value) is not { } text)
            {
                return;
            }

            stored = text.Length == 0 ? " " : text;
        }

        Set(new Written(ForEdit(declaration), stored));
    }

    // The text that setProperty stores for a custom property, or null for a
    // value with a semicolon or `!` outside a block (CSS Variables 1 §2). A
    // value keeps its text when a semicolon can follow it. One that ends
    // inside a block, string, comment or escape would take the semicolon in,
    // so it serializes from its tokens, which ends each of them. The parsed
    // list serializes as its authored text, and a copy of it as its tokens.
    private static string? CustomValueText(string value, IReadOnlyList<CssComponentValue> tokens)
    {
        var tokenizer = new CssTokenizer(value + ";");
        var depth = 0;
        while (true)
        {
            var token = tokenizer.NextToken();
            switch (token.Type)
            {
                case CssTokenType.Eof:
                    return Cascade.ComputedStyle.SerializeCustomProperty([.. tokens]);
                case CssTokenType.Function or CssTokenType.LeftParen or CssTokenType.LeftSquare or CssTokenType.LeftBrace:
                    depth++;
                    break;
                case CssTokenType.RightParen or CssTokenType.RightSquare or CssTokenType.RightBrace when depth > 0:
                    depth--;
                    break;
                case CssTokenType.Semicolon when depth == 0:
                    return tokenizer.NextToken().Type == CssTokenType.Eof ? value : null;
                case CssTokenType.Delim when depth == 0 && token.Delimiter == '!':
                    return null;
            }
        }
    }

    // CSSOM §6.6.1 "set a CSS declaration". The new declaration takes the
    // place of the first one it replaces, unless a later declaration sets
    // some of its longhands; then it goes last, to win in the cascade.
    private void Set(Written written)
    {
        var view = Current;
        var incoming = SourceOf(written);
        var targets = new HashSet<string>(incoming.Longhands.Length, StringComparer.Ordinal);
        foreach (var longhand in incoming.Longhands)
        {
            targets.Add(longhand.Name);
        }

        var sources = view.Sources;
        var overlaps = new Overlap[sources.Count];
        var place = -1;
        var replaced = 0;
        var partial = false;
        var outranked = false;
        for (var i = 0; i < sources.Count; i++)
        {
            overlaps[i] = OverlapOf(sources[i], targets);
            switch (overlaps[i])
            {
                case Overlap.Whole:
                    replaced++;
                    if (place < 0 && sources[i].Live > 0)
                    {
                        place = i;
                    }

                    break;
                case Overlap.Part:
                    // A later declaration of some of the longhands would win over this slot.
                    place = -1;
                    partial = true;
                    outranked |= sources[i].Declaration.Important && !written.Declaration.Important;
                    break;
            }
        }

        // The declaration goes last when a later one is in the same logical
        // property group with the other mapping logic, so that it wins.
        if (place >= 0 && LaterDeclarationCrosses(view, place, incoming))
        {
            place = -1;
        }

        if (place >= 0 && replaced == 1 && !outranked && sources[place] is var same
            && same.Name == incoming.Name && same.Text == incoming.Text
            && same.Declaration.PendingShorthand == written.Declaration.PendingShorthand
            && same.Declaration.BaseUrl == written.Declaration.BaseUrl
            && same.Declaration.Important == written.Declaration.Important)
        {
            return;
        }

        // The frequent edit: a longhand takes the place of its own
        // declaration. The view changes in that one place.
        if (place >= 0 && replaced == 1 && !partial && incoming.Longhands.Length == 1 && sources[place].Longhands.Length == 1)
        {
            var entry = new Entry(incoming.Longhands[0], incoming) { Position = view.ByName[incoming.Longhands[0].Name].Position };
            incoming.Live = 1;
            sources[place] = incoming;
            view.Entries[entry.Position] = entry;
            view.ByName[entry.Name] = entry;
            _written[place] = written;
            Replace(_written, view);
            return;
        }

        var next = new List<Written>(sources.Count + 1);
        for (var i = 0; i < sources.Count; i++)
        {
            switch (overlaps[i])
            {
                case Overlap.Whole:
                    if (i == place)
                    {
                        next.Add(written);
                    }

                    break;
                case Overlap.Part when sources[i].Declaration.Important && !written.Declaration.Important:
                    AddRemainder(next, sources[i], targets);
                    break;
                default:
                    next.Add(sources[i].Written);
                    break;
            }
        }

        if (place < 0)
        {
            next.Add(written);
        }

        Replace(next, view: null);
    }

    private static bool LaterDeclarationCrosses(View view, int place, Source incoming)
    {
        List<(string Group, bool Logical)>? groups = null;
        foreach (var longhand in incoming.Longhands)
        {
            if (LogicalGroup(longhand.Name) is { } group)
            {
                (groups ??= []).Add(group);
            }
        }

        if (groups is null)
        {
            return false;
        }

        for (var i = place + 1; i < view.Sources.Count; i++)
        {
            var later = view.Sources[i];
            foreach (var longhand in later.Longhands)
            {
                if (LogicalGroup(longhand.Name) is not { } other
                    || !view.ByName.TryGetValue(longhand.Name, out var entry) || entry.Source != later)
                {
                    continue;
                }

                foreach (var own in groups)
                {
                    if (own.Group == other.Group && own.Logical != other.Logical)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private enum Overlap
    {
        None = 0,
        Part,
        Whole,
    }

    private static Overlap OverlapOf(Source source, HashSet<string> targets)
    {
        var count = 0;
        foreach (var longhand in source.Longhands)
        {
            if (targets.Contains(longhand.Name))
            {
                count++;
            }
        }

        return count == 0 ? Overlap.None : count == source.Longhands.Length ? Overlap.Whole : Overlap.Part;
    }

    // Adds the longhands of a shorthand that targets leaves, each as its own
    // declaration. The shorthand stays whole, and the result is false, when a
    // longhand's value has no text that parses back to it. A CSS-wide keyword
    // and a reset value need no check: their text is the value.
    private static bool AddRemainder(List<Written> next, Source source, HashSet<string> targets)
    {
        var rest = new List<Written>(source.Longhands.Length);
        foreach (var longhand in source.Longhands)
        {
            if (targets.Contains(longhand.Name))
            {
                continue;
            }

            if (longhand.Value is CssPendingSubstitution pending)
            {
                var remaining = source.Declaration with { Name = longhand.Name, PendingShorthand = pending.Property };
                rest.Add(new Written(remaining, source.Text));
                continue;
            }

            if (longhand.Id is not { } id || longhand.Value is not { } value || longhand.Text.Length == 0
                || new CssParser($"{longhand.Name}: {longhand.Text}").ParseDeclarationList() is not [var parsed]
                || PropertyRegistry.ParseSpecified(parsed).FirstOrDefault(declared => declared.Id == id) is not { } single
                || (!longhand.Reset && !PropertyRegistry.IsCssWideKeyword(longhand.Text)
                    && !CssValueEquality.DeepEquals(single.Value, value) && ValueText(single.Value) != longhand.Text))
            {
                next.Add(source.Written);
                return false;
            }

            if (source.Declaration.BaseUrl is { } url)
            {
                parsed = Cascade.ComputedUrls.WithBase(parsed, url);
            }

            rest.Add(new Written(parsed with { Important = source.Declaration.Important }, longhand.Text));
        }

        next.AddRange(rest);
        return true;
    }

    /// <summary>CSSOM §6.6.1 removeProperty: removes the property, or each
    /// longhand of a shorthand, and returns the value it had.</summary>
    public override string RemoveProperty(string name)
    {
        var key = Key(name);
        var old = GetPropertyValue(key);
        var targets = new HashSet<string>(StringComparer.Ordinal) { key };
        if (IsShorthand(key, out var longhands))
        {
            foreach (var id in longhands)
            {
                targets.Add(LonghandNames[(int)id]);
            }
        }

        var sources = Current.Sources;
        var next = new List<Written>(sources.Count);
        var changed = false;
        foreach (var source in sources)
        {
            switch (OverlapOf(source, targets))
            {
                case Overlap.Whole:
                    changed = true;
                    break;
                case Overlap.Part:
                    changed |= AddRemainder(next, source, targets);
                    break;
                default:
                    next.Add(source.Written);
                    break;
            }
        }

        if (changed)
        {
            Replace(next, view: null);
        }

        return old;
    }

    /// <summary>CSSOM §6.6.1 cssText. The getter follows "serialize a CSS
    /// declaration block": longhands that a shorthand can express serialize
    /// as that shorthand, at the place of the first of them.</summary>
    public override string CssText
    {
        get
        {
            var view = Current;
            var sb = new StringBuilder();
            var serialized = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in view.Entries)
            {
                if (serialized.Contains(entry.Name))
                {
                    continue;
                }

                if (entry.Longhand.Id is not { } id || !AppendShorthand(sb, view, id, serialized))
                {
                    AppendDeclaration(sb, entry.Name, entry.Text, entry.Important);
                    serialized.Add(entry.Name);
                }
            }

            return sb.ToString();
        }
        set
        {
            var written = new List<Written>();
            foreach (var declaration in new CssParser(value ?? string.Empty).ParseDeclarationList())
            {
                if (IsValid(declaration))
                {
                    written.Add(new Written(ForEdit(declaration), null));
                }
            }

            Replace(written, view: null);
        }
    }

    private static void AppendDeclaration(StringBuilder sb, string name, string value, bool important)
    {
        if (sb.Length > 0)
        {
            sb.Append(' ');
        }

        // A custom property name can hold characters that an identifier escapes.
        sb.Append(IsCustom(name) ? SelectorSerializer.SerializeIdent(name) : name).Append(": ").Append(value);
        if (important)
        {
            sb.Append(" !important");
        }

        sb.Append(';');
    }

    // Tries the shorthands of a longhand, the one with the most longhands first.
    private bool AppendShorthand(StringBuilder sb, View view, PropertyId longhand, HashSet<string> serialized)
    {
        if (_context == DeclarationContext.FontFace)
        {
            return false;
        }

        foreach (var shorthand in PropertyRegistry.ShorthandsOf(longhand))
        {
            if (!PropertyRegistry.TryGetLonghands(shorthand, out var longhands)
                || ShorthandValue(view, shorthand, longhands, serialized, out var entries) is not { Length: > 0 } value
                || SplitsLogicalGroup(view, entries))
            {
                continue;
            }

            AppendDeclaration(sb, shorthand, value, entries[0].Important);
            foreach (var entry in entries)
            {
                serialized.Add(entry.Name);
            }

            return true;
        }

        return false;
    }

    // CSSOM §6.7.2: longhands do not serialize as a shorthand across a
    // declaration of the same logical property group with the other mapping
    // logic, because moving them past it changes which one wins.
    private static bool SplitsLogicalGroup(View view, Entry[] entries)
    {
        var first = int.MaxValue;
        var last = -1;
        var mapped = false;
        foreach (var entry in entries)
        {
            first = Math.Min(first, entry.Position);
            last = Math.Max(last, entry.Position);
            mapped |= LogicalGroup(entry.Name) is not null;
        }

        if (!mapped || last - first < entries.Length)
        {
            return false;
        }

        for (var i = first + 1; i < last; i++)
        {
            var between = view.Entries[i];
            if (LogicalGroup(between.Name) is not { } other)
            {
                continue;
            }

            var crosses = false;
            foreach (var entry in entries)
            {
                if (entry.Position == i)
                {
                    crosses = false;
                    break;
                }

                crosses |= LogicalGroup(entry.Name) is { } own && own.Group == other.Group && own.Logical != other.Logical;
            }

            if (crosses)
            {
                return true;
            }
        }

        return false;
    }

    // The logical property group of a longhand (CSS Logical 1 §4) and whether
    // the name is the flow-relative one; null for a property in no group.
    private static (string Group, bool Logical)? LogicalGroup(string name)
    {
        // A corner has two sides in its name.
        if (name.EndsWith("-radius", StringComparison.Ordinal))
        {
            return ("border-radius", name.Contains("-start-", StringComparison.Ordinal) || name.Contains("-end-", StringComparison.Ordinal));
        }

        foreach (var side in LogicalSides)
        {
            if (name.Contains(side, StringComparison.Ordinal))
            {
                return (name.Replace(side, string.Empty, StringComparison.Ordinal), true);
            }
        }

        if (name is "top" or "right" or "bottom" or "left")
        {
            return ("inset", false);
        }

        foreach (var side in PhysicalSides)
        {
            var at = name.IndexOf(side, StringComparison.Ordinal);
            if (at > 0 && (at + side.Length == name.Length || name[at + side.Length] == '-'))
            {
                return (name.Remove(at, side.Length), false);
            }
        }

        return null;
    }

    private static readonly string[] LogicalSides = ["-inline-start", "-inline-end", "-block-start", "-block-end"];
    private static readonly string[] PhysicalSides = ["-top", "-right", "-bottom", "-left"];

    // The specified-value text of a declaration, or null when the value is
    // not well formed. The font-family property serializes each family name
    // (CSS Fonts 4 §2.1); the @font-face descriptor keeps its written form.
    private string? Canonicalize(string name, string value)
    {
        var canonical = CssValueSerializer.CanonicalizeDeclaration(name, value);
        return canonical is not null && _context != DeclarationContext.FontFace && name.Equals("font-family", StringComparison.OrdinalIgnoreCase)
            ? FontFamilyValueParser.SerializeSpecified(canonical) ?? canonical
            : canonical;
    }

    private string SerializeComponentValues(string name, IReadOnlyList<CssComponentValue> values)
    {
        if (IsCustom(name))
        {
            return Cascade.ComputedStyle.SerializeCustomProperty(values);
        }

        // Reuse the canonical value serializer by reconstructing raw text and
        // re-tokenizing; falls back to the raw concatenation if canonicalization
        // rejects the value (e.g. stylesheet declarations we still want to expose).
        var raw = ComponentValuesToText(values, nested: false);
        return Canonicalize(name, raw) ?? raw.Trim();
    }

    private static string ComponentValuesToText(IReadOnlyList<CssComponentValue> values, bool nested)
    {
        // Top-level declaration values lose interior whitespace during parsing
        // (the parser collapses whitespace for non-custom properties). Re-insert a
        // single space between adjacent top-level component values so multi-token
        // values such as `1px solid black` round-trip; Canonicalize then normalizes
        // comma spacing. A function or block keeps its white space, so its
        // values join as written.
        var sb = new StringBuilder();
        for (var i = 0; i < values.Count; i++)
        {
            var v = values[i];
            if (v is CssTokenValue { Token.Type: Tokenizer.CssTokenType.Whitespace })
            {
                sb.Append(' ');
                continue;
            }
            if (!nested && sb.Length > 0 && sb[^1] != ' ')
            {
                sb.Append(' ');
            }

            sb.Append(ComponentValueText(v));
        }
        return sb.ToString();
    }

    private static string ComponentValueText(CssComponentValue value) => value switch
    {
        CssTokenValue token => CssomText.Token(token.Token),
        CssFunction function => $"{function.Name}({ComponentValuesToText(function.Values, nested: true)})",
        CssSimpleBlock block => $"{BlockStart(block.StartToken)}{ComponentValuesToText(block.Values, nested: true)}{BlockEnd(block.StartToken)}",
        _ => string.Empty,
    };

    private static string BlockStart(Tokenizer.CssTokenType type) => type switch
    {
        Tokenizer.CssTokenType.LeftParen => "(",
        Tokenizer.CssTokenType.LeftSquare => "[",
        Tokenizer.CssTokenType.LeftBrace => "{",
        _ => string.Empty,
    };

    private static string BlockEnd(Tokenizer.CssTokenType type) => type switch
    {
        Tokenizer.CssTokenType.LeftParen => ")",
        Tokenizer.CssTokenType.LeftSquare => "]",
        Tokenizer.CssTokenType.LeftBrace => "}",
        _ => string.Empty,
    };
}

/// <summary>The members of CSSOM §6.1.1 StyleSheet that a CSS style sheet shares.</summary>
public interface IStyleSheet
{
    string Type { get; }
    string? Href { get; }
    string? Title { get; }
    bool Disabled { get; set; }

    /// <summary>The media the sheet applies to; empty for all media.</summary>
    CssomMediaList Media { get; }

    /// <summary>The sheet that imports this one; null for a sheet that no rule imports.</summary>
    CssomStyleSheet? ParentStyleSheet { get; }
}
