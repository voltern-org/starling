// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Runtime;

/// <summary>The WeakMap entries of one key, stored on the key itself. A value
/// is then reachable only through its key, by ordinary tracing. Storing values
/// in a <c>ConditionalWeakTable</c> instead makes the collector's
/// dependent-handle pass quadratic for a chain in which each value is the next
/// key, and that pass stops every thread.</summary>
/// <remarks>Each entry refers to its map weakly, so a key does not keep a map
/// alive. When a map dies first, its entry and value stay on the key until the
/// next WeakMap operation on that key removes them.</remarks>
internal sealed class WeakMapEntries
{
    private readonly List<(WeakReference<JsWeakMap> Map, JsValue Value)> _entries = new(1);

    public bool TryGetValue(JsWeakMap map, out JsValue value)
    {
        var i = IndexOf(map);
        value = i >= 0 ? _entries[i].Value : JsValue.Undefined;
        return i >= 0;
    }

    public void Set(JsWeakMap map, JsValue value)
    {
        var i = IndexOf(map);
        if (i >= 0)
        {
            _entries[i] = (_entries[i].Map, value);
        }
        else
        {
            _entries.Add((new WeakReference<JsWeakMap>(map), value));
        }
    }

    public bool Remove(JsWeakMap map)
    {
        var i = IndexOf(map);
        if (i < 0)
        {
            return false;
        }

        _entries.RemoveAt(i);
        return true;
    }

    /// <summary>Finds the entry of <paramref name="map"/> and drops entries
    /// whose map has been collected.</summary>
    private int IndexOf(JsWeakMap map)
    {
        var found = -1;
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            if (!_entries[i].Map.TryGetTarget(out var owner))
            {
                _entries.RemoveAt(i);
                if (found > i)
                {
                    found--;
                }
            }
            else if (ReferenceEquals(owner, map))
            {
                found = i;
            }
        }

        return found;
    }
}
