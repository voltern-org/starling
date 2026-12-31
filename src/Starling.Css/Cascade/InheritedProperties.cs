// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Css.Cascade;

/// <summary>
/// The properties whose computed values an element took from its parent,
/// by inheritance or the <c>inherit</c> keyword (CSS Cascade 5 §7.2). A frame
/// that animates the parent passes the parent's frame values on to them.
/// </summary>
internal sealed class InheritedProperties
{
    private static readonly int Words = (PropertyRegistry.All.Count + 63) / 64;

    private readonly ulong[] _bits;

    private InheritedProperties(ulong[] bits) => _bits = bits;

    /// <summary>Marks <paramref name="property"/> in <paramref name="bits"/>, allocating them on first use.</summary>
    public static void Add(ref ulong[]? bits, PropertyId property)
        => (bits ??= new ulong[Words])[(int)property >> 6] |= 1UL << ((int)property & 63);

    public static InheritedProperties? Of(ulong[]? bits) => bits is null ? null : new InheritedProperties(bits);

    public bool Contains(PropertyId property) => (_bits[(int)property >> 6] & (1UL << ((int)property & 63))) != 0;

    /// <summary>These properties without <paramref name="overridden"/>, whose values now come from elsewhere; null when none remain.</summary>
    public InheritedProperties? Without(IReadOnlyDictionary<PropertyId, CssValue> overridden)
    {
        ulong[]? bits = null;
        foreach (var property in overridden.Keys)
        {
            if (Contains(property))
            {
                bits ??= (ulong[])_bits.Clone();
                bits[(int)property >> 6] &= ~(1UL << ((int)property & 63));
            }
        }

        if (bits is null)
        {
            return this;
        }

        return Array.TrueForAll(bits, static word => word == 0) ? null : new InheritedProperties(bits);
    }

    /// <summary>
    /// Adds to <paramref name="overrides"/> the value <paramref name="parentFrame"/>
    /// gives each of these properties where it differs from <paramref name="style"/>'s.
    /// The font size and line height are left to the font, which resolves them
    /// with the values that depend on them.
    /// </summary>
    public void Follow(ComputedStyle style, ComputedStyle parentFrame, Dictionary<PropertyId, CssValue> overrides)
    {
        for (var word = 0; word < _bits.Length; word++)
        {
            var bits = _bits[word];
            while (bits != 0)
            {
                var property = (PropertyId)((word << 6) + System.Numerics.BitOperations.TrailingZeroCount(bits));
                bits &= bits - 1;
                if (property is PropertyId.FontSize or PropertyId.LineHeight)
                {
                    continue;
                }

                var value = parentFrame.Get(property);
                if (!ReferenceEquals(value, style.Get(property))
                    || !ReferenceEquals(style.NameScopes?.For(property), parentFrame.NameScopes?.For(property)))
                {
                    overrides[property] = value;
                }
            }
        }
    }
}
