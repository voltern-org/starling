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
    private readonly record struct Instance(int Value, bool Reversed, ReversedCounter? Pending, int ContainmentDepth);
    private readonly Dictionary<string, List<Instance>> _instances = new(StringComparer.Ordinal);
    private readonly int[]? _starts;
    private List<ReversedCounter>? _pending;
    private int _nextStart;
    private int _element;
    private int _containmentDepth;

    private readonly record struct Scope(List<string> Created, Element? QuoteOrigin, int RestoreDepth, bool Shared = false);
    private readonly Stack<Scope> _scopes = new();
    private int _quoteDepth;

    public CounterScopes(int[]? starts = null)
    {
        _starts = starts;
        _scopes.Push(new([], null, -1));
    }

    public bool HasPendingStarts => _pending is not null;

    public int[] FinishStarts()
    {
        if (_pending is null)
        {
            return [];
        }
        var starts = new int[_pending.Count];
        for (var i = 0; i < starts.Length; i++)
        {
            starts[i] = _pending[i].Finish();
        }
        return starts;
    }

    public void BeginElement() => _element++;

    public bool IsReversed(string name)
        => _instances.TryGetValue(name, out var instances) && instances.Count != 0
            && instances[^1].ContainmentDepth == _containmentDepth && instances[^1].Reversed;

    /// <summary>True once a value was read, so the output depends on the counters.</summary>
    public bool WasRead { get; private set; }

    /// <summary>How many times a counter was created, changed or read.</summary>
    public int Uses { get; private set; }

    public void EnterChildren(Element element, ComputedStyle style)
    {
        var origin = style.Get(PropertyId.Quotes) is CssKeyword { Name: "match-parent" }
            ? _scopes.Peek().QuoteOrigin ?? element : element;
        if (style.Get(PropertyId.Display) is CssKeyword { Name: "contents" })
        {
            // Its children are siblings of the surrounding boxes.
            _scopes.Push(new(_scopes.Peek().Created, origin, -1, Shared: true));
            return;
        }

        // Style containment lets the subtree see the incoming depth. Its
        // own changes to the depth stay local to this scope.
        var restore = ContainsStyle(style.Get(PropertyId.Contain))
            || style.Get(PropertyId.ContentVisibility) is CssKeyword { Name: "auto" or "hidden" };
        if (restore)
        {
            _containmentDepth++;
        }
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
        if (scope.Shared)
        {
            return;
        }
        if (scope.RestoreDepth >= 0)
        {
            _quoteDepth = scope.RestoreDepth;
            _containmentDepth--;
        }
        foreach (var name in scope.Created)
        {
            var stack = _instances[name];
            stack.RemoveAt(stack.Count - 1);
        }
    }

    /// <summary>Creates a counter; one a preceding sibling created is replaced, not nested.</summary>
    public void Reset(string name, int value, bool reversed = false, bool automatic = false)
    {
        Uses++;
        var created = _scopes.Peek().Created;
        if (!_instances.TryGetValue(name, out var stack))
        {
            stack = [];
            _instances[name] = stack;
        }

        ReversedCounter? pending = null;
        if (automatic)
        {
            if (_starts is null)
            {
                pending = new ReversedCounter();
                (_pending ??= []).Add(pending);
            }
            else if (_nextStart < _starts.Length)
            {
                value = _starts[_nextStart++];
            }
        }
        var instance = new Instance(value, reversed, pending, _containmentDepth);
        if (created.Contains(name))
        {
            stack[^1] = instance;
            return;
        }

        stack.Add(instance);
        created.Add(name);
    }

    public void Increment(string name, int by)
    {
        Uses++;
        var stack = Instances(name, writing: true);
        var top = stack[^1];
        top.Pending?.Add(_element, by);
        stack[^1] = top with { Value = (int)Math.Clamp((long)top.Value + by, int.MinValue, int.MaxValue) };
    }

    public void Set(string name, int value)
    {
        Uses++;
        var stack = Instances(name, writing: true);
        var top = stack[^1];
        top.Pending?.Add(_element, 0, value);
        stack[^1] = top with { Value = value };
    }

    /// <summary>The innermost value of <paramref name="name"/>, created at 0 when none is in scope.</summary>
    public int Value(string name)
    {
        WasRead = true;
        Uses++;
        return Instances(name)[^1].Value;
    }

    /// <summary>Every nested value of <paramref name="name"/>, outermost first.</summary>
    public IReadOnlyList<int> Values(string name)
    {
        WasRead = true;
        Uses++;
        var instances = Instances(name);
        var values = new int[instances.Count];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = instances[i].Value;
        }
        return values;
    }

    // A counter used where none is in scope is created on the current element.
    private List<Instance> Instances(string name, bool writing = false)
    {
        // CSS Containment 2 §3.3. The outer counters remain readable,
        // but an increment or set must create a local one before writing.
        if (!_instances.TryGetValue(name, out var stack) || stack.Count == 0
            || writing && stack[^1].ContainmentDepth != _containmentDepth)
        {
            Reset(name, 0);
            stack = _instances[name];
        }

        return stack;
    }
}
