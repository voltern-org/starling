using System.Buffers;
using System.Collections;
using System.Runtime.InteropServices;

namespace Starling.Dom;

public sealed class DomTokenList : IReadOnlyList<string>
{
    private static readonly SearchValues<char> AsciiWhitespace = SearchValues.Create(" \t\n\f\r");
    private static readonly TokenSnapshot EmptyTokens = new(0);

    private sealed class TokenSnapshot(int capacity) : List<string>(capacity)
    {
        public string Raw { get; set; } = string.Empty;
    }

    [ThreadStatic]
    private static HashSet<string>? s_tokenIndex;

    private readonly Element _element;
    private readonly string _attributeName;

    // Published lists are never mutated. Iterators can keep their original
    // snapshot when the reflected attribute changes.
    private volatile TokenSnapshot? _cachedTokens;

    internal DomTokenList(Element element, string attributeName)
    {
        _element = element;
        _attributeName = attributeName;
    }

    /// <summary>The attribute's supported tokens in ASCII lowercase, or null
    /// when the attribute defines none.</summary>
    public IReadOnlySet<string>? SupportedTokens { get; init; }

    /// <summary>DOM <c>supports()</c>: whether the lowercased token is supported.
    /// Throws <see cref="InvalidOperationException"/> when the attribute defines
    /// no supported tokens.</summary>
    public bool Supports(string token) => SupportedTokens is { } supported
        ? supported.Contains(token.ToLowerInvariant())
        : throw new InvalidOperationException("The attribute defines no supported tokens.");

    public int Count => Tokens.Count;

    public string this[int index] => Tokens[index];

    public string Value
    {
        get => _element.GetAttribute(_attributeName) ?? string.Empty;
        set => _element.SetAttribute(_attributeName, value);
    }
    public string? ItemAt(int index)
    {
        var tokens = Tokens;
        return (uint)index < (uint)tokens.Count ? tokens[index] : null;
    }

    public bool HasToken(string token) => IndexOfOrdinal(Tokens, token) >= 0;

    /// <summary>DOM §7.1 toggle: removes a present token unless
    /// <paramref name="force"/> is true, adds an absent one unless it is false,
    /// and returns whether the token is now present. Writes the attribute only
    /// when the token set changes.</summary>
    public bool Toggle(string token, bool? force)
    {
        ValidateWebToken(token);
        var tokens = Tokens;
        if (IndexOfOrdinal(tokens, token) >= 0)
        {
            if (force == true)
            {
                return true;
            }

            RunUpdateSteps(Without(tokens, [token]));
            return false;
        }

        if (force == false)
        {
            return false;
        }

        RunUpdateSteps(With(tokens, [token]));
        return true;
    }

    /// <summary>DOM §7.1 add: appends the absent tokens and always
    /// re-serializes the attribute, which normalizes its whitespace and
    /// duplicates.</summary>
    public void AddTokens(string[] tokens)
    {
        foreach (var token in tokens)
        {
            ValidateWebToken(token);
        }

        RunUpdateSteps(With(Tokens, tokens));
    }

    /// <summary>DOM §7.1 remove: drops the given tokens and always
    /// re-serializes the attribute.</summary>
    public void RemoveTokens(string[] tokens)
    {
        foreach (var token in tokens)
        {
            ValidateWebToken(token);
        }

        RunUpdateSteps(Without(Tokens, tokens));
    }

    public bool ReplaceTokens(string oldToken, string newToken)
    {
        ArgumentNullException.ThrowIfNull(oldToken);
        ArgumentNullException.ThrowIfNull(newToken);

        // An empty token in either argument outranks whitespace in the other.
        if (oldToken.Length == 0 || newToken.Length == 0)
        {
            throw DomException.Create("SyntaxError", "The token must not be empty.");
        }

        ValidateWebToken(oldToken);
        ValidateWebToken(newToken);
        return Replace(oldToken, newToken);
    }

    public bool Contains(string token)
    {
        ValidateToken(token);
        return IndexOfOrdinal(Tokens, token) >= 0;
    }

    public void Add(string token)
    {
        ValidateToken(token);
        RunUpdateSteps(With(Tokens, [token]));
    }

    /// <summary>Removes <paramref name="token"/> and returns whether it was
    /// present.</summary>
    public bool Remove(string token)
    {
        ValidateToken(token);
        var tokens = Tokens;
        var present = IndexOfOrdinal(tokens, token) >= 0;
        RunUpdateSteps(Without(tokens, [token]));
        return present;
    }

    /// <summary>DOM §7.1 replace: swap <paramref name="oldToken"/> for
    /// <paramref name="newToken"/> in a single attribute write (one mutation),
    /// returning false without writing when oldToken is absent.</summary>
    public bool Replace(string oldToken, string newToken)
    {
        ValidateToken(oldToken);
        ValidateToken(newToken);
        var tokens = Tokens; // already an ordered set (deduplicated)
        var idx = IndexOfOrdinal(tokens, oldToken);
        if (idx < 0)
        {
            return false;
        }

        var updated = new TokenSnapshot(tokens.Count);
        updated.AddRange(tokens);
        var existing = IndexOfOrdinal(tokens, newToken);
        if (existing >= 0 && existing != idx)
        {
            // Only the replacement can create a duplicate. Keep the first position.
            updated.RemoveAt(Math.Max(existing, idx));
            idx = Math.Min(existing, idx);
        }

        updated[idx] = newToken;
        Write(updated);
        return true;
    }

