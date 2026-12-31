// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Tokenizer;

namespace Starling.Css.Values;

public static partial class ColorParser
{
    internal static bool StartsWithFrom(IReadOnlyList<CssComponentValue> values)
    {
        int position = 0;
        return IsKeyword(Read(new ComponentValues(values), ref position), "from");
    }

    internal static bool TryParseRelative(string name, IReadOnlyList<CssComponentValue> values, out CssRelativeColor relative)
    {
        relative = null!;
        var input = new ComponentValues(values);
        int position = 0;
        if (!IsKeyword(Read(input, ref position), "from") || Read(input, ref position) is not { } token)
        {
            return false;
        }

        name = name switch { "rgba" => "rgb", "hsla" => "hsl", _ => name };
        if (!TryColorSpace(name, input, ref position, out var space, out var channels))
        {
            return false;
        }

        var args = new CssRelativeColor.Channel[4];
        try
        {
            var origin = CssValueParser.ParseComponentValue(token);
            if (!CssColorExpression.IsColor(origin))
            {
                return false;
            }

            for (int i = 0; i < channels.Length; i++)
            {
                if (!TryRelativeChannel(Read(input, ref position), channels, channels[i] == 'h', out args[i]))
                {
                    return false;
                }
            }

            var slash = Read(input, ref position);
            if (slash is not null || name == "alpha")
            {
                if (slash is not CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: '/' } }
                    || !TryRelativeChannel(Read(input, ref position), channels, hue: false, out args[3])
                    || Read(input, ref position) is not null)
                {
                    return false;
                }
            }
            relative = new CssRelativeColor(name, space, origin, token, args, HasAlpha: slash is not null);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryRelativeChannel(CssComponentValue? token, string names, bool hue, out CssRelativeColor.Channel channel)
    {
        channel = default;
        if (IsKeyword(token, "none"))
        {
            return true;
        }

        CalcNode? node = token switch
        {
            CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } } => CalcColorChannel.Get(name, names),
            CssTokenValue { Token: { Type: CssTokenType.Number, Number: var number } } => new CalcNumber(number),
            CssTokenValue { Token: { Type: CssTokenType.Percentage, Number: var percent } } => new CalcPercentage(percent),
            CssTokenValue { Token: { Type: CssTokenType.Dimension, Number: var value, Unit: var unit } } => Angle(value, unit),
            CssFunction function when CssValueParser.IsMathFunction(function.Name.ToLowerInvariant())
                => CalcEvaluator.ParseColorChannel(function, names),
            _ => null,
        };
        if (node is null || !ValidChannelCalculation(node, hue))
        {
            return false;
        }
        channel = new(node, token is CssFunction);
        return true;
    }
}

// A channel is a number, even when its source channel is normally an angle
// or a percentage. Its identifier is local to the enclosing color function.
internal sealed record CalcColorChannel(string Name, int Index) : CalcNode
{
    public override NumericType Type => NumericType.Number;

    internal static CalcColorChannel? Get(string name, string channels)
    {
        if (name.Equals("alpha", StringComparison.OrdinalIgnoreCase))
        {
            return new("alpha", 3);
        }
        if (name.Length == 1 && channels.IndexOf(char.ToLowerInvariant(name[0])) is int index and >= 0)
        {
            return new(name.ToLowerInvariant(), index);
        }
        return null;
    }
}
