// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Security.Cryptography;

namespace Starling.Net.Fetch;

/// <summary>Subresource Integrity §3.3: checks a body against integrity metadata.</summary>
public static class Integrity
{
    private static readonly SearchValues<char> Whitespace = SearchValues.Create(" \t\n\f\r");

    /// <summary>"Do bytes match metadataList": true when the metadata has no
    /// valid entry, or when a digest of the strongest algorithm in it matches.</summary>
    public static bool Matches(ReadOnlySpan<byte> bytes, string metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var tokens = metadata.AsSpan();
        var strongest = 0;
        var first = 0;
        foreach (var range in tokens.SplitAny(Whitespace))
        {
            var token = tokens[range];
            var dash = token.IndexOf('-');
            var strength = dash > 0 ? Strength(token[..dash]) : 0;
            if (strength > strongest)
            {
                strongest = strength;
                first = range.Start.Value;
                if (strength == 512)
                {
                    break;
                }
            }
        }

        if (strongest == 0)
        {
            return true;
        }

        // Hash the body once, independent of the number of candidate digests.
        Span<byte> hash = stackalloc byte[SHA512.HashSizeInBytes];
        var count = strongest switch
        {
            256 => SHA256.HashData(bytes, hash),
            384 => SHA384.HashData(bytes, hash),
            _ => SHA512.HashData(bytes, hash),
        };
        Span<char> encoded = stackalloc char[(SHA512.HashSizeInBytes + 2) / 3 * 4];
        Convert.TryToBase64Chars(hash[..count], encoded, out var written);
        var actual = encoded[..written].TrimEnd('=');
        tokens = tokens[first..];
        foreach (var range in tokens.SplitAny(Whitespace))
        {
            var token = tokens[range];
            var dash = token.IndexOf('-');
            if (dash <= 0 || Strength(token[..dash]) != strongest)
            {
                continue;
            }

            var digest = token[(dash + 1)..];
            var options = digest.IndexOf('?');
            if (options >= 0)
            {
                digest = digest[..options];
            }

            if (MatchesDigest(digest.TrimEnd('='), actual))
            {
                return true;
            }
        }

        return false;
    }

    // HTML “match integrity metadata”. Unknown algorithms and options
    // do not identify a different preload. Verification still uses Matches.
    internal static bool MetadataMatches(string consumer, string preload)
    {
        if (consumer.Length == 0 || string.Equals(consumer, preload, StringComparison.Ordinal))
        {
            return true;
        }

        var requested = Metadata(consumer);
        return requested.Count == 0 || requested.SetEquals(Metadata(preload));

        static HashSet<string> Metadata(ReadOnlySpan<char> value)
        {
            var items = new HashSet<string>(StringComparer.Ordinal);
            foreach (var range in value.SplitAny(Whitespace))
            {
                var token = value[range];
                var dash = token.IndexOf('-');
                if (dash > 0 && Strength(token[..dash]) != 0)
                {
                    var options = token.IndexOf('?');
                    items.Add((options < 0 ? token : token[..options]).ToString());
                }
            }
            return items;
        }
    }

    private static int Strength(ReadOnlySpan<char> algorithm) =>
        algorithm.Equals("sha256", StringComparison.OrdinalIgnoreCase) ? 256
        : algorithm.Equals("sha384", StringComparison.OrdinalIgnoreCase) ? 384
        : algorithm.Equals("sha512", StringComparison.OrdinalIgnoreCase) ? 512
        : 0;

    // base64 and base64url spell the same digest.
    private static bool MatchesDigest(ReadOnlySpan<char> digest, ReadOnlySpan<char> actual)
    {
        if (digest.Length != actual.Length)
        {
            return false;
        }

        for (var i = 0; i < digest.Length; i++)
        {
            var c = digest[i] switch { '-' => '+', '_' => '/', var other => other };
            if (c != actual[i])
            {
                return false;
            }
        }

        return true;
    }
}
