// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Css.Cssom;
using Starling.Dom;

namespace Starling.Css.TypedOm;

/// <summary>An argument of <c>set()</c> or <c>append()</c>: a Typed OM value or CSS text.</summary>
public abstract record StylePropertyInput
{
    private StylePropertyInput()
    {
    }

    public sealed record Value(CssStyleValue StyleValue) : StylePropertyInput;

    public sealed record Text(string CssText) : StylePropertyInput;
}

/// <summary>
/// CSS Typed OM 1 § 3 <c>StylePropertyMapReadOnly</c>: the declarations of a
/// <see cref="CssStyleDeclaration"/>, reified on each read.
/// </summary>
public class StylePropertyMapReadOnly
{
    private static readonly ConditionalWeakTable<Element, StylePropertyMap> Inline = [];
    private static readonly ConditionalWeakTable<CssomStyleRule, StylePropertyMap> Rules = [];

    private protected StylePropertyMapReadOnly(CssStyleDeclaration declarations)
    {
        Declarations = declarations;
    }

    private protected CssStyleDeclaration Declarations { get; }

    /// <summary>The map of an element's inline style; the same map on every call.</summary>
    public static StylePropertyMap ForInlineStyle(Element element) =>
        Inline.GetValue(element, e => new StylePropertyMap(new InlineStyleDeclaration(e)));

    /// <summary>The map of a style rule's declarations; the same map on every call.</summary>
    public static StylePropertyMap ForRule(CssomStyleRule rule) =>
        Rules.GetValue(rule, r => new StylePropertyMap(r.Style));

    /// <summary>A read-only map of computed values.</summary>
    public static StylePropertyMapReadOnly ForComputedStyle(ComputedStyleDeclaration computed) => new(computed);

    /// <summary>The first iteration of the property, or null when it has no value.</summary>
    /// <exception cref="CssTypeError">The name is not a CSS property.</exception>
    public CssStyleValue? Get(string property)
    {
        string name = CssValueSource.Property(property);
        return Values(name) is [var first, ..] ? first : null;
    }

    /// <summary>Throws <see cref="CssTypeError"/> when the name is not a CSS property.</summary>
    public IReadOnlyList<CssStyleValue> GetAll(string property) => Values(CssValueSource.Property(property));

    /// <summary>Throws <see cref="CssTypeError"/> when the name is not a CSS property.</summary>
    public bool Has(string property) => Declarations.GetPropertyValue(CssValueSource.Property(property)).Length != 0;

    public int Size => Names().Count;

    /// <summary>The value pairs to iterate over, in the order of CSS Typed OM 1 § 3:
    /// standard properties, then vendor-prefixed ones, then custom properties.</summary>
    public IReadOnlyList<(string Property, IReadOnlyList<CssStyleValue> Values)> Entries() =>
        [.. Names().Select(name => (name, Values(name)))];

    private List<string> Names()
    {
        var names = new List<string>();
        for (int i = 0; i < Declarations.Count; i++)
        {
            string name = Declarations.ItemName(i);
            if (name.Length != 0 && Declarations.GetPropertyValue(name).Length != 0)
            {
                names.Add(name);
            }
        }

        return [.. names.Distinct(StringComparer.Ordinal).OrderBy(Rank).ThenBy(n => n, StringComparer.Ordinal)];

        static int Rank(string name) => CssValueSource.IsCustom(name) ? 2 : name.StartsWith('-') ? 1 : 0;
    }

    private protected IReadOnlyList<CssStyleValue> Values(string property)
    {
        string text = Declarations.GetPropertyValue(property);
        if (text.Length == 0 || CssValueSource.Components(text) is not { } values)
        {
            return [];
        }

        return [.. CssValueSource.Iterations(property, values).Select(iteration => CssStyleValueParser.Reify(property, iteration))];
    }
}

/// <summary>CSS Typed OM 1 § 3 <c>StylePropertyMap</c>: a writable declared-value map.</summary>
public sealed class StylePropertyMap : StylePropertyMapReadOnly
{
    internal StylePropertyMap(CssStyleDeclaration declarations) : base(declarations)
    {
    }

