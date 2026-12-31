// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Selectors;
using Starling.Dom;

namespace Starling.Css.Cssom;

/// <summary>Where a rule list sits, which decides how inserted text parses
/// and which rules it may hold.</summary>
internal enum CssomRuleContext
{
    Unknown = 0,
    StyleSheet,
    GroupingRule,
    Function,

    /// <summary>Inside a style rule, directly or through group rules (CSS Nesting 1).</summary>
    StyleRule,

    /// <summary>Inside <c>@page</c>, which holds only margin rules. Starling
    /// exposes no margin rule, so script cannot insert one.</summary>
    PageRule,
}

/// <summary>
/// A live CSSOM rule list (CSSOM §6.3 CSSRuleList) owned by a style sheet or a
/// rule. It also keeps the at-rules that Starling parses but exposes no CSSOM
/// interface for. They stay in the cascade in source order.
/// </summary>
public sealed class CssomRuleList
{
    private readonly List<CssomRule> _rules = [];
    private readonly Action _changed;

    // The number of unexposed rules. While it is 0, an index needs no mapping.
    private int _hidden;

    internal CssomRuleList(CssomStyleSheet sheet, Action changed)
    {
        OwnerSheet = sheet;
        _changed = changed;
    }

    internal CssomRuleList(CssomRule rule, Action changed, SelectorParseContext selectors)
    {
        OwnerRule = rule;
        _changed = changed;
        _selectors = selectors;
    }

    // A rule list in a rule takes the context of the sheet it was parsed in.
    private readonly SelectorParseContext? _selectors;

    /// <summary>CSS Namespaces 3 §3: the context the selectors of this list's
    /// rules parse in, with the prefixes the sheet's <c>@namespace</c> rules declare.</summary>
    internal SelectorParseContext Selectors => _selectors ?? SheetSelectors();

    private SelectorParseContext SheetSelectors()
    {
        Dictionary<string, string>? namespaces = null;
        foreach (var rule in Rules)
        {
            if (rule is CssomNamespaceRule ns)
            {
                (namespaces ??= new(StringComparer.Ordinal))[ns.Prefix] = ns.NamespaceURI;
            }
        }

        return namespaces is null ? SelectorParseContext.Default : new() { Namespaces = namespaces };
    }

    internal CssomStyleSheet? OwnerSheet { get; }

    internal CssomRule? OwnerRule { get; }

    public int Length => _rules.Count - _hidden;

    /// <summary>The rule at <paramref name="index"/>, or null past the end.</summary>
    public CssomRule? Item(int index)
    {
        var position = Position(index);
        return position < _rules.Count ? _rules[position] : null;
    }

    /// <summary>The rules that script sees, in order.</summary>
    public IEnumerable<CssomRule> Rules => _rules.Where(r => r.IsExposed);

    /// <summary>The rules as the cascade reads them, with every CSSOM edit applied.</summary>
    internal IEnumerable<CssRule> CascadeRules => _rules.Select(r => r.CascadeRule);

    /// <summary>Appends a parsed rule while the owner is built. Raises no change.</summary>
    internal void Add(CssRule source, CssomRuleContext context)
    {
        var rule = CssomRule.Create(source, context, Selectors);
        // Appending to a style sheet can only misplace @import and @namespace,
        // so other rules skip the check that walks the list.
        if (rule.IsExposed && (context != CssomRuleContext.StyleSheet || rule is CssomImportRule or CssomNamespaceRule)
            && !(context == CssomRuleContext.StyleSheet ? CanInsert(rule, [.. Rules], Length, context) : CanInsert(rule, [], 0, context)))
        {
            // A rule that is invalid in this position is dropped.
            rule = new CssomUnexposedRule(source);
        }

        rule.Owner = this;
        _rules.Add(rule);
        if (!rule.IsExposed)
        {
            _hidden++;
        }
    }

    internal void Clear()
    {
        foreach (var rule in _rules)
        {
            rule.Owner = null;
        }

        _rules.Clear();
        _hidden = 0;
    }

    internal void NotifyChanged() => _changed();

    /// <summary>CSSOM §6.3 "insert a CSS rule" for a rule list that is not a
    /// style sheet's: throws IndexSizeError past the end, SyntaxError for text
    /// that is not one rule, and HierarchyRequestError for a rule that cannot
    /// sit here. Returns <paramref name="index"/>.</summary>
    internal int InsertRule(string text, int index, CssomRuleContext context)
    {
        CheckIndex(index);
        return Insert(CssomRule.Parse(text, context, Selectors), index, context);
    }

