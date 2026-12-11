// SPDX-License-Identifier: Apache-2.0
using Starling.RegExp;

namespace Starling.Js.Runtime.Regex;

/// <summary>
/// A bounded least-recently-used map from (source, flags) to a compiled matcher, so regex
/// literals and constructed RegExp objects with the same pattern share one matcher. Each
/// RegExp object still holds its own <c>lastIndex</c>.
/// </summary>
/// <remarks>
/// Every <see cref="JsRuntime"/> gets its own cache unless the host sets
/// <see cref="JsRuntime.RegexCache"/>. An entry keeps its matcher alive after the RegExp
/// objects that used it die, including scratch buffers the Pike VM grew during a match and
/// never shrinks, so the bound counts entries but not bytes. A pattern longer than 1,024
/// characters compiles without an entry. Compilation runs outside the lock: hits on other
/// entries do not wait for a slow compile, and two threads that miss the same key both compile
/// and the first insert wins. A compile that throws leaves no entry.
/// </remarks>
public sealed class RegexMatcherCache
{
    private readonly int _capacity;
    private readonly int _maxSourceLength;
    private readonly RegexBackendKind _kind;
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Source, RegexFlags Flags), LinkedListNode<Entry>> _entries;
    private readonly LinkedList<Entry> _recency = new();

    private readonly record struct Entry((string Source, RegexFlags Flags) Key, IRegexMatcher Matcher);

    /// <summary>Creates an empty cache that compiles with the process's regex backend.</summary>
    /// <param name="capacity">The most matchers the cache keeps. A page's regex literals
    /// all pass through it, so a cache shared across loads of one site needs room for
    /// that site's distinct literals to avoid compiling them again.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> is not positive.</exception>
    public RegexMatcherCache(int capacity)
        : this(capacity, maxSourceLength: 1024, RegexBackendSelector.Selected)
    {
    }

    internal RegexMatcherCache(int capacity, int maxSourceLength, RegexBackendKind kind)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
        _maxSourceLength = maxSourceLength;
        _kind = kind;
        _entries = new(capacity);
    }

    /// <summary>Returns the cached matcher for (<paramref name="source"/>, <paramref name="flags"/>),
    /// or compiles one. A source longer than the limit always compiles a new matcher.</summary>
    /// <exception cref="RegexSyntaxException">The pattern is invalid.</exception>
    internal IRegexMatcher GetOrCompile(string source, RegexFlags flags)
    {
        if (source.Length > _maxSourceLength)
        {
            return RegexBackendSelector.Compile(source, flags, _kind);
        }

        var key = (source, flags);
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var hit))
            {
                MarkUsed(hit);
                return hit.Value.Matcher;
            }
        }

        var compiled = RegexBackendSelector.Compile(source, flags, _kind);
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var raced))
            {
                MarkUsed(raced);
                return raced.Value.Matcher;
            }

            if (_entries.Count < _capacity)
            {
                _entries.Add(key, _recency.AddFirst(new Entry(key, compiled)));
                return compiled;
            }

            var oldest = _recency.Last!;
            _recency.RemoveLast();
            _entries.Remove(oldest.Value.Key);
            oldest.Value = new Entry(key, compiled);
            _recency.AddFirst(oldest);
            _entries.Add(key, oldest);
            return compiled;
        }
    }

    private void MarkUsed(LinkedListNode<Entry> node)
    {
        if (!ReferenceEquals(node, _recency.First))
        {
            _recency.Remove(node);
            _recency.AddFirst(node);
        }
    }
}
