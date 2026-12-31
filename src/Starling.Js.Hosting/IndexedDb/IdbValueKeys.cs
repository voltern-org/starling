// SPDX-License-Identifier: Apache-2.0
using System.Globalization;

namespace Starling.Js.Hosting.IndexedDb;

/// <summary>Key conversions on stored values (IndexedDB §7.3 and §7.4).
/// Stored values are structured clones, so no conversion runs script.</summary>
internal static class IdbValueKeys
{
    /// <summary>"Convert a value to a key". Null means the value is not a valid key.</summary>
    public static IdbKey? ToKey(SerializedValue value) => ToKey(value, seen: null, depth: 0);

    private static IdbKey? ToKey(SerializedValue value, HashSet<SerializedValue>? seen, int depth)
    {
        switch (value)
        {
            case SerializedValue.Number n:
                return double.IsNaN(n.Value) ? null : new IdbKey.Number(n.Value);
            case SerializedValue.Date d:
                return double.IsNaN(d.Milliseconds) ? null : new IdbKey.Date(d.Milliseconds);
            case SerializedValue.Text t:
                return new IdbKey.Text(t.Value);
            case SerializedValue.Buffer b:
                return new IdbKey.Binary(b.Bytes);
            case SerializedValue.TypedArray { IsOutOfBounds: false } a:
                return new IdbKey.Binary(a.Backing.Bytes.AsSpan(a.ByteOffset, a.Length * ElementWidth(a.Type)));
            case SerializedValue.DataView { IsOutOfBounds: false } v:
                return new IdbKey.Binary(v.Backing.Bytes.AsSpan(v.ByteOffset, v.ByteLength));
            case SerializedValue.Array array:
                if (depth == IdbKey.MaxArrayDepth || array.Length > array.Properties.Count)
                {
                    return null;
                }
                seen ??= new HashSet<SerializedValue>(ReferenceEqualityComparer.Instance);
                if (!seen.Add(array))
                {
                    return null;
                }

                var keys = new IdbKey[array.Length];
                for (uint i = 0; i < array.Length; i++)
                {
                    if (ElementAt(array, i) is not { } entry || ToKey(entry, seen, depth + 1) is not { } key)
                    {
                        return null;
                    }

                    keys[i] = key;
                }

                return IdbKey.Array.FromOwned(keys);
            default:
                return null;
        }
    }

    private static SerializedValue? ElementAt(SerializedValue.Array array, uint index)
    {
        Span<char> digits = stackalloc char[10];
        index.TryFormat(digits, out int length, provider: CultureInfo.InvariantCulture);
        var properties = array.Properties.GetAlternateLookup<ReadOnlySpan<char>>();
        return properties.TryGetValue(digits[..length], out var entry) ? entry : null;
    }

    /// <summary>"Convert a value to a multiEntry key": the members of a top-level
    /// array that are valid keys, without duplicates.</summary>
    public static IdbKey? ToMultiEntryKey(SerializedValue value)
    {
        if (value is not SerializedValue.Array array)
        {
            return ToKey(value);
        }

        var keys = new List<IdbKey>();
        var unique = new HashSet<IdbKey>();
        HashSet<SerializedValue>? seen = null;
        if (array.Length > 4L * array.Properties.Count)
        {
            // A sparse array can have billions of holes. Visit only the
            // canonical indices in numeric order.
            var entries = new List<(uint Index, SerializedValue Value)>();
            foreach (var (name, entry) in array.Properties)
            {
                if (name.Length is > 0 and <= 10 && (name.Length == 1 || name[0] != '0')
                    && !name.AsSpan().ContainsAnyExceptInRange('0', '9')
                    && uint.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out uint index)
                    && index < array.Length)
                {
                    entries.Add((index, entry));
                }
            }

            entries.Sort(static (a, b) => a.Index.CompareTo(b.Index));
            foreach (var (_, entry) in entries)
            {
                Add(entry);
            }
        }
        else
        {
            for (uint i = 0; i < array.Length; i++)
            {
                if (ElementAt(array, i) is { } entry)
                {
                    Add(entry);
                }
            }
        }

        return new IdbKey.Array(keys);

        void Add(SerializedValue entry)
        {
            // Each top-level key has its own cycle check. Primitive keys
            // never recurse into the enclosing array.
            if (entry is SerializedValue.Array)
            {
                seen ??= new HashSet<SerializedValue>(ReferenceEqualityComparer.Instance);
                seen.Clear();
                seen.Add(array);
            }

            if (ToKey(entry, seen, depth: 1) is { } key && unique.Add(key))
            {
                keys.Add(key);
            }
        }
    }

    /// <summary>"Convert a key to a value", as a stored value.</summary>
    public static SerializedValue ToValue(IdbKey key)
    {
        switch (key)
        {
            case IdbKey.Number n:
                return new SerializedValue.Number(n.Value);
            case IdbKey.Date d:
                return new SerializedValue.Date(d.Milliseconds);
            case IdbKey.Text t:
                return new SerializedValue.Text(t.Value);
            case IdbKey.Binary b:
                return new SerializedValue.Buffer(b.Bytes.ToArray());
            default:
                var subkeys = ((IdbKey.Array)key).Subkeys;
                var array = new SerializedValue.Array((uint)subkeys.Count);
                for (var i = 0; i < subkeys.Count; i++)
                {
                    array.Properties.Add(i.ToString(CultureInfo.InvariantCulture), ToValue(subkeys[i]));
                }

                return array;
        }
    }

    private static int ElementWidth(SerializedValue.ElementType type) => type switch
    {
        SerializedValue.ElementType.Int8 or SerializedValue.ElementType.Uint8 or SerializedValue.ElementType.Uint8Clamped => 1,
        SerializedValue.ElementType.Int16 or SerializedValue.ElementType.Uint16 or SerializedValue.ElementType.Float16 => 2,
        SerializedValue.ElementType.Int32 or SerializedValue.ElementType.Uint32 or SerializedValue.ElementType.Float32 => 4,
        _ => 8,
    };
}
