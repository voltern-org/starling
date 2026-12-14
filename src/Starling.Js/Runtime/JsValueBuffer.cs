// SPDX-License-Identifier: Apache-2.0

using System.Buffers;

namespace Starling.Js.Runtime;

/// <summary>A synchronous snapshot for operations that collect an unknown
/// number of values before calling script or creating an array.</summary>
internal ref struct JsValueBuffer
{
    private JsValue[]? _items;

    internal int Count { get; private set; }

    internal readonly Span<JsValue> Values => _items.AsSpan(0, Count);

    internal void Add(JsValue value)
    {
        if (_items is null || Count == _items.Length)
        {
            Grow(checked(Count + 1));
        }

        _items![Count++] = value;
    }

    internal void AddRange(ReadOnlySpan<JsValue> values)
    {
        var length = checked(Count + values.Length);
        if (length > (_items?.Length ?? 0))
        {
            Grow(length);
        }

        values.CopyTo(_items.AsSpan(Count));
        Count = length;
    }

    private void Grow(int length)
    {
        var next = ArrayPool<JsValue>.Shared.Rent(length);
        if (_items is not null)
        {
            Values.CopyTo(next);
            ArrayPool<JsValue>.Shared.Return(_items, clearArray: true);
        }
        _items = next;
    }

    public void Dispose()
    {
        if (_items is not null)
        {
            ArrayPool<JsValue>.Shared.Return(_items, clearArray: true);
            _items = null;
            Count = 0;
        }
    }
}
