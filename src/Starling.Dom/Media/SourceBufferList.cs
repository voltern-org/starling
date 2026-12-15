// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;

namespace Starling.Dom.Media;

/// <summary>Media Source Extensions §6 <c>SourceBufferList</c>: an ordered list of source buffers.</summary>
public sealed class SourceBufferList : EventTarget
{
    private readonly List<SourceBuffer> _buffers = [];

    public int Length => _buffers.Count;

    /// <summary>The buffer at <paramref name="index"/>, or null past the end.</summary>
    public SourceBuffer? Item(int index) => (uint)index < (uint)_buffers.Count ? _buffers[index] : null;

    internal IReadOnlyList<SourceBuffer> Buffers => _buffers;

    internal bool Contains(SourceBuffer buffer) => _buffers.Contains(buffer);

    internal void Add(SourceBuffer buffer) => _buffers.Add(buffer);

    internal bool Remove(SourceBuffer buffer) => _buffers.Remove(buffer);

    internal void Clear() => _buffers.Clear();
}
