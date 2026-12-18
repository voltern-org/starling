using System.Text;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Cssom;

/// <summary>What a declaration block holds, which decides the declarations
/// that are valid in it.</summary>
internal enum DeclarationContext
{
    Unknown = 0,

    /// <summary>Properties, as in a style rule or keyframe.</summary>
    Style,

    /// <summary>The descriptors of <c>@font-face</c>.</summary>
    FontFace,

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

    // The valid declarations in order. They feed the cascade unchanged, so
    // fallbacks such as `display:-webkit-box; display:flex` survive.
    private List<Written> _written;
    private IReadOnlyList<CssDeclaration> _declarations;
    private View? _view;

    // Text is the value as setProperty stored it; null serializes the tokens.
    private readonly record struct Written(CssDeclaration Declaration, string? Text);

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

    private sealed record Entry(Longhand Longhand, Source Source, int Position)
    {
        public string Name => Longhand.Name;

        public string Text => Longhand.Text;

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

    internal CssomDeclarationBlock(IEnumerable<CssDeclaration> declarations, DeclarationContext context)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        if (context == DeclarationContext.Unknown)
        {
            throw new ArgumentOutOfRangeException(nameof(context));
        }

        _context = context;
        _declarations = [.. declarations.Where(IsValid)];
        _written = [.. _declarations.Select(static declaration => new Written(declaration, null))];
    }

    // CSS Syntax 3 §8.2, CSSOM §6.6: a declaration that is not valid in the
    // block's context is dropped.
    private bool IsValid(CssDeclaration declaration)
    {
        var name = declaration.Name.ToLowerInvariant();
        return _context switch
        {
            DeclarationContext.Style => IsValidProperty(declaration),
            DeclarationContext.FontFace => PropertyGrammar.MatchesDescriptor("@font-face", name, declaration.Value),
            DeclarationContext.Page => PropertyGrammar.MatchesDescriptor("@page", name, declaration.Value) || IsValidProperty(declaration),
            _ => false,
        };
    }

    private static bool IsValidProperty(CssDeclaration declaration)
        => IsCustom(declaration.Name) || PropertyRegistry.Parse(declaration).Any();

    private static bool IsCustom(string name) => name.StartsWith("--", StringComparison.Ordinal);

