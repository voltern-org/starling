// SPDX-License-Identifier: Apache-2.0

namespace Starling.Css.Values;

/// <summary>One counter name with its integer from <c>counter-reset</c>, <c>counter-increment</c> or <c>counter-set</c>.</summary>
public readonly record struct CounterChange(string Name, int Value)
{
    public bool IsReversed { get; init; }
    public bool AutomaticStart { get; init; }
}

/// <summary>
/// CSS Lists 3 §4.1: the <c>[ &lt;counter-name&gt; &lt;integer&gt;? ]+ | none</c>
/// grammar shared by <c>counter-reset</c>, <c>counter-increment</c> and
/// <c>counter-set</c>.
/// </summary>
public static class CssCounters
{
    // All ordinary counter names serialize with an integer. A missing
    // integer on a reversed counter instead requests a layout-time start.
    internal static CssValue? Specified(IReadOnlyList<CssValue> parts, string property)
    {
        if (parts is [CssKeyword { Name: "none" } none])
        {
            return none;
        }
        var pairs = new List<CssValue>(parts.Count);
        for (var i = 0; i < parts.Count; i++)
        {
            var name = Name(parts[i], out var reversed);
            if (name is null || reversed && property != "counter-reset")
            {
                return null;
            }
            pairs.Add(parts[i]);
            if (i + 1 < parts.Count && parts[i + 1] is CssNumber number)
            {
                if (!double.IsInteger(number.Value))
                {
                    return null;
                }
                pairs.Add(AsInteger(number));
                i++;
            }
            else if (i + 1 < parts.Count && parts[i + 1] is CssCalc { Expression.Type: NumericType.Number } calculation)
            {
                pairs.Add(calculation);
                i++;
            }
            else if (!reversed)
            {
                pairs.Add(new CssNumber(property == "counter-increment" ? 1 : 0));
            }
        }
        return pairs.Count switch { 0 => null, 1 => pairs[0], _ => new CssValueList(pairs) };
    }

    internal static CssValue Computed(CssValue value)
    {
        if (value is not CssValueList list)
        {
            return value;
        }
        CssValue[]? changed = null;
        for (var i = 0; i < list.Values.Count; i++)
        {
            if (list.Values[i] is CssNumber number && AsInteger(number) is var integer && !ReferenceEquals(number, integer))
            {
                (changed ??= [.. list.Values])[i] = integer;
            }
        }
        return changed is null ? value : new CssValueList(changed);
    }

    private static CssNumber AsInteger(CssNumber number)
    {
        var value = Math.Clamp(number.Value, int.MinValue, int.MaxValue);
        var floor = Math.Floor(value);
        var rounded = value - floor < 0.5 ? floor : Math.Ceiling(value);
        return rounded == number.Value ? number : new CssNumber(rounded);
    }

    private static string? Name(CssValue part, out bool reversed)
    {
        reversed = part is CssFunctionValue { Name: "reversed" };
        var name = part switch
        {
            CssKeyword keyword => keyword.Ident,
            CssFunctionValue { Name: "reversed", Arguments: [CssKeyword keyword] } => keyword.Ident,
            _ => null,
        };
        return name is not null && IsCounterName(name) ? name : null;
    }

    /// <summary>
    /// Reads <paramref name="value"/> into its counter changes, giving a name
    /// without an integer <paramref name="defaultValue"/>. <c>none</c> reads as
    /// no changes. Returns false when the value does not match the grammar.
    /// </summary>
    public static bool TryParse(CssValue value, int defaultValue, out IReadOnlyList<CounterChange> changes)
    {
        changes = [];
        IReadOnlyList<CssValue> parts = value is CssValueList list ? list.Values : [value];
        if (parts is [CssKeyword { Name: var none }] && none.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var result = new List<CounterChange>();
        for (var i = 0; i < parts.Count; i++)
        {
            if (Name(parts[i], out var reversed) is not { } name)
            {
                return false;
            }

            var amount = defaultValue;
            var automatic = reversed;
            if (i + 1 < parts.Count && parts[i + 1] is CssNumber number)
            {
                if (number.Value != Math.Floor(number.Value) || number.Value < int.MinValue || number.Value > int.MaxValue)
                {
                    return false;
                }

                amount = (int)number.Value;
                automatic = false;
                i++;
            }

            result.Add(new CounterChange(name, amount) { IsReversed = reversed, AutomaticStart = automatic });
        }

        changes = result;
        return result.Count > 0;
    }

    /// <summary>True when <paramref name="name"/> can name a counter: a
    /// <c>&lt;custom-ident&gt;</c> other than <c>none</c> and the CSS-wide keywords.</summary>
    public static bool IsCounterName(string name)
        => name.Length > 0
            && !name.Equals("none", StringComparison.OrdinalIgnoreCase)
            && !Properties.PropertyRegistry.IsCssWideKeyword(name)
            && !name.Equals("default", StringComparison.OrdinalIgnoreCase);
}
