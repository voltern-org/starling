// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;

namespace Starling.Layout.Tree;

/// <summary>The operations on one automatically sized reversed counter.
/// CSS Lists 3 §4.4.2 counts the net increment once per element, ending
/// at the first element that sets the counter.</summary>
internal sealed class ReversedCounter
{
    private readonly List<int> _changes = [];
    private int _element;
    private bool _set;

    public void Add(int element, int delta, int? set = null)
    {
        if (_element != element || _changes.Count == 0)
        {
            if (_set)
            {
                return;
            }
            _element = element;
            _changes.Add(delta);
            _changes.Add(0);
        }
        else if (!_set)
        {
            _changes[^2] = (int)Math.Clamp((long)_changes[^2] + delta, int.MinValue, int.MaxValue);
        }

        if (set is { } value)
        {
            if (_set)
            {
                _changes[^1] = value;
            }
            else
            {
                _changes[^1] = 1;
                _changes.Add(value);
                _set = true;
            }
        }
    }

    public int Finish()
    {
        // The final scan consumes the log. Do not duplicate long lists
        // just to pass their contiguous storage across the native ABI.
        var changes = CollectionsMarshal.AsSpan(_changes);
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.CssReversedCounter(changes) == true)
        {
            return changes[0];
        }
#endif
        long total = 0;
        long last = 0;
        for (var i = 0; i < changes.Length; i += 2)
        {
            var step = -(long)changes[i];
            if (step != 0)
            {
                last = step;
            }
            if (changes[i + 1] == 1)
            {
                total += changes[i + 2];
                break;
            }
            total += step;
        }
        return (int)Math.Clamp(total + last, int.MinValue, int.MaxValue);
    }
}