    /// <summary>Throws <see cref="CssTypeError"/> when the property or a value is not valid, per the steps of <c>set()</c>.</summary>
    public void Set(string property, IReadOnlyList<StylePropertyInput> values)
    {
        string name = CssValueSource.Property(property);
        if (!CssValueSource.IsCustom(name) && !CssValueSource.IsListValued(name) && values.Count > 1)
        {
            throw new CssTypeError($"'{name}' takes a single value.");
        }

        CheckAssociated(name, values);
        if (values.Count >= 2 && values.Any(v => v is StylePropertyInput.Value { StyleValue: CssUnparsedValue }))
        {
            throw new CssTypeError("A value with var() cannot be one of several values.");
        }

        string text = Join(name, values.Select(v => Representation(name, v)));
        Declarations.SetProperty(name, text, string.Empty);
    }

    /// <summary>Throws <see cref="CssTypeError"/> when the property is not list-valued or a value is not valid, per the steps of <c>append()</c>.</summary>
    public void Append(string property, IReadOnlyList<StylePropertyInput> values)
    {
        string name = CssValueSource.Property(property);
        if (CssValueSource.IsCustom(name) || !CssValueSource.IsListValued(name))
        {
            throw new CssTypeError($"'{name}' is not a list-valued property.");
        }

        CheckAssociated(name, values);
        if (values.Any(v => v is StylePropertyInput.Value { StyleValue: CssUnparsedValue }))
        {
            throw new CssTypeError("A value with var() cannot be appended.");
        }

        string existing = Declarations.GetPropertyValue(name);
        if (CssValueSource.Components(existing) is { } current && CssValueSource.ContainsVar(current))
        {
            throw new CssTypeError($"'{name}' holds var() and cannot be appended to.");
        }

        var texts = values.Select(v => Representation(name, v)).ToList();
        if (texts.Count == 0)
        {
            return;
        }

        string joined = Join(name, existing.Length == 0 ? texts : [existing, .. texts]);
        Declarations.SetProperty(name, joined, string.Empty);
    }

    /// <summary>Throws <see cref="CssTypeError"/> when the name is not a CSS property.</summary>
    public void Delete(string property) => Declarations.RemoveProperty(CssValueSource.Property(property));

    public void Clear() => Declarations.CssText = string.Empty;

    private static void CheckAssociated(string property, IReadOnlyList<StylePropertyInput> values)
    {
        foreach (var value in values)
        {
            if (value is StylePropertyInput.Value { StyleValue: CssPropertyStyleValue direct } && direct.AssociatedProperty != property)
            {
                throw new CssTypeError($"The value belongs to '{direct.AssociatedProperty}', not '{property}'.");
            }
        }
    }

    private static string Join(string property, IEnumerable<string> texts)
    {
        string text = string.Join(", ", texts);
        if (CssValueSource.Components(text) is not { } values || !CssValueSource.IsValid(property, values))
        {
            throw new CssTypeError($"The values are not valid together for '{property}'.");
        }

        return text;
    }

    // "Create an internal representation", as CSS text.
    private static string Representation(string property, StylePropertyInput input)
    {
        switch (input)
        {
            case StylePropertyInput.Text { CssText: var text }:
                CssStyleValueParser.Parse(property, text, multiple: true);
                return text;
            case StylePropertyInput.Value { StyleValue: CssPropertyStyleValue direct }:
                return direct.Stringify();
            case StylePropertyInput.Value { StyleValue: var value }:
                {
                    string text = value.Stringify();
                    return Valid(property, text) ? text : throw new CssTypeError($"'{text}' is not a valid value for '{property}'.");
                }

            default:
                throw new InvalidOperationException();
        }
    }

    private static bool Valid(string property, string text) =>
        CssValueSource.Components(text) is { } values && CssValueSource.IsValid(property, values);
}

