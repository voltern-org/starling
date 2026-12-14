// SPDX-License-Identifier: Apache-2.0
using System.Buffers;

namespace Starling.Common.Encoding;

public static class BinaryBase64
{
    private static readonly SearchValues<char> Whitespace = SearchValues.Create("\t\n\f\r ");

    public static string? Encode(string binary)
    {
        if (binary.AsSpan().ContainsAnyInRange('\u0100', char.MaxValue))
        {
            return null;
        }

        byte[]? rented = null;
        Span<byte> bytes = binary.Length <= 512 ? stackalloc byte[binary.Length] : (rented = ArrayPool<byte>.Shared.Rent(binary.Length));
        try
        {
            int written = System.Text.Encoding.Latin1.GetBytes(binary, bytes);
            return Convert.ToBase64String(bytes[..written]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public static string? Decode(string encoded)
    {
        ReadOnlySpan<char> source = encoded;
        int first = source.IndexOfAny(Whitespace);
        if (first < 0 && source.Length % 4 == 0)
        {
            return DecodePadded(source);
        }

        // Remove all five ASCII whitespace characters before restoring missing padding.
        int capacity = encoded.Length + 2;
        char[]? rented = null;
        Span<char> chars = capacity <= 256 ? stackalloc char[capacity] : (rented = ArrayPool<char>.Shared.Rent(capacity));
        try
        {
            int length = 0;
            while (first >= 0)
            {
                source[..first].CopyTo(chars[length..]);
                length += first;
                source = source[(first + 1)..];
                first = source.IndexOfAny(Whitespace);
            }

            source.CopyTo(chars[length..]);
            length += source.Length;
            int padding = (-length) & 3;
            if (padding == 3)
            {
                return null;
            }

            chars.Slice(length, padding).Fill('=');
            return DecodePadded(chars[..(length + padding)]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    private static string? DecodePadded(ReadOnlySpan<char> source)
    {
        int capacity = source.Length / 4 * 3;
        byte[]? rented = null;
        Span<byte> bytes = capacity <= 512 ? stackalloc byte[capacity] : (rented = ArrayPool<byte>.Shared.Rent(capacity));
        try
        {
            return Convert.TryFromBase64Chars(source, bytes, out int count)
                ? System.Text.Encoding.Latin1.GetString(bytes[..count])
                : null;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