    /// <summary>Inserts a parsed rule at <paramref name="index"/> after the
    /// CSS placement checks.</summary>
    internal int Insert(CssomRule rule, int index, CssomRuleContext context)
    {
        CheckIndex(index);
        var exposed = Rules.ToList();
        if (!CanInsert(rule, exposed, index, context))
        {
            throw DomException.Create("HierarchyRequestError", $"The rule cannot be inserted at index {index}.");
        }

        if (rule is CssomNamespaceRule && exposed.Any(r => r is not (CssomImportRule or CssomNamespaceRule)))
        {
            throw DomException.Create("InvalidStateError", "@namespace can only be inserted before every rule other than @import.");
        }

        rule.Owner = this;
        _rules.Insert(Position(index), rule);
        _changed();
        return index;
    }

    /// <summary>CSSOM §6.3 "remove a CSS rule": throws IndexSizeError when no
    /// rule has <paramref name="index"/>, and InvalidStateError for an
    /// <c>@namespace</c> rule while other rules follow it.</summary>
    internal void RemoveAt(int index)
    {
        if ((uint)index >= (uint)Length)
        {
            throw DomException.Create("IndexSizeError", $"No rule has the index {(uint)index}.");
        }

        var position = Position(index);
        var old = _rules[position];
        if (old is CssomNamespaceRule && Rules.Any(r => r is not (CssomImportRule or CssomNamespaceRule)))
        {
            throw DomException.Create("InvalidStateError", "@namespace cannot be removed while other rules follow it.");
        }

        _rules.RemoveAt(position);
        old.Owner = null;
        _changed();
    }

    /// <summary>Removes <paramref name="rule"/>, which belongs to this list.</summary>
    internal void Remove(CssomRule rule)
    {
        if (_rules.Remove(rule))
        {
            rule.Owner = null;
            _changed();
        }
    }

    /// <summary>Appends <paramref name="rule"/> without placement checks.</summary>
    internal void Append(CssomRule rule)
    {
        rule.Owner = this;
        _rules.Add(rule);
        _changed();
    }

    private void CheckIndex(int index)
    {
        if ((uint)index > (uint)Length)
        {
            throw DomException.Create("IndexSizeError", $"The index {(uint)index} is past the end of the rule list.");
        }
    }

    // The position in _rules of the exposed rule at `index`, or of the end.
    private int Position(int index)
    {
        if (index < 0)
        {
            return _rules.Count;
        }

        if (_hidden == 0)
        {
            return Math.Min(index, _rules.Count);
        }

        var seen = 0;
        for (var i = 0; i < _rules.Count; i++)
        {
            if (!_rules[i].IsExposed)
            {
                continue;
            }

            if (seen == index)
            {
                return i;
            }

            seen++;
        }

        return _rules.Count;
    }

    // CSS Syntax 3 §8.1, CSS Namespaces 3 §2 and CSS Cascade 5 §6.4.2:
    // @import and @namespace come first, after only @layer statements; nested
    // rule lists hold only style rules, nested declarations and group rules.
    private static bool CanInsert(CssomRule rule, List<CssomRule> exposed, int index, CssomRuleContext context)
    {
        if (context == CssomRuleContext.Function)
        {
            return rule is CssomFunctionDeclarations or CssomConditionRule;
        }
        if (context == CssomRuleContext.PageRule)
        {
            return false;
        }

        if (context != CssomRuleContext.StyleSheet)
        {
            if (rule is CssomImportRule or CssomNamespaceRule)
            {
                return false;
            }

            return context != CssomRuleContext.StyleRule || rule is CssomStyleRule or CssomNestedDeclarations
                or CssomConditionRule or CssomLayerBlockRule or CssomLayerStatementRule or CssomStartingStyleRule or CssomScopeRule;
        }

        var before = exposed.Take(index).ToList();
        var after = exposed.Skip(index).ToList();
        return rule switch
        {
            CssomImportRule => before.All(r => r is CssomImportRule or CssomLayerStatementRule),
            CssomNamespaceRule => before.All(r => r is CssomImportRule or CssomNamespaceRule or CssomLayerStatementRule)
                && !after.Any(r => r is CssomImportRule),
            CssomLayerStatementRule => !after.Any(r => r is CssomNamespaceRule)
                && (!after.Any(r => r is CssomImportRule) || before.All(r => r is CssomImportRule or CssomLayerStatementRule)),
            _ => !after.Any(r => r is CssomImportRule or CssomNamespaceRule),
        };
    }
}
