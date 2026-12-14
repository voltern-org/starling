// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Hosting.IndexedDb;

/// <summary>An Indexed Database key (IndexedDB §2.4). Keys sort by type first:
/// number, date, string, binary, then array.</summary>
public abstract class IdbKey : IComparable<IdbKey>, IEquatable<IdbKey>
{
    private IdbKey() { }

    /// <summary>The deepest nesting of array keys that conversion accepts. A
    /// deeper array is an invalid key, so comparing and converting keys never
    /// recurses further than this.</summary>
    public const int MaxArrayDepth = 1000;

    private int TypeRank => this switch
    {
        Number => 0,
        Date => 1,
        Text => 2,
        Binary => 3,
        _ => 4,
    };

    /// <summary>A number key. NaN is not a key.</summary>
    public sealed class Number : IdbKey
    {
        public Number(double value)
        {
            if (double.IsNaN(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), "NaN is not a key.");
            }

            Value = value;
        }

        public double Value { get; }
    }

    /// <summary>A date key in milliseconds since the epoch. NaN is not a key.</summary>
    public sealed class Date : IdbKey
    {
        public Date(double milliseconds)
        {
            if (double.IsNaN(milliseconds))
            {
                throw new ArgumentOutOfRangeException(nameof(milliseconds), "An invalid date is not a key.");
            }

            Milliseconds = milliseconds;
        }

        public double Milliseconds { get; }
    }

    public sealed class Text(string value) : IdbKey
    {
        public string Value { get; } = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>A binary key. The bytes are copied and never change.</summary>
    public sealed class Binary(ReadOnlySpan<byte> bytes) : IdbKey
    {
        private readonly byte[] _bytes = bytes.ToArray();

        public ReadOnlySpan<byte> Bytes => _bytes;
    }

    public sealed class Array : IdbKey
    {
        public Array(IReadOnlyList<IdbKey> subkeys) : this(subkeys.ToArray()) { }

        private Array(IdbKey[] subkeys) => Subkeys = subkeys;

        internal static Array FromOwned(IdbKey[] subkeys) => new(subkeys);

        public IReadOnlyList<IdbKey> Subkeys { get; }
    }

    /// <summary>IndexedDB §2.4 "compare two keys".</summary>
    public int CompareTo(IdbKey? other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var rank = TypeRank.CompareTo(other.TypeRank);
        if (rank != 0)
        {
            return rank;
        }

        switch (this)
        {
            case Number a:
                return CompareNumbers(a.Value, ((Number)other).Value);
            case Date a:
                return CompareNumbers(a.Milliseconds, ((Date)other).Milliseconds);
            case Text a:
                return Math.Sign(string.CompareOrdinal(a.Value, ((Text)other).Value));
            case Binary a:
                return Math.Sign(a.Bytes.SequenceCompareTo(((Binary)other).Bytes));
            default:
                var left = ((Array)this).Subkeys;
                var right = ((Array)other).Subkeys;
                var length = Math.Min(left.Count, right.Count);
                for (var i = 0; i < length; i++)
                {
                    var c = left[i].CompareTo(right[i]);
                    if (c != 0)
                    {
                        return c;
                    }
                }

                return left.Count.CompareTo(right.Count);
        }
    }

    // -0 and +0 are equal keys.
    private static int CompareNumbers(double a, double b) => a > b ? 1 : a < b ? -1 : 0;

    public bool Equals(IdbKey? other) => other is not null && CompareTo(other) == 0;

    public override bool Equals(object? obj) => obj is IdbKey key && Equals(key);

    public override int GetHashCode() => this switch
    {
        Number n => HashCode.Combine(0, n.Value == 0 ? 0d : n.Value),
        Date d => HashCode.Combine(1, d.Milliseconds == 0 ? 0d : d.Milliseconds),
        Text t => HashCode.Combine(2, t.Value),
        Binary b => HashCode.Combine(3, b.Bytes.Length),
        _ => HashCode.Combine(4, ((Array)this).Subkeys.Count),
    };
}
