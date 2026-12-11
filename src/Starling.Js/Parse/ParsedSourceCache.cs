// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Ast;

namespace Starling.Js.Parse;

/// <summary>
/// Keeps the syntax trees of recently loaded scripts and modules within a
/// memory budget, so that loading the same source text again does not parse
/// it again.
/// </summary>
/// <remarks>
/// <para>The key is the partition, the source text, found by its hash and
/// confirmed by comparing the text, and the goal it is parsed under. A load
/// finds only the trees that loads through the same partition parsed, so a
/// hit cannot tell one partition that another parsed the same text. The
/// partitions of a cache share its memory budget. A syntax tree depends
/// on nothing else: it holds no source name, no realm object and no state of a
/// load. The parser is the only writer of a tree, so any number of realms and
/// threads may compile from one tree at once.</para>
/// <para>Only the tree is shared. Each load compiles its own bytecode, because
/// a <see cref="Bytecode.Chunk"/> holds inline caches and function templates
/// that belong to one realm.</para>
/// <para>The parser pre-parses each function body that is not expected to run
/// during the load: the tree keeps a record of the body, and the body is parsed
/// from the source at the function's first call. See
/// <see cref="JsParser.PreParseFunctions"/>.</para>
/// <para>An entry costs the bytes its parse allocated, less those of the
/// function bodies it did not keep, plus the source text. A function body
/// parsed again at a first call is kept in the tree and added to the entry's
/// cost, so a later load of the source parses it neither time; a body that
/// does not fit is parsed again at each load. When the trees held
/// pass the budget, the trees unused for longest leave first. A source that fails to parse is not kept. Threads that ask for a
/// source that is being parsed wait for that parse instead of starting their
/// own.</para>
/// </remarks>
public sealed class ParsedSourceCache
{
    /// <summary>The budget of <see cref="Shared"/> unless the host sets
    /// <see cref="BudgetBytes"/>.</summary>
    public const long DefaultBudgetBytes = 256L * 1024 * 1024;

    /// <summary>A shorter source parses about as fast as it is looked up.</summary>
    private const int MinCachedLength = 1024;

    internal enum Goal
    {
        Unset = 0,
        Script,
        Module,
    }

    /// <summary>The hash is computed once per lookup, so a multi-megabyte
    /// source is hashed once and compared in full only on a hash match.</summary>
    internal readonly struct Key(string partition, Goal goal, string source) : IEquatable<Key>
    {
        public string Partition { get; } = partition;

        public Goal Goal { get; } = goal;

        public string Source { get; } = source;

        private readonly int _hash = HashCode.Combine(
            string.GetHashCode(partition, StringComparison.Ordinal), goal, string.GetHashCode(source, StringComparison.Ordinal));

        public bool Equals(Key other) =>
            _hash == other._hash && Goal == other.Goal
            && string.Equals(Partition, other.Partition, StringComparison.Ordinal)
            && string.Equals(Source, other.Source, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is Key other && Equals(other);

        public override int GetHashCode() => _hash;
    }

    /// <summary>A tree being parsed, or a parsed tree in the use list.</summary>
    internal sealed class Entry(Key key)
    {
        public Key Key { get; } = key;

        /// <summary>Completes with the tree, or with null when the parse
        /// failed and each waiter must parse for itself.</summary>
        public TaskCompletionSource<Program?> Parsed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Null while the parse runs and once the entry is evicted.</summary>
        public LinkedListNode<Entry>? Use { get; set; }

        public long Bytes { get; set; }
    }

    /// <summary>Charges the function bodies that a cached tree keeps after
    /// their first call to the entry that holds the tree.</summary>
    internal sealed class BodyBudget
    {
        private readonly Store _store;
        private readonly Entry _entry;

        internal BodyBudget(Store store, Entry entry)
        {
            _store = store;
            _entry = entry;
        }

        /// <summary>Add <paramref name="bytes"/> to the entry, evicting the
        /// trees unused for longest. False when the entry is no longer held or
        /// the bytes do not fit; nothing is charged then.</summary>
        public bool TryCharge(long bytes) => _store.TryGrow(_entry, bytes);

        /// <summary>Take back bytes that <see cref="TryCharge"/> charged.</summary>
        public void Refund(long bytes) => _store.Shrink(_entry, bytes);
    }

    /// <summary>The entries and the budget that a cache and its partitions share.</summary>
    internal sealed class Store(long budgetBytes)
    {
        public readonly Lock Gate = new();
        public readonly Dictionary<Key, Entry> Entries = [];

        /// <summary>Parsed entries, most recently used first.</summary>
        public readonly LinkedList<Entry> ByUse = new();

        public long HeldBytes;
        public long BudgetBytes = budgetBytes;

        /// <summary>Drops the trees unused for longest until
        /// <paramref name="incoming"/> more bytes fit. Call it holding the gate.</summary>
        public void EvictUntilFits(long incoming)
        {
            while (HeldBytes + incoming > BudgetBytes && ByUse.Last is { } oldest)
            {
                ByUse.RemoveLast();
                Entries.Remove(oldest.Value.Key);
                HeldBytes -= oldest.Value.Bytes;
                oldest.Value.Use = null;
            }
        }

        public bool TryGrow(Entry entry, long bytes)
        {
            lock (Gate)
            {
                // The entry is moved to the front first, so making room evicts
                // only other entries.
                if (entry.Use is not { } use || entry.Bytes + bytes > BudgetBytes)
                {
                    return false;
                }

                ByUse.Remove(use);
                ByUse.AddFirst(use);
                EvictUntilFits(bytes);

                entry.Bytes += bytes;
                HeldBytes += bytes;
                return true;
            }
        }

        public void Shrink(Entry entry, long bytes)
        {
            lock (Gate)
            {
                if (entry.Use is not null)
                {
                    entry.Bytes -= bytes;
                    HeldBytes -= bytes;
                }
            }
        }
    }

    private readonly Store _store;
    private readonly string _partition;

    /// <summary>The cache of the process. Hosts parse through its
    /// <see cref="Partition(string)"/> partitions, so that loads in different
    /// partitions share no tree.</summary>
    public static ParsedSourceCache Shared { get; } = new(DefaultBudgetBytes);

    /// <summary>Creates an empty cache.</summary>
    /// <param name="budgetBytes">The most bytes of trees and source text the
    /// cache and its partitions hold at once. A source whose entry alone
    /// passes the budget is parsed and not kept.</param>
    public ParsedSourceCache(long budgetBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budgetBytes);
        _store = new Store(budgetBytes);
        _partition = "";
    }