    private void Replace(List<Written> written)
    {
        _written = written;
        _declarations = [.. written.Select(static item => item.Declaration)];
        _view = null;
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

    /// <summary>The declarations as written, in the form of
    /// <see cref="CssText"/>. Unlike <see cref="CssText"/> it parses back to
    /// the same cascade input, which an element's style attribute needs.</summary>
    internal string WrittenText
    {
        get
        {
            var sb = new StringBuilder();
            foreach (var source in Current.Sources)
            {
                AppendDeclaration(sb, DeclaredName(source.Declaration), source.Text, source.Declaration.Important);
            }

            return sb.ToString();
        }
    }

    private View Current => _view ??= BuildView();

    private View BuildView()
    {
        var sources = new List<Source>(_written.Count);
        var slots = new List<Entry?>();
        var slotByName = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var written in _written)
        {
            var source = Expand(written);
            sources.Add(source);
            foreach (var longhand in source.Longhands)
            {
                if (slotByName.TryGetValue(longhand.Name, out var slot))
                {
                    var existing = slots[slot]!;

                    // CSS Cascade 5 §6.1: an important declaration wins over a later normal one.
                    if (existing.Important && !source.Declaration.Important)
                    {
                        continue;
                    }

                    existing.Source.Live--;
                    slots[slot] = null;
                }

                slotByName[longhand.Name] = slots.Count;
                slots.Add(new Entry(longhand, source, 0));
                source.Live++;
            }
        }

        var entries = new List<Entry>(slotByName.Count);
        var byName = new Dictionary<string, Entry>(slotByName.Count, StringComparer.Ordinal);
        foreach (var slot in slots)
        {
            if (slot is not null)
            {
                var entry = slot with { Position = entries.Count };
                entries.Add(entry);
                byName.Add(entry.Name, entry);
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
        if (IsCustom(declared) || _context == DeclarationContext.FontFace)
        {
            return Single(declared, null);
        }

        var name = PropertyRegistry.Unalias(declared);
        if (!PropertyRegistry.TryGetLonghands(name, out var grammar))
        {
            return PropertyRegistry.TryGetPropertyId(name, out var id) ? Single(LonghandNames[(int)id], id) : Single(declared, null);
        }

        var values = new Dictionary<PropertyId, CssValue>();
        foreach (var parsed in PropertyRegistry.Parse(declaration))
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

        var longhands = new List<Longhand>(Math.Max(grammar.Count, values.Count));
        foreach (var id in grammar)
        {
            if (IsShorthandId[(int)id])
            {
                continue;
            }

            longhands.Add(values.Remove(id, out var value)
                ? new Longhand(LonghandNames[(int)id], id, value, ValueText(value), Reset: false)
                : new Longhand(LonghandNames[(int)id], id, PropertyRegistry.InitialValue(id), ShorthandSerializer.InitialText(id), Reset: true));
        }

        foreach (var (id, value) in values)
        {
            longhands.Add(new Longhand(LonghandNames[(int)id], id, value, ValueText(value), Reset: false));
        }

        return new Source(written, name, text, [.. longhands]);

        Source Single(string single, PropertyId? id) => new(written, single, text, [new Longhand(single, id, null, text, Reset: false)]);
    }

    // The specified value that a shorthand gave a longhand. A pending
    // substitution has none (CSS Variables 1 §3.2).
    private static string ValueText(CssValue value)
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
            case CssFunctionValue function:
                sb.Append(function.Name).Append('(');
                for (var i = 0; i < function.Arguments.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(", ");
                    }

                    AppendValue(sb, function.Arguments[i]);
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
        return _context != DeclarationContext.FontFace && !IsCustom(key) && PropertyRegistry.TryGetLonghands(key, out longhands);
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
        entries = [];
        var found = new List<Entry>(longhands.Count);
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

            found.Add(entry);
        }

        entries = [.. found];
        if (entries.Length == 0)
        {
            return string.Empty;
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

        // The declaration of this shorthand still sets every longhand, so its own text applies.
        if (entries[0].Source is { Intact: true } source && source.Name == name)
        {
            return source.Text;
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

        foreach (var entry in entries)
        {
            if (entry.IsPending)
            {
                return string.Empty;
            }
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
            var canonical = CssValueSerializer.CanonicalizeDeclaration(key, value);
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

            stored = text;
        }

        Set(new Written(declaration, stored));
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
        var incoming = Expand(written);
        var targets = new HashSet<string>(incoming.Longhands.Length, StringComparer.Ordinal);
        foreach (var longhand in incoming.Longhands)
        {
            targets.Add(longhand.Name);
        }

        var sources = view.Sources;
        var overlaps = new Overlap[sources.Count];
        var place = -1;
        var replaced = 0;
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
                    outranked |= sources[i].Declaration.Important && !written.Declaration.Important;
                    break;
            }
        }

        if (place >= 0 && replaced == 1 && !outranked && sources[place] is var same
            && same.Name == incoming.Name && same.Text == incoming.Text
            && same.Declaration.Important == written.Declaration.Important)
        {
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

        Replace(next);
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

            if (longhand.Id is not { } id || longhand.Value is not { } value || longhand.Text.Length == 0
                || new CssParser($"{longhand.Name}: {longhand.Text}").ParseDeclarationList() is not [var parsed]
                || PropertyRegistry.Parse(parsed).FirstOrDefault(declared => declared.Id == id) is not { } single
                || (!longhand.Reset && !PropertyRegistry.IsCssWideKeyword(longhand.Text)
                    && !CssValueEquality.DeepEquals(single.Value, value) && ValueText(single.Value) != longhand.Text))
            {
                next.Add(source.Written);
                return false;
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
            Replace(next);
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
                    written.Add(new Written(declaration, null));
                }
            }

            Replace(written);
        }
    }

    private static void AppendDeclaration(StringBuilder sb, string name, string value, bool important)
    {
        if (sb.Length > 0)
        {
            sb.Append(' ');
        }

        sb.Append(name).Append(": ").Append(value);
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

    private static string SerializeComponentValues(string name, IReadOnlyList<CssComponentValue> values)
    {
        if (IsCustom(name))
        {
            return Cascade.ComputedStyle.SerializeCustomProperty(values);
        }

        // Reuse the canonical value serializer by reconstructing raw text and
        // re-tokenizing; falls back to the raw concatenation if canonicalization
        // rejects the value (e.g. stylesheet declarations we still want to expose).
        var raw = ComponentValuesToText(values, nested: false);
        return CssValueSerializer.CanonicalizeDeclaration(name, raw) ?? raw.Trim();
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

