// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>Live UTF-16 offsets in a text control's API value, independent of its selection.</summary>
public sealed class OpaqueRange : IAbstractRange
{
    private OpaqueRange(Element control, int start, int end)
    {
        Control = control;
        StartOffset = start;
        EndOffset = end;
    }

    public Element? Control { get; private set; }
    Node? IAbstractRange.StartContainer => null;
    Node? IAbstractRange.EndContainer => null;
    public int StartOffset { get; private set; }
    public int EndOffset { get; private set; }
    public bool Collapsed => StartOffset == EndOffset;

    public static OpaqueRange Create(Element control, uint start, uint end)
    {
        ArgumentNullException.ThrowIfNull(control);
        if (!HtmlFormControls.SupportsSelectionApi(control))
        {
            throw DomException.Create("NotSupportedError", "This control does not support value ranges.");
        }

        var value = HtmlFormControls.Value(control);
        if (start > value.Length || end > value.Length)
        {
            throw DomException.Create("IndexSizeError", "A range offset exceeds the control's value length.");
        }

        var range = new OpaqueRange(control, (int)start, (int)Math.Max(start, end));
        var tracker = control.FormState.ValueRanges ??= new Tracker(value);
        tracker.Add(range);
        if (control.OwnerDocument is { } document)
        {
            document.HasOpaqueRanges = true;
        }

        return range;
    }

    public void Disconnect()
    {
        Control = null;
        StartOffset = EndOffset = 0;
    }

    internal sealed class Tracker(string value)
    {
        private readonly List<WeakReference<OpaqueRange>> _ranges = [];

        public void Add(OpaqueRange range)
        {
            if (_ranges.Count == _ranges.Capacity)
            {
                _ranges.RemoveAll(static weak => !weak.TryGetTarget(out var target) || target.Control is null);
            }

            _ranges.Add(new(range));
        }

        public void ValueChanged(Element control)
        {
            var current = HtmlFormControls.Value(control);
            if (current != value)
            {
                Replace(current, 0, value.Length);
            }
        }

        public void Replace(string current, int start, int count)
        {
            var inserted = current.Length - value.Length + count;
            // Sanitization can remove text outside the requested replacement (e.g. URL whitespace).
            if (inserted < 0 || start + count > value.Length || start + inserted > current.Length
                || !current.AsSpan(0, start).SequenceEqual(value.AsSpan(0, start))
                || !current.AsSpan(start + inserted).SequenceEqual(value.AsSpan(start + count)))
            {
                start = 0;
                count = value.Length;
                inserted = current.Length;
            }

            value = current;
            foreach (var weak in _ranges)
            {
                if (weak.TryGetTarget(out var range) && range.Control is not null)
                {
                    range.StartOffset = DomRange.OffsetAfterReplace(range.StartOffset, start, count, inserted);
                    range.EndOffset = DomRange.OffsetAfterReplace(range.EndOffset, start, count, inserted);
                }
            }
        }

        public void DisconnectAll()
        {
            foreach (var weak in _ranges)
            {
                if (weak.TryGetTarget(out var range))
                {
                    range.Disconnect();
                }
            }

            _ranges.Clear();
        }
    }

    internal static void DisconnectFrom(Node node)
    {
        if (node is Element { FormStateIfAny: { ValueRanges: { } ranges } state })
        {
            ranges.DisconnectAll();
            state.ValueRanges = null;
        }
    }
}
