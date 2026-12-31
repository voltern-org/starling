// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Dom;

namespace Starling.Css.Cssom;

/// <summary>A CSS declaration block as script sees it (CSSOM §6.7
/// CSSStyleDeclaration): a style rule's block, an element's inline style, or
/// a computed style.</summary>
public abstract class CssStyleDeclaration
{
    public abstract string CssText { get; set; }

    /// <summary>The number of declarations.</summary>
    public abstract int Count { get; }

    /// <summary>The property name of the declaration at <paramref name="index"/>;
    /// empty when the index is out of range.</summary>
    public abstract string ItemName(int index);

    /// <summary>The value of <paramref name="property"/>; empty when the block
    /// does not declare it.</summary>
    public abstract string GetPropertyValue(string property);

    public abstract string GetPropertyPriority(string property);

    public abstract void SetProperty(string property, string value, string? priority);

    public abstract string RemoveProperty(string property);

    /// <summary>The rule that owns the block; null for inline and computed style.</summary>
    public virtual CssomRule? ParentRule => null;
}

/// <summary>A declaration block with an attribute per supported property
/// (CSSOM §6.7.1 CSSStyleProperties).</summary>
public abstract class CssStyleProperties : CssStyleDeclaration
{
    /// <summary>Each IDL attribute that CSSOM §6.7.1 defines for a property in
    /// <see cref="PropertyRegistry.SupportedNames"/>, with the property it reads.
    /// The camel-cased attribute of a <c>-webkit-</c> property starts with
    /// <c>Webkit</c>, its webkit-cased attribute with <c>webkit</c>.</summary>
    public static IReadOnlyList<(string Attribute, string Property)> Attributes { get; } = BuildAttributes();

    public string CssFloat
    {
        get => GetPropertyValue("float");
        set => SetProperty("float", value, string.Empty);
    }

    private static List<(string Attribute, string Property)> BuildAttributes()
    {
        const string webkit = "-webkit-";
        var attributes = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in PropertyRegistry.SupportedNames)
        {
            Add(ToIdlAttribute(property, lowercaseFirst: false), property);
            if (property.StartsWith(webkit, StringComparison.Ordinal))
            {
                Add(ToIdlAttribute(property, lowercaseFirst: true), property);
            }

            if (property.Contains('-', StringComparison.Ordinal))
            {
                Add(property, property);
            }
        }

        return attributes;

        void Add(string attribute, string property)
        {
            if (seen.Add(attribute))
            {
                attributes.Add((attribute, property));
            }
        }
    }

    // CSSOM §6.7.1 "CSS property to IDL attribute".
    private static string ToIdlAttribute(string property, bool lowercaseFirst)
    {
        var name = lowercaseFirst ? property[1..] : property;
        var result = new System.Text.StringBuilder(name.Length);
        var upperNext = false;
        foreach (var c in name)
        {
            if (c == '-')
            {
                upperNext = true;
                continue;
            }

            result.Append(upperNext ? char.ToUpperInvariant(c) : c);
            upperNext = false;
        }

        return result.ToString();
    }
}

/// <summary>The inline style of an element (CSSOM §6.6.1): the declaration
/// block that its <c>style</c> attribute parses to. An edit writes the
/// block back to the attribute.</summary>
public sealed class InlineStyleDeclaration(Element element) : CssStyleProperties
{
    // The block of the attribute value it was parsed from, so reads between
    // two writes of the attribute parse it once.
    private static readonly ConditionalWeakTable<Element, Parsed> Blocks = [];

    // Edited marks a block that a script edit changed. Its declarations, not
    // the attribute text, are then the element's inline style.
    private sealed record Parsed(int Version, CssomDeclarationBlock Block, bool Edited);

    /// <summary>The block of <paramref name="element"/> when a script edit
    /// wrote its style attribute. CSSOM §6.6: the edit serializes
    /// the block to the attribute and does not parse it back.</summary>
    internal static bool TryGetEdited(Element element, [NotNullWhen(true)] out CssomDeclarationBlock? block)
    {
        block = Blocks.TryGetValue(element, out var parsed) && parsed.Edited && parsed.Version == element.InlineStyleVersion ? parsed.Block : null;
        return block is not null;
    }

    /// <summary>Whether the inline style of <paramref name="element"/> has
    /// an <c>attr()</c> function. The attribute of an edited block can lack
    /// the function that a shorthand of the block has.</summary>
    internal static bool ReadsAttributes(Element element)
        => element.GetAttribute("style") is { } attribute
            && (TryGetEdited(element, out var block) ? block.CascadeKey : attribute)
                .Contains("attr(", StringComparison.OrdinalIgnoreCase);

    public override string CssText
    {
        get => Block().CssText;
        set => Edit(block => block.CssText = value);
    }

    public override int Count => Block().Count;

