// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics.CodeAnalysis;
using Starling.Css.Parser;
using Starling.Css.PropertiesValues;
using Starling.Css.Tokenizer;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cascade;

/// <summary>
/// Computes the custom properties of one element (CSS Variables 1 §2, §3; CSS
/// Properties and Values API 1 §2.4). A declared value has its substitution
/// functions replaced on the element that declares it, so descendants inherit
/// the substituted tokens. A registered property also takes its initial value,
/// inherits only when registered to, and falls back to its inherited or initial
/// value when its value does not match its syntax.
/// </summary>
internal static class CustomPropertyCascade
{
    /// <summary>
    /// Returns the element's custom properties. <paramref name="inherited"/> is
    /// the parent's result, <paramref name="declared"/> the cascaded value of
    /// each custom property the element declares, in declaration order. A name
    /// missing from the result has the guaranteed-invalid value.
    /// </summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> Compute(
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> inherited,
        Dictionary<string, IReadOnlyList<CssComponentValue>> declared,
        IReadOnlyDictionary<string, CustomPropertyRegistration> registrations,
        Element element,
        ArbitrarySubstitution.IdentifierContext? identifiers = null)
    {
        if (registrations.Count == 0 && AreFinal(declared))
        {
            return declared.Count == 0 ? inherited : CustomPropertyMap.Create(inherited, declared);
        }

        // Null marks the guaranteed-invalid value.
        Dictionary<string, IReadOnlyList<CssComponentValue>?>? own = null;
        HashSet<string>? unresolved = null;
        foreach (var (name, value) in declared)
        {
            own ??= new Dictionary<string, IReadOnlyList<CssComponentValue>?>(StringComparer.Ordinal);
            registrations.TryGetValue(name, out var registration);
            if (CssWideKeyword(value) is { } keyword)
            {
                own[name] = ResolveKeyword(keyword, name, registration, inherited);
                continue;
            }

            own[name] = value;
            if (CssValueParser.ContainsSubstitutionFunction(value) || registration is { Syntax.IsUniversal: false })
            {
                (unresolved ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);
            }
        }

        foreach (var (name, registration) in registrations)
        {
            if (declared.ContainsKey(name))
            {
                continue;
            }

            var hasParentValue = inherited.TryGetValue(name, out var parentValue);
            var takesInitial = registration.Inherits
                ? !hasParentValue
                : hasParentValue ? !ReferenceEquals(parentValue, registration.InitialValue) : registration.InitialValue is not null;
            if (takesInitial)
            {
                own ??= new Dictionary<string, IReadOnlyList<CssComponentValue>?>(StringComparer.Ordinal);
                own[name] = registration.InitialValue;
            }
        }

        if (own is null)
        {
            return inherited;
        }

        if (unresolved is not null)
        {
            // CSS Variables 1 §3.3: a property on a reference cycle is invalid
            // at computed-value time. An inherited value holds no reference, so
            // every cycle runs through the element's own declarations.
            var order = new List<string>(unresolved.Count);
            foreach (var name in FindCyclicProperties(own, unresolved, unresolved, order))
            {
                registrations.TryGetValue(name, out var registration);
                own[name] = InvalidAtComputedValueTime(name, registration, inherited);
                unresolved.Remove(name);
            }

            var resolver = new Resolver(inherited, inherited, own, unresolved, registrations, element, identifiers);
            foreach (var name in order)
            {
                resolver.Resolve(name);
            }
        }

        return Merge(inherited, own);
    }

    /// <summary>
    /// The value an animation gives the custom property <paramref name="name"/>
    /// of <paramref name="element"/> when a keyframe sets it to
    /// <paramref name="value"/>, which holds substitution functions (Web
    /// Animations 1 §5.3.2). References read <paramref name="computed"/>, the
    /// element's custom properties, except that the element's
    /// <paramref name="declared"/> custom properties that hold references
    /// resolve again with the keyframe value in place, so a cycle through the
    /// animated property makes it invalid at computed-value time (CSS Variables
    /// 1 §3.3). An invalid registered property takes its unset value from
    /// <paramref name="inherited"/>, the parent's custom properties. Null is
    /// the guaranteed-invalid value.
    /// </summary>
    internal static IReadOnlyList<CssComponentValue>? ResolveAnimated(
        string name,
        IReadOnlyList<CssComponentValue> value,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> computed,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>>? declared,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> inherited,
        IReadOnlyDictionary<string, CustomPropertyRegistration> registrations,
        Element element,
        ArbitrarySubstitution.IdentifierContext? identifiers = null)
    {
        var own = new Dictionary<string, IReadOnlyList<CssComponentValue>?>(StringComparer.Ordinal);
        var unresolved = new HashSet<string>(StringComparer.Ordinal);
        if (declared is not null)
        {
            foreach (var (declaredName, declaredValue) in declared)
            {
                if (CssWideKeyword(declaredValue) is null && CssValueParser.ContainsSubstitutionFunction(declaredValue))
                {
                    own[declaredName] = declaredValue;
                    unresolved.Add(declaredName);
                }
            }
        }

        own[name] = value;
        unresolved.Add(name);
        var order = new List<string>();
        foreach (var cyclic in FindCyclicProperties(own, unresolved, [name], order))
        {
            registrations.TryGetValue(cyclic, out var registration);
            own[cyclic] = InvalidAtComputedValueTime(cyclic, registration, inherited);
            unresolved.Remove(cyclic);
        }

        var resolver = new Resolver(computed, inherited, own, unresolved, registrations, element, identifiers);
        foreach (var reached in order)
        {
            resolver.Resolve(reached);
        }

        return own[name];
    }

    /// <summary>
    /// <paramref name="computed"/> with each registered property that the
    /// element did not inherit unchanged computed by its syntax (CSS Properties
    /// and Values API 1 §2.4). <paramref name="context"/> resolves the
    /// element's relative lengths, so this runs once its font size is known.
    /// </summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> ComputeRegistered(
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> computed,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> inherited,
        IReadOnlyDictionary<string, CustomPropertyRegistration> registrations,
        CssResolutionContext context,
        Starling.Url.Url? documentBase)
    {
        Dictionary<string, IReadOnlyList<CssComponentValue>>? changed = null;
        foreach (var (name, registration) in registrations)
        {
            if (registration.Syntax.IsUniversal
                || !computed.TryGetValue(name, out var value)
                || ReferenceEquals(value, registration.InitialValue)
                || (inherited.TryGetValue(name, out var parentValue) && ReferenceEquals(value, parentValue)))
            {
                continue;
            }

            (changed ??= new Dictionary<string, IReadOnlyList<CssComponentValue>>(StringComparer.Ordinal))[name] =
                registration.Syntax.Compute(value, context, BaseUrlOf(value, documentBase));
        }

        return changed is null ? computed : CustomPropertyMap.Create(computed, changed);
    }

    /// <summary>The base URL that relative URLs in <paramref name="value"/>
    /// resolve against: its style sheet's, else <paramref name="documentBase"/>.</summary>
    internal static Starling.Url.Url? BaseUrlOf(IReadOnlyList<CssComponentValue> value, Starling.Url.Url? documentBase)
        => value is SourcedComponentValues { BaseUrl: { } sheetBase } ? sheetBase : documentBase;

    // True when every declared value is already its computed value.
    private static bool AreFinal(Dictionary<string, IReadOnlyList<CssComponentValue>> declared)
    {
        foreach (var value in declared.Values)
        {
            if (CssWideKeyword(value) is not null || CssValueParser.ContainsSubstitutionFunction(value))
            {
                return false;
            }
        }

        return true;
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> Merge(
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> inherited,
        Dictionary<string, IReadOnlyList<CssComponentValue>?> own)
    {
        var defined = new Dictionary<string, IReadOnlyList<CssComponentValue>>(own.Count, StringComparer.Ordinal);
        var hidesInherited = false;
        foreach (var (name, value) in own)
        {
            if (value is not null)
            {
                defined[name] = value;
            }
            else if (inherited.ContainsKey(name))
            {
                hidesInherited = true;
            }
        }

        if (!hidesInherited)
        {
            return CustomPropertyMap.Create(inherited, defined);
        }

        // A layered map cannot hide a parent entry, so copy the result flat.
        var flat = new Dictionary<string, IReadOnlyList<CssComponentValue>>(StringComparer.Ordinal);
        foreach (var (name, value) in inherited)
        {
            if (!own.TryGetValue(name, out var ownValue))
            {
                flat[name] = value;
            }
            else if (ownValue is not null)
            {
                flat[name] = ownValue;
            }
        }

        foreach (var (name, value) in defined)
        {
            flat[name] = value;
        }

        return flat;
    }

    internal static IReadOnlyList<CssComponentValue>? ResolveKeyword(
        string keyword,
        string name,
        CustomPropertyRegistration? registration,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> inherited)
    {
        var inheritedValue = inherited.TryGetValue(name, out var parentValue) ? parentValue : registration?.InitialValue;
        return keyword switch
        {
            "initial" => registration?.InitialValue,
            "inherit" => inheritedValue,
            _ => registration is { Inherits: false } ? registration.InitialValue : inheritedValue,
        };
    }

    // An unregistered property becomes guaranteed-invalid (CSS Variables 1 §3.1);
    // a registered one acts as `unset` (CSS Properties and Values API 1 §2.4).
    private static IReadOnlyList<CssComponentValue>? InvalidAtComputedValueTime(
        string name,
        CustomPropertyRegistration? registration,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> inherited)
        => registration is null ? null : ResolveKeyword("unset", name, registration, inherited);

    private static string? CssWideKeyword(IReadOnlyList<CssComponentValue> value)
        => Properties.PropertyRegistry.CssWideKeyword(value);

    /// <summary>The names among <paramref name="candidates"/> that lie on a
    /// reference cycle: the strongly connected components with more than one
    /// member, and the properties that reference themselves.</summary>
    // The candidates on a reference cycle that the roots reach. `order` takes
    // the other candidates that the roots reach, each after the candidates
    // it references, so resolution in that order starts no other resolution.
    // The search keeps its own stack: a chain of references can be longer
    // than the call stack allows.
    private static List<string> FindCyclicProperties(
        Dictionary<string, IReadOnlyList<CssComponentValue>?> own,
        HashSet<string> candidates,
        IEnumerable<string> roots,
        List<string> order)
    {
        var edges = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var cyclic = new List<string>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowLink = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var walk = new Stack<(string Node, int Next)>();
        foreach (var root in roots)
        {
            if (index.ContainsKey(root))
            {
                continue;
            }

            Enter(root);
            while (walk.Count > 0)
            {
                var (node, next) = walk.Pop();
                var references = edges[node];
                var entered = false;
                for (; next < references.Length && !entered; next++)
                {
                    var reference = references[next];
                    if (!index.ContainsKey(reference))
                    {
                        walk.Push((node, next + 1));
                        Enter(reference);
                        entered = true;
                    }
                    else if (onStack.Contains(reference))
                    {
                        lowLink[node] = Math.Min(lowLink[node], index[reference]);
                    }
                }

                if (entered)
                {
                    continue;
                }

                Leave(node, references);
                if (walk.Count > 0)
                {
                    var parent = walk.Peek().Node;
                    lowLink[parent] = Math.Min(lowLink[parent], lowLink[node]);
                }
            }
        }

        return cyclic;

        void Enter(string node)
        {
            index[node] = lowLink[node] = index.Count;
            stack.Push(node);
            onStack.Add(node);
            var references = new HashSet<string>(StringComparer.Ordinal);
            CollectVarReferences(own[node]!, references, deferAttributes: true);
            references.IntersectWith(candidates);
            edges[node] = [.. references];
            walk.Push((node, 0));
        }

        void Leave(string node, string[] references)
        {
            if (lowLink[node] != index[node])
            {
                return;
            }

            var component = new List<string>();
            string member;
            do
            {
                member = stack.Pop();
                onStack.Remove(member);
                component.Add(member);
            }
            while (!string.Equals(member, node, StringComparison.Ordinal));

            if (component.Count > 1 || references.Contains(node))
            {
                cyclic.AddRange(component);
            }
            else
            {
                order.Add(node);
            }
        }
    }

    /// <summary>Collects the name in every <c>var()</c> of
    /// <paramref name="values"/>, including those in fallbacks, which still
    /// count as references (CSS Variables 1 §3.3).</summary>
    internal static void CollectVarReferences(
        IReadOnlyList<CssComponentValue> values, HashSet<string> into, bool deferAttributes = false)
    {
        foreach (var value in values)
        {
            switch (value)
            {
                case CssFunction function when function.Name.Equals("var", StringComparison.OrdinalIgnoreCase):
                    foreach (var argument in function.Values)
                    {
                        if (argument is CssTokenValue { Token.Type: CssTokenType.Whitespace })
                        {
                            continue;
                        }

                        if (argument is CssTokenValue { Token: { Type: CssTokenType.Ident } token }
                            && token.Value.StartsWith("--", StringComparison.Ordinal))
                        {
                            into.Add(token.Value);
                        }

                        break;
                    }

                    CollectVarReferences(function.Values, into, deferAttributes);
                    break;
                case CssFunction function when deferAttributes &&
                    (function.Name.Equals("attr", StringComparison.OrdinalIgnoreCase)
                    || function.Name.Equals("if", StringComparison.OrdinalIgnoreCase)
                    || function.Name.Equals("random-item", StringComparison.OrdinalIgnoreCase)):
                    // Unselected alternatives have no edge. The resolver
                    // observes references in the argument actually used.
                    break;
                case CssFunction function:
                    CollectVarReferences(function.Values, into, deferAttributes);
                    break;
                case CssSimpleBlock block:
                    CollectVarReferences(block.Values, into, deferAttributes);
                    break;
            }
        }
    }

    /// <summary>
    /// The element's custom properties during computation. Reading a declared
    /// property that is not yet computed computes it first, so references
    /// resolve in dependency order and read validated values.
    /// </summary>
    /// <remarks><paramref name="lookup"/> holds the values of the names the
    /// element does not resolve itself, and <paramref name="inherited"/> the
    /// parent's values, which an invalid registered property takes.</remarks>
    private sealed class Resolver(
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> lookup,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> inherited,
        Dictionary<string, IReadOnlyList<CssComponentValue>?> own,
        HashSet<string> unresolved,
        IReadOnlyDictionary<string, CustomPropertyRegistration> registrations,
        Element element, ArbitrarySubstitution.IdentifierContext? identifiers = null) : ArbitrarySubstitution.ICustomPropertyLookup
    {
        public ArbitrarySubstitution.IdentifierContext? Identifiers { get; } = identifiers;

        // The static dependency graph cannot see through attribute text.
        // Include only active substitutions when looking for dynamic cycles.
        private readonly List<string> _active = [];
        private HashSet<string>? _cyclic;

        public void Resolve(string name)
        {
            if (!unresolved.Remove(name))
            {
                return;
            }

            registrations.TryGetValue(name, out var registration);
            var value = own[name]!;
            while (true)
            {
                if (CssValueParser.ContainsSubstitutionFunction(value))
                {
                    var substituted = new List<CssComponentValue>(value.Count);
                    _active.Add(name);
                    var valid = ArbitrarySubstitution.TrySubstitute(value, this, element, substituted, name);
                    _active.RemoveAt(_active.Count - 1);
                    value = valid && _cyclic?.Contains(name) != true ? WithText(value, substituted) : null;
                }
                if (value is null || CssWideKeyword(value) is not { } keyword)
                {
                    break;
                }
                if (keyword is "revert" or "revert-layer" or "revert-rule"
                    && Identifiers?.Rollback?.Previous(name, keyword) is { } previous)
                {
                    value = previous;
                    continue;
                }
                own[name] = ResolveKeyword(keyword, name, registration, inherited);
                return;
            }
            // Registered values compute on the declaring element. An
            // untyped variable instead counts siblings at its use site.
            if (registration is { Syntax.IsUniversal: false } && value is not null)
            {
                var bound = TreeCounting.BindTokens(CssRandom.Index(value, name), element);
                if (!ReferenceEquals(bound, value) && Identifiers is { } context)
                {
                    context.ReadsSiblings = true;
                }
                value = bound;
            }
            if (value is null || (registration is not null && !registration.Syntax.Matches(value)))
            {
                value = InvalidAtComputedValueTime(name, registration, inherited);
            }

            own[name] = value;
        }

        // CSS Variables 1 §4.1: the substituted value serializes from the
        // authored text, comments included, with each reference replaced.
        private IReadOnlyList<CssComponentValue> WithText(IReadOnlyList<CssComponentValue> declared, List<CssComponentValue> substituted)
        {
            if (declared is not SourcedComponentValues sourced)
            {
                return substituted;
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            CollectVarReferences(declared, names, deferAttributes: true);
            var referenced = new Dictionary<string, IReadOnlyList<CssComponentValue>?>(names.Count, StringComparer.Ordinal);
            var pending = 0;
            foreach (var name in names)
            {
                referenced[name] = TryGetValue(name, out var value) ? value : null;
                if (value is SourcedComponentValues reference)
                {
                    pending = Math.Max(pending, reference.PendingTextDepth);
                }
            }

            var result = new SourcedComponentValues(
                substituted,
                () => SubstitutionText.Substitute(sourced.Text, referenced) ?? ComputedStyle.SerializeCustomProperty(substituted))
            {
                PendingTextDepth = pending + 1,
            };

            // The text of a value builds from the texts of the values it
            // reads. A long chain builds its text here in parts, so the first
            // read of the last value does not recurse through the chain.
            if (result.PendingTextDepth >= MaxPendingTextDepth)
            {
                _ = result.Text;
            }

            return result;
        }

        private const int MaxPendingTextDepth = 64;

        public bool IsResolving(string name) => _active.Contains(name);

        public bool TryGetValue(string name, [MaybeNullWhen(false)] out IReadOnlyList<CssComponentValue> value)
        {
            if (own.ContainsKey(name))
            {
                var index = _active.IndexOf(name);
                if (index >= 0 || _active.Count >= CssParser.MaxNestingDepth)
                {
                    if (index >= 0)
                    {
                        _cyclic ??= new(StringComparer.Ordinal);
                        for (var i = index; i < _active.Count; i++)
                        {
                            _cyclic.Add(_active[i]);
                        }
                    }
                    value = null;
                    return false;
                }
                Resolve(name);
                value = own[name];
                return value is not null;
            }

            return lookup.TryGetValue(name, out value);
        }
    }
}
