// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics.CodeAnalysis;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.PropertiesValues;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cascade;

internal static partial class ArbitrarySubstitution
{
    // CSS Functions 1 §3. Arguments evaluate in the caller. The body and
    // parameter defaults resolve function names in the definition's tree.
    private static bool TrySubstituteCustomFunction<TLookup>(
        CssFunction reference, TLookup caller, Element element, List<CssComponentValue> output,
        ref int budget, ref CssRandom.Sequence randoms, int depth, AttributeExpansion? expansion)
        where TLookup : ICustomPropertyLookup
    {
        if (depth >= CssParser.MaxNestingDepth || caller.Identifiers is not { Engine: { } engine } context)
        {
            return false;
        }
        var tree = caller is FunctionFrame parent ? parent.Scope
            : StyleEngine.ReferenceScope(element, context.Scope, reference.CallScopeRank);
        if (engine.FindFunction(reference.Name, ref tree) is not { } definition
            || !CustomFunction.ValidArguments(reference.Values, definition.Parameters.Length))
        {
            return false;
        }

        var arguments = new IReadOnlyList<CssComponentValue>?[definition.Parameters.Length];
        var input = new ComponentValues(reference.Values);
        var cursor = 0;
        var position = 0;
        var call = randoms.NextCall();
        while (cursor <= input.Length)
        {
            var argument = CustomFunction.Trim(CssAttrArgument.Unwrap(input.ReadArgument(ref cursor)));
            if (argument.Length == 0)
            {
                break;
            }
            var resolved = new List<CssComponentValue>(argument.Length);
            var valid = TrySubstitute(argument, caller, element, resolved, ref budget, ref randoms, depth + 1, expansion);
            if (budget < 0 || expansion?.Cyclic == true)
            {
                return false;
            }
            arguments[position++] = valid ? resolved : null;
        }

        for (; position < definition.Parameters.Length; position++)
        {
            if (definition.Parameters[position].Default is null)
            {
                return false;
            }
        }

        var stack = context.ActiveFunctions ??= [];
        for (var i = 0; i < stack.Count; i++)
        {
            if (ReferenceEquals(stack[i], definition))
            {
                context.FunctionCycle = Math.Min(context.FunctionCycle, i);
                return false;
            }
        }
        if (stack.Count >= CssParser.MaxNestingDepth)
        {
            budget = -1;
            return false;
        }
        stack.Add(definition);
        try
        {
            // Even selectors that match identical siblings can read a
            // different attribute or element-scoped fraction in a body.
            context.ReadsSiblings = true;
            var frame = new FunctionFrame(definition, tree, caller, context, call, element, depth + 1, expansion);
            var result = frame.Evaluate(arguments, ref budget);
            if (budget < 0 || result is null || stack.Count > context.FunctionCycle
                || !TryCharge(result, ref budget, depth))
            {
                return false;
            }
            var start = output.Count;
            output.AddRange(result);
            if (reference.AttributeTainted || HasAttributeValue(output, start))
            {
                MarkAttributeValues(output, start);
            }
            return true;
        }
        finally
        {
            stack.RemoveAt(stack.Count - 1);
            if (context.FunctionCycle == stack.Count)
            {
                context.FunctionCycle = int.MaxValue;
            }
        }
    }