    // A struct enumerator, so selector indexing can walk an element's classes
    // without allocating.
    public List<string>.Enumerator GetEnumerator() => Tokens.GetEnumerator();

    IEnumerator<string> IEnumerable<string>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // DOM §7.1 — a DOMTokenList exposes its attribute as an *ordered set*: the
    // whitespace-split tokens with duplicates removed (first occurrence wins),
    // so classList of class="a a b" has length 2. `value` still returns the raw
    // attribute; only the indexed/iterated token set is deduplicated.
    private TokenSnapshot Tokens
    {
        get
        {
            var raw = Value;
            var cached = _cachedTokens;
            if (cached is not null && string.Equals(raw, cached.Raw, StringComparison.Ordinal))
            {
                return cached;
            }

            return _cachedTokens = ParseTokens(raw);
        }
    }

    private static TokenSnapshot ParseTokens(string raw)
    {
        if (raw.Length == 0)
        {
            return EmptyTokens;
        }

        var text = raw.AsSpan();
        if (!text.ContainsAny(AsciiWhitespace))
        {
            var single = new TokenSnapshot(1) { Raw = raw };
            single.Add(raw);
            return single;
        }

        var tokens = new TokenSnapshot(0) { Raw = raw };
        HashSet<string>? index = null;
        foreach (var range in text.SplitAny(AsciiWhitespace))
        {
            var token = text[range];
            if (token.IsEmpty)
            {
                continue;
            }

            if (index is null)
            {
                if (ContainsToken(tokens, token))
                {
                    continue;
                }

                // Avoid sizing a list for whitespace and repeated tokens.
                if (tokens.Count == 4)
                {
                    tokens.EnsureCapacity(Math.Min(64, text.Count(' ') + 1));
                }
                else if (tokens.Count == 48)
                {
                    // Index long lists once instead of scanning for each token.
                    index = s_tokenIndex ?? new HashSet<string>(StringComparer.Ordinal);
                    s_tokenIndex = null;
                    index.UnionWith(tokens);
                }
            }
            else if (index.GetAlternateLookup<ReadOnlySpan<char>>().Contains(token))
            {
                continue;
            }

            var value = token.ToString();
            index?.Add(value);
            tokens.Add(value);
        }

        if (index is { Capacity: <= 2048 })
        {
            index.Clear();
            s_tokenIndex = index;
        }

        return tokens;
    }

    private static bool ContainsToken(List<string> tokens, ReadOnlySpan<char> token)
    {
        foreach (var candidate in tokens)
        {
            if (token.SequenceEqual(candidate))
            {
                return true;
            }
        }
        return false;
    }

    private static TokenSnapshot With(List<string> tokens, ReadOnlySpan<string> added)
    {
        var updated = new TokenSnapshot(tokens.Count + added.Length);
        updated.AddRange(tokens);
        foreach (var token in added)
        {
            if (IndexOfOrdinal(updated, token) < 0)
            {
                updated.Add(token);
            }
        }

        return updated;
    }

    private static TokenSnapshot Without(List<string> tokens, ReadOnlySpan<string> removed)
    {
        var updated = new TokenSnapshot(tokens.Count);
        foreach (var token in tokens)
        {
            if (!removed.Contains(token))
            {
                updated.Add(token);
            }
        }

        return updated;
    }

    /// <summary>DOM §7.1 update steps: an absent attribute stays absent while
    /// the token set is empty; otherwise the set is serialized into it.</summary>
    private void RunUpdateSteps(TokenSnapshot tokens)
    {
        if (tokens.Count == 0 && !_element.HasAttribute(_attributeName))
        {
            return;
        }

        Write(tokens);
    }

    /// <summary>Serializes <paramref name="tokens"/> into the attribute and
    /// caches the pair. <paramref name="tokens"/> must be a fresh, deduplicated
    /// list (never the cached one) because the cached list must stay immutable.
    /// If a hook rewrites the attribute, the raw-string key simply
    /// stops matching and the next access reparses.</summary>
    private void Write(TokenSnapshot tokens)
    {
        var raw = string.Join(' ', CollectionsMarshal.AsSpan(tokens));
        Value = raw;
        tokens.Raw = raw;
        _cachedTokens = tokens;
    }

    private static int IndexOfOrdinal(List<string> tokens, string token)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            if (string.Equals(tokens[i], token, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static void ValidateToken(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        foreach (var c in token)
        {
            if (char.IsWhiteSpace(c))
            {
                throw new ArgumentException("A DOM token cannot contain whitespace.", nameof(token));
            }
        }
    }

    private static void ValidateWebToken(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (token.Length == 0)
        {
            throw DomException.Create("SyntaxError", "The token must not be empty.");
        }
        if (token.AsSpan().ContainsAny(AsciiWhitespace))
        {
            throw DomException.Create("InvalidCharacterError", "The token contains HTML space characters.");
        }
    }
}