    public override string ItemName(int index) => Block().ItemName(index);

    public override string GetPropertyValue(string property) => Block().GetPropertyValue(property);

    public override string GetPropertyPriority(string property) => Block().GetPropertyPriority(property);

    public override void SetProperty(string property, string value, string? priority) =>
        Edit(block => block.SetProperty(property, value, priority));

    public override string RemoveProperty(string property)
    {
        var old = string.Empty;
        Edit(block => old = block.RemoveProperty(property));
        return old;
    }

    private CssomDeclarationBlock Block()
    {
        if (Blocks.TryGetValue(element, out var parsed) && parsed.Version == element.InlineStyleVersion)
        {
            return parsed.Block;
        }

        var attribute = element.GetAttribute("style") ?? string.Empty;
        var block = new CssomDeclarationBlock(new CssParser(attribute).ParseDeclarationList(), DeclarationContext.Style, element);
        Blocks.AddOrUpdate(element, new Parsed(element.InlineStyleVersion, block, Edited: false));
        return block;
    }

    // CSSOM §6.6 "update style attribute for" sets the attribute to the
    // serialized block. The callers run it only when a declaration changed,
    // so an edit without effect queues no mutation record.
    private void Edit(Action<CssomDeclarationBlock> edit)
    {
        var block = Block();
        var changed = false;
        block.Changed = () => changed = true;
        try
        {
            edit(block);
        }
        finally
        {
            block.Changed = null;
        }

        if (!changed)
        {
            return;
        }

        // An empty block serializes as the empty string, so the attribute stays on the element.
        var attribute = block.CssText;
        // Install the block before the attribute write runs mutation callbacks.
        Blocks.AddOrUpdate(element, new Parsed(element.InlineStyleVersion + 1, block, Edited: true));
        InlineStylePolicy.CssomWrote(element, attribute);
        element.SetAttribute("style", attribute);
    }
}

/// <summary>The resolved style of an element or pseudo-element (CSSOM §9
/// getComputedStyle). It lists every longhand and cannot be modified.</summary>
public sealed class ComputedStyleDeclaration : CssStyleProperties
{
    private readonly Func<bool> _hasStyle;
    private readonly Func<string, string> _resolve;
    private readonly Func<IReadOnlyCollection<string>> _customPropertyNames;

    /// <summary>The style that <paramref name="resolve"/> reads.</summary>
    /// <param name="hasStyle">False while the element has no computed style,
    /// as for an element that is not rendered. The declaration then has no
    /// declarations.</param>
    /// <param name="resolve">The resolved value of a longhand or custom
    /// property, by name; empty when the property has none.</param>
    /// <param name="customPropertyNames">The custom properties that have a
    /// computed value. The declaration lists them after the longhands.</param>
    public ComputedStyleDeclaration(Func<bool> hasStyle, Func<string, string> resolve, Func<IReadOnlyCollection<string>> customPropertyNames)
    {
        _hasStyle = hasStyle;
        _resolve = resolve;
        _customPropertyNames = customPropertyNames;
    }

    /// <summary>The declaration of a pseudo-element that does not exist: it
    /// has no declarations.</summary>
    public static ComputedStyleDeclaration Empty() => new(() => false, _ => string.Empty, () => []);

    public override string CssText
    {
        get => string.Empty;
        set => throw ReadOnly();
    }

    public override int Count => _hasStyle() ? PropertyRegistry.LonghandNames.Count + _customPropertyNames().Count : 0;

    public override string ItemName(int index)
    {
        if (index < 0 || !_hasStyle())
        {
            return string.Empty;
        }

        var longhands = PropertyRegistry.LonghandNames;
        if (index < longhands.Count)
        {
            return longhands[index];
        }

        return _customPropertyNames().ElementAtOrDefault(index - longhands.Count) ?? string.Empty;
    }

    public override string GetPropertyValue(string property)
    {
        if (!_hasStyle())
        {
            return string.Empty;
        }

        if (property.StartsWith("--", StringComparison.Ordinal))
        {
            return _resolve(property);
        }

        var name = PropertyRegistry.Unalias(property.ToLowerInvariant());
        if (PropertyRegistry.TryGetPropertyId(name, out _))
        {
            return _resolve(name);
        }

        return PropertyRegistry.TryGetLonghands(name, out var longhands)
            ? ShorthandSerializer.Serialize(name, longhands, id => _resolve(PropertyRegistry.Name(id)))
            : string.Empty;
    }

    public override string GetPropertyPriority(string property) => string.Empty;

    public override void SetProperty(string property, string value, string? priority) => throw ReadOnly();

    public override string RemoveProperty(string property) => throw ReadOnly();

    private static DomException ReadOnly() =>
        DomException.Create("NoModificationAllowedError", "A computed style declaration cannot be modified.");
}
