// SPDX-License-Identifier: Apache-2.0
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

    // Per open parent, the names its children created.
    private readonly Stack<List<string>> _created = new();

    public CounterScopes()
    {
        _created.Push([]);
    }

    /// <summary>True once a value was read, so the output depends on the counters.</summary>
    public bool WasRead { get; private set; }

    /// <summary>How many times a counter was created, changed or read.</summary>
    public int Uses { get; private set; }

    public void EnterChildren() => _created.Push([]);

    public void ExitChildren()
    {
        foreach (var name in _created.Pop())
        {
            var stack = _instances[name];
            stack.RemoveAt(stack.Count - 1);
        }
    }

    /// <summary>Creates a counter; one a preceding sibling created is replaced, not nested.</summary>
    public void Reset(string name, int value)
    {
        Uses++;
        var created = _created.Peek();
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
