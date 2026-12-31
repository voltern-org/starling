// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Layout.Tree;

/// <summary>
/// The counters in scope during a box tree build in document order (CSS
/// Lists 3 §4.4). A counter an element creates is in scope for the element,
/// its descendants and its following siblings with their descendants, so it
/// leaves scope when its parent's children end.
/// </summary>
internal sealed class CounterScopes
{
    // Each name's nested instances, innermost last.
    private readonly Dictionary<string, List<int>> _instances = new(StringComparer.Ordinal);

    private readonly record struct Scope(List<string> Created, Element? QuoteOrigin, int RestoreDepth);
    private readonly Stack<Scope> _scopes = new();
    private int _quoteDepth;

    public CounterScopes()
    {
        _scopes.Push(new([], null, -1));
    }

    /// <summary>True once a value was read, so the output depends on the counters.</summary>
    public bool WasRead { get; private set; }

    /// <summary>How many times a counter was created, changed or read.</summary>
    public int Uses { get; private set; }

    public void EnterChildren(Element element, ComputedStyle style)
    {
        // Style containment lets the subtree see the incoming depth. Its
        // own changes to the depth stay local to this scope.
        var restore = ContainsStyle(style.Get(PropertyId.Contain))
            || style.Get(PropertyId.ContentVisibility) is CssKeyword { Name: "auto" or "hidden" };
        var origin = style.Get(PropertyId.Quotes) is CssKeyword { Name: "match-parent" }
            ? _scopes.Peek().QuoteOrigin ?? element : element;
        _scopes.Push(new([], origin, restore ? _quoteDepth : -1));
    }

    private static bool ContainsStyle(CssValue value)
    {
        if (value is CssValueList list)
        {
            foreach (var part in list.Values)
            {
                if (part is CssKeyword { Name: "style" })
                {
                    return true;
                }
            }
        }
        return value is CssKeyword { Name: "style" or "strict" or "content" };
    }

    public void AppendQuote(System.Text.StringBuilder text, CssValue quotes, QuoteAction action)
    {
        Uses++;
        WasRead = true;
        QuotationMarks.Append(text, _scopes.Peek().QuoteOrigin!, quotes, action, ref _quoteDepth);
    }

    public void ExitChildren()
    {
        var scope = _scopes.Pop();
        if (scope.RestoreDepth >= 0)
        {
            _quoteDepth = scope.RestoreDepth;
        }
        foreach (var name in scope.Created)
        {
            var stack = _instances[name];
            stack.RemoveAt(stack.Count - 1);
        }
    }

    /// <summary>Creates a counter; one a preceding sibling created is replaced, not nested.</summary>
    public void Reset(string name, int value)
    {
        Uses++;
        var created = _scopes.Peek().Created;
        if (!_instances.TryGetValue(name, out var stack))
        {
            stack = [];
            _instances[name] = stack;
        }

        if (created.Contains(name))
        {
            stack[^1] = value;
            return;
        }

        stack.Add(value);
        created.Add(name);
    }

    public void Increment(string name, int by)
    {
        Uses++;
        var stack = Instances(name);
        stack[^1] = unchecked(stack[^1] + by);
    }

    public void Set(string name, int value)
    {
        Uses++;
        Instances(name)[^1] = value;
    }

    /// <summary>The innermost value of <paramref name="name"/>, created at 0 when none is in scope.</summary>
    public int Value(string name)
    {
        WasRead = true;
        Uses++;
        return Instances(name)[^1];
    }

    /// <summary>Every nested value of <paramref name="name"/>, outermost first.</summary>
    public IReadOnlyList<int> Values(string name)
    {
        WasRead = true;
        Uses++;
        return [.. Instances(name)];
    }

    // A counter used where none is in scope is created on the current element.
    private List<int> Instances(string name)
    {
        if (!_instances.TryGetValue(name, out var stack) || stack.Count == 0)
        {
            Reset(name, 0);
            stack = _instances[name];
        }

        return stack;
    }
}
