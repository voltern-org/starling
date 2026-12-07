// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;

namespace Starling.Codecs;

/// <summary>
/// Selects one encoded image from a Windows icon or cursor directory.
/// </summary>
internal static class IconDirectory
{
    private const int DirectoryEntrySize = 16;

    /// <summary>Returns the largest entry. Greater bit depth breaks a tie for icons.</summary>
    public static ReadOnlyMemory<byte> SelectLargestEntry(ReadOnlyMemory<byte> container)
    {
        var bytes = container.Span;
        if (bytes.Length < 6)
        {
            throw new ImageDecodeException("ICO: truncated header.");
        }

        var type = BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]);
        var count = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]), (bytes.Length - 6) / DirectoryEntrySize);
        Entry? best = null;
        for (var i = 0; i < count; i++)
        {
            var dir = bytes.Slice(6 + (i * DirectoryEntrySize), DirectoryEntrySize);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(dir[8..]);
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(dir[12..]);
            if (size == 0 || offset >= bytes.Length || size > bytes.Length - offset)
            {
                continue;
            }

            var entry = new Entry(
                dir[0] == 0 ? 256 : dir[0],
                dir[1] == 0 ? 256 : dir[1],
                type == 1 ? BinaryPrimitives.ReadUInt16LittleEndian(dir[6..]) : 0,
                (int)offset,
                (int)size);
            if (best is null || entry.IsBetterThan(best.Value))
            {
                best = entry;
            }
        }

        if (best is not { } chosen)
        {
            throw new ImageDecodeException("ICO: the directory has no usable entry.");
        }

        return container.Slice(chosen.Offset, chosen.Length);
    }

    private readonly record struct Entry(int Width, int Height, int BitCount, int Offset, int Length)
    {
        private int Area => Width * Height;

        public bool IsBetterThan(Entry other) =>
            Area > other.Area || (Area == other.Area && BitCount > other.BitCount);
    }
}
