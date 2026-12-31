// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Starling.Css.Parser;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;
using Starling.Dom;

namespace Starling.Css.Values;

// CSS Values 5 §9. The cache stores a fraction. Different intervals and
// random-item() lists can refer to the same fraction.
internal static class CssRandom
{
    internal readonly record struct Position(string Property, int Index, bool Early)
    {
        internal string PropertyName(bool indexed)
        {
            var prefix = Early ? "ua-early-" : "ua-";
            return indexed ? FormattableString.Invariant($"{prefix}{Property}-{Index}") : prefix + Property;
        }
    }

    internal struct Sequence(string property, bool early)
    {
        private int _index;
        public Position Next() => new(property, ++_index, early);
    }

    private sealed class DocumentCache
    {
        internal readonly ConcurrentDictionary<Key, double> Shared = new();
        internal readonly ConditionalWeakTable<Element, ConcurrentDictionary<Key, double>> Local = new();
    }

    private static readonly ConditionalWeakTable<Node, DocumentCache> Documents = new();

    internal readonly record struct Key(string? Name, string? Property, bool ElementScoped)
    {
        internal double Fraction(Element? element)
        {
            if (element is null)
            {
                // Grammar checks on a representative computed value have
                // no target. They must not modify a document's cache.
                return 0.5;
            }
            var document = Documents.GetValue((Node?)element.OwnerDocument ?? element, static _ => new());
            var fractions = ElementScoped ? document.Local.GetValue(element, static _ => new()) : document.Shared;
            return fractions.GetOrAdd(this, static _ => Random.Shared.NextDouble());
        }

        internal void AppendTo(StringBuilder text)
        {
            if (Name is not null)
            {
                text.Append(SelectorSerializer.SerializeIdent(Name));
            }
            if (ElementScoped)
            {
                if (Name is not null)
                {
                    text.Append(' ');
                }
                text.Append("element-scoped");
            }
            if (Property is not null)
            {
                if (Name is not null || ElementScoped)
                {
                    text.Append(' ');
                }
                text.Append(SelectorSerializer.SerializeIdent(Property));
            }
        }
    }

    internal static Key Automatic(Position position) => new(null, position.PropertyName(indexed: true), true);

    internal static bool TryReadKey(ComponentValues values, Position position, out Key key, out CssComponentValue? fraction)
    {
        key = default;
        fraction = null;
        string? name = null, property = null;
        Span<byte> kinds = stackalloc byte[3];
        var count = 0;
        for (var i = 0; i < values.Length; i++)
        {
            var component = values[i];
            if (component is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }
            if (count == kinds.Length)
            {
                return false;
            }
            if (component is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var word } })
            {
                if (word.StartsWith("--", StringComparison.Ordinal))
                {
                    name = word;
                    kinds[count++] = (byte)'n';
                }
                else if (word.StartsWith("ua-", StringComparison.Ordinal))
                {
                    property = word;
                    kinds[count++] = (byte)'u';
                }
                else
                {
                    kinds[count++] = word.ToLowerInvariant() switch
                    {
                        "auto" => (byte)'a',
                        "element-scoped" => (byte)'e',
                        "property-scoped" => (byte)'p',
                        "property-index-scoped" => (byte)'i',
                        "fixed" => (byte)'f',
                        _ => 0,
                    };
                }
            }
            else if (component is CssTokenValue { Token: { Type: CssTokenType.Number, Number: >= 0 and <= 1 } }
                || component is CssFunction math && CssValueParser.IsMathFunction(math.Name.ToLowerInvariant()))
            {
                fraction = component;
                kinds[count++] = (byte)'v';
            }
            else
            {
                return false;
            }
        }

        var flags = KeyForm(kinds[..count]);
        if (flags <= 0)
        {
            return false;
        }
        if ((flags & 12) != 0)
        {
            property = position.PropertyName(indexed: (flags & 8) != 0);
        }
        key = new(name, property, (flags & 2) != 0);
        return true;
    }

    private static int KeyForm(ReadOnlySpan<byte> kinds)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.CssRandomKey(kinds) is { } native)
        {
            return native;
        }
#endif
        if (kinds.SequenceEqual("a"u8))
        {
            return 10;
        }
        if (kinds.SequenceEqual("fv"u8))
        {
            return 32;
        }

        var flags = 0;
        foreach (var kind in kinds)
        {
            var flag = kind switch
            {
                (byte)'n' => 1,
                (byte)'e' => 2,
                (byte)'p' => 4,
                (byte)'i' => 8,
                (byte)'u' => 16,
                _ => 0,
            };
            if (flag == 0 || (flags & (flag >= 4 ? 28 : flag)) != 0)
            {
                return -1;
            }
            flags |= flag;
        }
        return flags;
    }

    internal static double Sample(double fraction, double min, double max, double step = 0)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.CssMath(20, [fraction, min, max, step]) is { } native)
        {
            return native;
        }
#endif
        if (double.IsNaN(fraction) || double.IsNaN(min) || double.IsNaN(max) || double.IsNaN(step))
        {
            return double.NaN;
        }
        if (double.IsInfinity(min) || min >= max)
        {
            return min;
        }
        var width = max - min;
        if (double.IsInfinity(width))
        {
            return double.NaN;
        }
        if (double.IsInfinity(step))
        {
            return min;
        }
        fraction = Math.Clamp(fraction, 0, Math.BitDecrement(1d));
        if (step <= 0 || !double.IsFinite(width / step))
        {
            return min + fraction * width;
        }
        var epsilon = Math.Max(double.Epsilon, step / 1000);
        var last = Math.Floor(width / step);
        if (Math.Abs(min + last * step - max) > epsilon && Math.Abs(min + (last + 1) * step - max) <= epsilon)
        {
            last++;
        }
        var index = Math.Min(last, Math.Floor(fraction * (last + 1)));
        var value = min + index * step;
        return index == last && Math.Abs(value - max) <= epsilon ? max : value;
    }
}
