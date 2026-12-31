// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Css.Cascade;

/// <summary>
/// The declarations in an element's computed style that read custom
/// properties. An animated or transitioning custom property re-resolves them
/// for a frame without running the cascade again.
/// </summary>
/// <param name="Properties">Properties whose winning declaration holds <c>var()</c>, with the names it reads.</param>
/// <param name="Inherited">Properties taken from a parent whose value reads a custom property.</param>
/// <param name="DeclaredCustomProperties">The element's declared custom properties when one of them holds <c>var()</c>; null otherwise.</param>
internal sealed record VarDependents(
    IReadOnlyList<VarDependent> Properties,
    IReadOnlyList<PropertyId> Inherited,
    IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>>? DeclaredCustomProperties)
{
    /// <summary>True when an element inheriting <paramref name="property"/> from this one inherits a value that reads a custom property.</summary>
    public bool Covers(PropertyId property)
    {
        // Index loops: a foreach over the interface boxes an enumerator, and
        // the cascade asks once per property of every child.
        for (var i = 0; i < Properties.Count; i++)
        {
            if (Properties[i].Property == property)
            {
                return true;
            }
        }

        for (var i = 0; i < Inherited.Count; i++)
        {
            if (Inherited[i] == property)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when both record the same declarations.</summary>
    public static bool Same(VarDependents? a, VarDependents? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null || a.Properties.Count != b.Properties.Count || !a.Inherited.SequenceEqual(b.Inherited)
            || !ReferenceEquals(a.DeclaredCustomProperties, b.DeclaredCustomProperties) && !SameDeclared(a.DeclaredCustomProperties, b.DeclaredCustomProperties))
        {
            return false;
        }

        for (var i = 0; i < a.Properties.Count; i++)
        {
            if (a.Properties[i].Property != b.Properties[i].Property || !a.Properties[i].Value.Equals(b.Properties[i].Value))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameDeclared(
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>>? a,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>>? b)
    {
        if (a is null || b is null || a.Count != b.Count)
        {
            return a is null && b is null;
        }

        foreach (var (name, value) in a)
        {
            if (!b.TryGetValue(name, out var other) || !ComputedStyle.SameComponents(value, other))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>A property whose winning declaration holds <c>var()</c>, the
/// custom property names the declaration reads, fallbacks included, and the
/// declarations that a CSS-wide keyword can roll back to.</summary>
internal readonly record struct VarDependent(
    PropertyId Property,
    CssPendingSubstitution Value,
    IReadOnlyList<string> References,
    StyleEngine.Rollback Rollback);

/// <summary>The custom property names a token list reads through <c>var()</c>,
/// computed once per list.</summary>
internal static class VarReferences
{
    private static readonly ConditionalWeakTable<IReadOnlyList<CssComponentValue>, string[]> Cache = new();

    public static IReadOnlyList<string> Of(IReadOnlyList<CssComponentValue> values)
    {
        if (Cache.TryGetValue(values, out var cached))
        {
            return cached;
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        CustomPropertyCascade.CollectVarReferences(values, names);
        string[] result = [.. names];
        Cache.AddOrUpdate(values, result);
        return result;
    }

    /// <summary>True when <paramref name="references"/> holds any of <paramref name="names"/>.</summary>
    public static bool ReadsAny(IReadOnlyList<string> references, IReadOnlySet<string> names)
    {
        foreach (var reference in references)
        {
            if (names.Contains(reference))
            {
                return true;
            }
        }

        return false;
    }
}
