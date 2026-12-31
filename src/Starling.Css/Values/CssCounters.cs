// SPDX-License-Identifier: Apache-2.0

namespace Starling.Css.Values;

/// <summary>One counter name with its integer from <c>counter-reset</c>, <c>counter-increment</c> or <c>counter-set</c>.</summary>
public readonly record struct CounterChange(string Name, int Value);

/// <summary>
/// CSS Lists 3 §4.1: the <c>[ &lt;counter-name&gt; &lt;integer&gt;? ]+ | none</c>
/// grammar shared by <c>counter-reset</c>, <c>counter-increment</c> and
/// <c>counter-set</c>.
/// </summary>
public static class CssCounters
{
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
            if (parts[i] is not CssKeyword { Name: var name } || !IsCounterName(name))
            {
                return false;
            }

            var amount = defaultValue;
            if (i + 1 < parts.Count && parts[i + 1] is CssNumber number)
            {
                if (number.Value != Math.Floor(number.Value) || Math.Abs(number.Value) > int.MaxValue)
                {
                    return false;
                }

                amount = (int)number.Value;
                i++;
            }

            result.Add(new CounterChange(name, amount));
        }

        changes = result;
        return result.Count > 0;
    }

    /// <summary>True when <paramref name="name"/> can name a counter: a
    /// <c>&lt;custom-ident&gt;</c> other than <c>none</c> and the CSS-wide keywords.</summary>
    public static bool IsCounterName(string name)
        => name.Length > 0
            && name is not "," and not "/"
            && !name.Equals("none", StringComparison.OrdinalIgnoreCase)
            && !Properties.PropertyRegistry.IsCssWideKeyword(name)
            && !name.Equals("default", StringComparison.OrdinalIgnoreCase)
            && !char.IsDigit(name[0])
            && !name.StartsWith('"');
}