    private ParsedSourceCache(Store store, string partition)
    {
        _store = store;
        _partition = partition;
    }

    /// <summary>The partition of this cache's entries named
    /// <paramref name="key"/>. Every call with the same key, on this cache or
    /// on any of its partitions, returns a view of the same trees. A load
    /// through one partition never finds a tree that another partition parsed.
    /// All partitions share <see cref="BudgetBytes"/>.</summary>
    public ParsedSourceCache Partition(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new ParsedSourceCache(_store, key);
    }

    /// <summary>A partition of this cache's entries that no other call
    /// returns, for a host that has no key to share trees under.</summary>
    public ParsedSourceCache NewPartition() =>
        new(_store, "\0" + Interlocked.Increment(ref s_lastNewPartition).ToString(System.Globalization.CultureInfo.InvariantCulture));

    // A host's Partition(string) keys must not be a NUL followed only by
    // digits, the form these keys take.
    private static long s_lastNewPartition;

    /// <summary>The most bytes of trees and source text that the cache and
    /// all its partitions hold. Lowering it drops the trees unused for longest
    /// until the rest fit.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long BudgetBytes
    {
        get => Volatile.Read(ref _store.BudgetBytes);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            lock (_store.Gate)
            {
                _store.BudgetBytes = value;
                _store.EvictUntilFits(0);
            }
        }
    }

    /// <summary>The bytes of trees and source text that the cache and all its
    /// partitions hold now. Never more than <see cref="BudgetBytes"/>.</summary>
    public long HeldBytes
    {
        get
        {
            lock (_store.Gate)
            {
                return _store.HeldBytes;
            }
        }
    }

    /// <summary>The syntax tree of <paramref name="source"/> as a classic
    /// script. Callers must not change the tree.</summary>
    /// <exception cref="JsParseException">The source is not a valid script.</exception>
    public Program ParseScript(string source) => Parse(Goal.Script, source);

    /// <summary>The syntax tree of <paramref name="source"/> as a module.
    /// Callers must not change the tree.</summary>
    /// <exception cref="JsParseException">The source is not a valid module.</exception>
    public Program ParseModule(string source) => Parse(Goal.Module, source);

    private Program Parse(Goal goal, string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Length < MinCachedLength || SourceBytes(source) > BudgetBytes)
        {
            return ParseNow(goal, source, budget: null).Program;
        }

        var key = new Key(_partition, goal, source);
        Entry? inFlight;
        Entry? started = null;
        lock (_store.Gate)
        {
            if (_store.Entries.TryGetValue(key, out inFlight))
            {
                if (inFlight.Use is { } use)
                {
                    _store.ByUse.Remove(use);
                    _store.ByUse.AddFirst(use);
                    return inFlight.Parsed.Task.Result!;
                }
            }
            else
            {
                started = new Entry(key);
                _store.Entries.Add(key, started);
            }
        }

        if (started is not null)
        {
            return ParseAndKeep(started);
        }

        // Another thread is parsing this source. A failure there may come from
        // that thread's stack depth, so this thread parses for itself.
        return inFlight!.Parsed.Task.GetAwaiter().GetResult() ?? ParseNow(goal, source, budget: null).Program;
    }

    private Program ParseAndKeep(Entry entry)
    {
        Program program;
        long allocated;
        try
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            (program, var discarded) = ParseNow(entry.Key.Goal, entry.Key.Source, new BodyBudget(_store, entry));
            allocated = GC.GetAllocatedBytesForCurrentThread() - before - discarded;
        }
        catch
        {
            lock (_store.Gate)
            {
                _store.Entries.Remove(entry.Key);
            }

            entry.Parsed.SetResult(null);
            throw;
        }

        lock (_store.Gate)
        {
            entry.Bytes = allocated + SourceBytes(entry.Key.Source);
            if (entry.Bytes > _store.BudgetBytes)
            {
                _store.Entries.Remove(entry.Key);
            }
            else
            {
                _store.EvictUntilFits(entry.Bytes);
                entry.Use = _store.ByUse.AddFirst(entry);
                _store.HeldBytes += entry.Bytes;
            }
        }

        entry.Parsed.SetResult(program);
        return program;
    }

    private static long SourceBytes(string source) => (long)source.Length * sizeof(char);

    /// <summary>The tree, and the bytes the parse allocated for function
    /// bodies it did not keep.</summary>
    private static (Program Program, long DiscardedBytes) ParseNow(Goal goal, string source, BodyBudget? budget)
    {
        // A short source is parsed again at every load, so a pre-parse would
        // make each load parse its called functions twice.
        var parser = new JsParser(source) { PreParseFunctions = source.Length >= MinCachedLength, BodyBudget = budget };
        var program = goal switch
        {
            Goal.Script => parser.ParseProgram(),
            Goal.Module => parser.ParseModule(),
            _ => throw new InvalidOperationException("The source has no goal."),
        };
        return (program, parser.DiscardedBytes);
    }
}