    private sealed class FunctionFrame(
        CustomFunction function, ShadowRoot? tree, ICustomPropertyLookup caller, IdentifierContext context, string call,
        Element element, int depth, AttributeExpansion? expansion) : ICustomPropertyLookup
    {
        public ShadowRoot? Scope { get; } = tree;
        public IdentifierContext Identifiers => context;
        public CssResolutionContext? Lengths => caller.Lengths;

        private sealed class Slot(CustomPropertySyntax syntax, IReadOnlyList<CssComponentValue>? raw)
        {
            public CustomPropertySyntax Syntax { get; } = syntax;
            public IReadOnlyList<CssComponentValue>? Raw { get; } = raw;
            public IReadOnlyList<CssComponentValue>? Initial { get; init; }
            public IReadOnlyList<CssComponentValue>? Fallback { get; init; }
            public IReadOnlyList<CssComponentValue>? Value { get; set; }
            public bool Resolved { get; set; }
            public bool Cyclic { get; set; }
            public bool AttributeTainted { get; set; }
            public bool Parameter { get; init; }
        }

        private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
        private readonly List<Slot> _active = [];
        private int _remaining;

        public IReadOnlyList<CssComponentValue>? Evaluate(IReadOnlyList<CssComponentValue>?[] arguments, ref int budget)
        {
            _remaining = budget;
            for (var i = 0; i < arguments.Length; i++)
            {
                var parameter = function.Parameters[i];
                _slots.Add(parameter.Name, new Slot(parameter.Syntax, arguments[i]) { Fallback = parameter.Default, Parameter = true });
            }
            ResolveAll();

            // Parameters compute before body locals. A local can reset to
            // the parameter's computed value with the initial keyword.
            var declarations = new Dictionary<string, IReadOnlyList<CssComponentValue>>(StringComparer.Ordinal);
            Collect(function.Source.Rules, declarations);
            foreach (var (name, raw) in declarations)
            {
                var parameter = _slots.GetValueOrDefault(name);
                var syntax = name == "result" ? function.Syntax : parameter?.Syntax ?? CustomPropertySyntax.Universal;
                _slots[name] = new Slot(syntax, raw) { Initial = parameter?.Value };
            }
            ResolveAll();
            budget = _remaining;
            return _slots.GetValueOrDefault("result")?.Value;
        }

        private void Collect(IReadOnlyList<CssRule> rules, Dictionary<string, IReadOnlyList<CssComponentValue>> declarations)
        {
            foreach (var rule in rules)
            {
                if (rule is AtRule condition && context.Engine!.MatchesFunctionGroup(condition, element, context))
                {
                    Collect(condition.Rules, declarations);
                }
                else if (rule is StyleRule { IsNestedDeclarations: true } block)
                {
                    foreach (var item in block.Declarations)
                    {
                        if (item.Important || !CssAttrArgument.ValidReferences(item.Value))
                        {
                            continue;
                        }
                        if (item.Name.StartsWith("--", StringComparison.Ordinal))
                        {
                            declarations[item.Name] = item.Value;
                        }
                        else if (item.Name.Equals("result", StringComparison.OrdinalIgnoreCase))
                        {
                            declarations["result"] = item.Value;
                        }
                    }
                }
            }
        }

        private void ResolveAll()
        {
            foreach (var (name, slot) in _slots)
            {
                if (_remaining < 0)
                {
                    break;
                }
                Resolve(name, slot);
            }
        }

        public bool TryGetValue(string name, [MaybeNullWhen(false)] out IReadOnlyList<CssComponentValue> value)
        {
            if (!_slots.TryGetValue(name, out var slot))
            {
                return caller.TryGetValue(name, out value);
            }
            Resolve(name, slot);
            value = slot.Value;
            return value is not null;
        }

        public bool IsResolving(string name)
            => _slots.TryGetValue(name, out var slot) ? _active.Contains(slot) : caller.IsResolving(name);

        internal CustomPropertySyntax? LocalSyntax(string name)
            => _slots.TryGetValue(name, out var slot) ? slot.Syntax
                : caller is FunctionFrame parent ? parent.LocalSyntax(name) : null;

        internal IReadOnlyList<CssComponentValue>? Inherited(string name)
            => caller.TryGetValue(name, out var value) ? value : null;

        internal IReadOnlyList<CssComponentValue>? LocalKeyword(string name, string keyword)
        {
            if (_slots.TryGetValue(name, out var slot))
            {
                return keyword == "inherit" ? Inherited(name) : slot.Parameter ? slot.Value : slot.Initial;
            }
            return caller is FunctionFrame parent ? parent.LocalKeyword(name, keyword) : null;
        }

        internal bool RejectedAttribute(string name)
            => _slots.TryGetValue(name, out var slot) ? slot.AttributeTainted
                : caller is FunctionFrame parent && parent.RejectedAttribute(name);

        private void Resolve(string name, Slot slot)
        {
            if (slot.Resolved)
            {
                return;
            }
            var index = _active.IndexOf(slot);
            if (index >= 0)
            {
                for (; index < _active.Count; index++)
                {
                    _active[index].Cyclic = true;
                }
                return;
            }
            if (depth + _active.Count >= CssParser.MaxNestingDepth)
            {
                _remaining = -1;
                return;
            }

            _active.Add(slot);
            var computed = Compute(name, slot, slot.Raw) ?? Compute(name, slot, slot.Fallback);
            slot.Value = slot.Cyclic ? null : computed;
            slot.Resolved = true;
            _active.RemoveAt(_active.Count - 1);
        }

        private IReadOnlyList<CssComponentValue>? Compute(
            string name, Slot slot, IReadOnlyList<CssComponentValue>? value)
        {
            if (value is null || _remaining < 0)
            {
                return null;
            }
            var property = function.Name + "-" + name;
            if (CssValueParser.ContainsSubstitutionFunction(value))
            {
                var substitutions = new List<CssComponentValue>(value.Count);
                var randoms = new CssRandom.Sequence(property, early: true, call);
                if (!TrySubstitute(value, this, element, substitutions, ref _remaining, ref randoms, depth + _active.Count, expansion))
                {
                    return null;
                }
                value = substitutions;
            }

            // CSS-wide keywords in a result reach the declaration that
            // consumes it. In a local declaration they select a binding.
            if (name == "result" && slot.Syntax.IsUniversal)
            {
                return value;
            }
            if (PropertyRegistry.CssWideKeyword(value) is { } keyword)
            {
                if (keyword == "initial")
                {
                    return slot.Initial;
                }
                if (keyword != "inherit" || !caller.TryGetValue(name, out value))
                {
                    return null;
                }
            }
            if (slot.Syntax.IsUniversal)
            {
                return value;
            }
            value = TreeCounting.BindTokens(CssRandom.Index(value, property), element, call);
            if (!slot.Syntax.Matches(value))
            {
                // Choosing a fallback on a type mismatch still depends
                // on the attribute, even when the fallback is a URL.
                slot.AttributeTainted |= HasAttributeValue(value);
                return null;
            }
            context.NeedsLengths |= Lengths is null && slot.Syntax.IncludesLength;
            return slot.Syntax.Compute(value, Lengths ?? CssResolutionContext.Default, element.OwnerDocument?.BaseUrl);
        }
    }
}
