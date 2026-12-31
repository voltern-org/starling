// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Tokenizer;

namespace Starling.Css.Values;

// CSS Images 4 §2.4. The regular property grammar checks each image,
// resolution and type() after the options have been put in canonical order.
internal static class ImageSetParser
{
    private static readonly CssTokenValue Space = new(new(CssTokenType.Whitespace, " "));
    private static readonly CssTokenValue Comma = new(new(CssTokenType.Comma));
    private static readonly CssTokenValue DefaultResolution = new(new(CssTokenType.Dimension, Number: 1, Unit: "x", IsInteger: true));

    internal static IReadOnlyList<CssComponentValue>? Normalize(IReadOnlyList<CssComponentValue> values)
    {
        CssComponentValue[]? result = null;
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is not CssFunction function)
            {
                continue;
            }

            var isSet = IsSet(function.Name);
            if (!isSet && !function.Name.Equals("cross-fade", StringComparison.OrdinalIgnoreCase)
                && !function.Name.Equals("symbols", StringComparison.OrdinalIgnoreCase)
                && !function.Name.Equals("counter", StringComparison.OrdinalIgnoreCase)
                && !function.Name.Equals("counters", StringComparison.OrdinalIgnoreCase)
                && !function.Name.Equals("image", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var normalized = isSet ? NormalizeOptions(function.Values) : Normalize(function.Values);
            if (normalized is null)
            {
                return null;
            }
            if (!ReferenceEquals(normalized, function.Values))
            {
                (result ??= [.. values])[i] = function with { Name = isSet ? "image-set" : function.Name, Values = normalized };
            }
        }
        return result ?? values;
    }

    private static bool IsSet(string name)
        => name.Equals("image-set", StringComparison.OrdinalIgnoreCase)
            || name.Equals("-webkit-image-set", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsSet(IReadOnlyList<CssComponentValue> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is CssFunction fn && (IsSet(fn.Name) || ContainsSet(fn.Values))
                || values[i] is CssSimpleBlock block && ContainsSet(block.Values))
            {
                return true;
            }
        }
        return false;
    }

    private static CssComponentValue[]? NormalizeOptions(IReadOnlyList<CssComponentValue> values)
    {
        Span<byte> kinds = values.Count <= 128 ? stackalloc byte[values.Count] : new byte[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            kinds[i] = values[i] switch
            {
                CssTokenValue { Token.Type: CssTokenType.Whitespace } => (byte)' ',
                CssTokenValue { Token.Type: CssTokenType.Comma } => (byte)',',
                CssTokenValue { Token.Type: CssTokenType.String or CssTokenType.Url } => (byte)'I',
                CssTokenValue { Token: { Type: CssTokenType.Dimension, Number: >= 0 } } => (byte)'R',
                CssFunction fn when fn.Name.Equals("type", StringComparison.OrdinalIgnoreCase) => (byte)'T',
                CssFunction fn when CssValueParser.IsMathFunction(fn.Name.ToLowerInvariant()) => (byte)'R',
                CssFunction fn when !IsSet(fn.Name) && !ContainsSet(fn.Values) => (byte)'I',
                _ => (byte)'?',
            };
        }

        var count = CountComponents(kinds);
        if (count < 1)
        {
            return null;
        }
        var result = new CssComponentValue[count];
        var at = 0;
        CssComponentValue resolution = DefaultResolution;
        CssComponentValue? type = null;
        for (var i = 0; i < values.Count; i++)
        {
            switch (kinds[i])
            {
                case (byte)'I':
                    result[at++] = values[i] is CssTokenValue { Token.Type: CssTokenType.String } text
                        ? text with { Token = new CssToken(CssTokenType.Url, text.Token.Value) } : values[i];
                    break;
                case (byte)'R':
                    resolution = values[i];
                    break;
                case (byte)'T':
                    type = ((CssFunction)values[i]) with { Name = "type" };
                    break;
                case (byte)',':
                    FinishOption();
                    result[at++] = Comma;
                    result[at++] = Space;
                    break;
            }
        }
        FinishOption();
        return result;

        void FinishOption()
        {
            result[at++] = Space;
            result[at++] = resolution;
            resolution = DefaultResolution;
            if (type is not null)
            {
                result[at++] = Space;
                result[at++] = type;
                type = null;
            }
        }
    }

    // Each option has an image, space and resolution. A type and a separator
    // each add two tokens. A malformed option invalidates the entire function.
    private static int CountComponents(ReadOnlySpan<byte> kinds)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.CssImageOption(kinds) is { } count)
        {
            return count;
        }
#endif
        var size = -2L;
        foreach (var range in kinds.Split((byte)','))
        {
            var option = kinds[range].Trim((byte)' ');
            if (option.IsEmpty || option[0] != 'I')
            {
                return -1;
            }
            size += 5;
            var descriptors = option[1..].TrimStart((byte)' ');
            if (!descriptors.IsEmpty)
            {
                var second = descriptors[1..].TrimStart((byte)' ');
                if (descriptors[0] == 'T' && (second.IsEmpty || second.SequenceEqual("R"u8))
                    || descriptors[0] == 'R' && second.SequenceEqual("T"u8))
                {
                    size += 2;
                }
                else if (descriptors[0] != 'R' || !second.IsEmpty)
                {
                    return -1;
                }
            }
        }
        return size > int.MaxValue ? -1 : (int)size;
    }
}
