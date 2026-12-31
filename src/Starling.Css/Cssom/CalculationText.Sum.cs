// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Values;

namespace Starling.Css.Cssom;

internal static partial class CalculationText
{
    internal static string SpecifiedFontTerm(CssCalc calculation)
    {
        var text = new StringBuilder();
        AppendCalculation(text, calculation.Expression);
        return text.ToString();
    }

    // CSS Values 4 §10.13. Sort the entire sum, irrespective of the
    // parser's grouping. Negative numeric terms carry their own sign.
    private readonly record struct SumTerm(CalcNode Node, bool Negative)
    {
        public int Key => Order(Node) switch
        {
            0 => 0,
            1 => 1,
            2 => UnitKey(Unit),
            _ => int.MaxValue,
        };

        public string Unit => Node switch
        {
            CalcLength length => length.Unit.IsAbsolute() ? "px" : length.Unit.ToCssText(),
            CalcPercentage => "%",
            CalcAngle => "deg",
            CalcResolution => "dppx",
            CalcTime => "s",
            CalcFrequency => "hz",
            _ => "",
        };

        public double Value
        {
            get
            {
                var value = Node is CalcLength length && !length.Unit.IsAbsolute()
                    ? length.Value : CalcEvaluator.GetAbsoluteValue(Node);
                return Negative ? -value : value;
            }
        }

        // Canonical unit names use one to five ASCII letters. Right-pad
        // with zeros so a shorter prefix compares before its extensions.
        private static int UnitKey(string unit)
        {
            var key = 0;
            for (var i = 0; i < 5; i++)
            {
                key = key * 27 + (i < unit.Length ? unit[i] - 'a' + 1 : 0);
            }
            return key;
        }
    }

    private static void AppendSum(StringBuilder text, CalcBinary sum, bool nested)
    {
        if (nested)
        {
            text.Append('(');
        }

        if (!IsSum(sum.Left) && !IsSum(sum.Right))
        {
            var first = new SumTerm(sum.Left, false);
            var second = new SumTerm(sum.Right, sum.Op == CalcOperator.Subtract);
            if (first.Key > second.Key)
            {
                (first, second) = (second, first);
            }
            if (first.Key == second.Key && first.Key != int.MaxValue)
            {
                AppendLiteral(text, first.Value + second.Value, first.Unit);
            }
            else
            {
                AppendTerm(text, first, initial: true);
                AppendTerm(text, second, initial: false);
            }
        }
        else
        {
            var terms = new List<SumTerm>(4);
            Collect(sum, false, terms);
            var count = terms.Count;
            Span<int> keys = count <= 64 ? stackalloc int[count] : new int[count];
            Span<int> order = count <= 64 ? stackalloc int[count] : new int[count];
            for (var i = 0; i < count; i++)
            {
                keys[i] = terms[i].Key;
            }
            SortTerms(keys, order);

            for (var i = 0; i < count; i++)
            {
                var index = order[i];
                var term = terms[index];
                var key = keys[index];
                var first = i == 0;
                if (key == int.MaxValue)
                {
                    AppendTerm(text, term, first);
                    continue;
                }

                var value = term.Value;
                while (i + 1 < count && keys[order[i + 1]] == key)
                {
                    value += terms[order[++i]].Value;
                }
                AppendSummand(text, first, value, term.Unit);
            }
        }

        if (nested)
        {
            text.Append(')');
        }
    }

    private static bool IsSum(CalcNode node) => node is CalcBinary { Op: CalcOperator.Add or CalcOperator.Subtract } or CalcNegate;

    private static void Collect(CalcNode node, bool negative, List<SumTerm> terms)
    {
        switch (node)
        {
            case CalcBinary { Op: CalcOperator.Add or CalcOperator.Subtract } binary:
                Collect(binary.Left, negative, terms);
                Collect(binary.Right, negative ^ (binary.Op == CalcOperator.Subtract), terms);
                break;
            case CalcNegate negate:
                Collect(negate.Operand, !negative, terms);
                break;
            default:
                terms.Add(new SumTerm(node, negative));
                break;
        }
    }

    private static void AppendTerm(StringBuilder text, SumTerm term, bool initial)
    {
        if (term.Key != int.MaxValue)
        {
            AppendSummand(text, initial, term.Value, term.Unit);
            return;
        }
        if (!initial)
        {
            text.Append(term.Negative ? " - " : " + ");
        }
        else if (term.Negative)
        {
            text.Append("-1 * ");
        }
        Append(text, term.Node, nested: true);
    }

    private static void AppendSummand(StringBuilder text, bool initial, double value, string unit)
    {
        if (!initial)
        {
            text.Append(value < 0 ? " - " : " + ");
            value = Math.Abs(value);
        }
        AppendLiteral(text, value, unit);
    }

    private static void SortTerms(ReadOnlySpan<int> keys, Span<int> order)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryCalcOrder(keys, order))
        {
            return;
        }
#endif
        Span<long> indexed = keys.Length <= 64 ? stackalloc long[keys.Length] : new long[keys.Length];
        for (var i = 0; i < keys.Length; i++)
        {
            indexed[i] = ((long)keys[i] << 32) | (uint)i;
        }
        indexed.Sort();
        for (var i = 0; i < indexed.Length; i++)
        {
            order[i] = unchecked((int)indexed[i]);
        }
    }
}
