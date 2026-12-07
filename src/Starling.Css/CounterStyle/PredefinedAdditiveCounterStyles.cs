// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.CounterStyle;

internal static class PredefinedAdditiveCounterStyles
{
    // CSS Counter Styles 3, Simple Numeric Counter Styles. Armenian
    // assigns one consecutive letter to each nonzero digit at each place.
    internal static readonly CounterStyleRule Armenian = ArmenianLetters("armenian", 'Ա');
    internal static readonly CounterStyleRule LowerArmenian = ArmenianLetters("lower-armenian", 'ա');

    internal static readonly CounterStyleRule Georgian = Define("georgian", 19999,
    [
        new(10000, "ჵ"),
        new(9000, "ჰ"), new(8000, "ჯ"), new(7000, "ჴ"), new(6000, "ხ"), new(5000, "ჭ"),
        new(4000, "წ"), new(3000, "ძ"), new(2000, "ც"), new(1000, "ჩ"),
        new(900, "შ"), new(800, "ყ"), new(700, "ღ"), new(600, "ქ"), new(500, "ფ"),
        new(400, "ჳ"), new(300, "ტ"), new(200, "ს"), new(100, "რ"),
        new(90, "ჟ"), new(80, "პ"), new(70, "ო"), new(60, "ჲ"), new(50, "ნ"),
        new(40, "მ"), new(30, "ლ"), new(20, "კ"), new(10, "ი"),
        new(9, "თ"), new(8, "ჱ"), new(7, "ზ"), new(6, "ვ"), new(5, "ე"),
        new(4, "დ"), new(3, "გ"), new(2, "ბ"), new(1, "ა"),
    ]);

    internal static readonly CounterStyleRule Hebrew = Define("hebrew", 10999,
    [
        new(10000, "י׳"), new(9000, "ט׳"), new(8000, "ח׳"), new(7000, "ז׳"), new(6000, "ו׳"),
        new(5000, "ה׳"), new(4000, "ד׳"), new(3000, "ג׳"), new(2000, "ב׳"), new(1000, "א׳"),
        new(400, "ת"), new(300, "ש"), new(200, "ר"), new(100, "ק"),
        new(90, "צ"), new(80, "פ"), new(70, "ע"), new(60, "ס"), new(50, "נ"),
        new(40, "מ"), new(30, "ל"), new(20, "כ"),
        // Combined symbols keep 15 and 16 in their traditional forms.
        new(19, "יט"), new(18, "יח"), new(17, "יז"), new(16, "טז"), new(15, "טו"),
        new(10, "י"), new(9, "ט"), new(8, "ח"), new(7, "ז"), new(6, "ו"), new(5, "ה"),
        new(4, "ד"), new(3, "ג"), new(2, "ב"), new(1, "א"),
    ]);

    private static CounterStyleRule ArmenianLetters(string name, char first)
    {
        var symbols = new AdditiveSymbol[36];
        var index = 0;
        for (var place = 1000; place > 0; place /= 10)
        {
            for (var digit = 9; digit > 0; digit--)
            {
                symbols[index] = new AdditiveSymbol(digit * place, ((char)(first + 35 - index)).ToString());
                index++;
            }
        }
        return Define(name, 9999, symbols);
    }

    private static CounterStyleRule Define(string name, int maximum, IReadOnlyList<AdditiveSymbol> symbols)
        => new()
        {
            Name = name,
            System = CounterSystem.Additive,
            AdditiveSymbols = symbols,
            HasExplicitRange = true,
            RangeLow = 1,
            RangeHigh = maximum,
        };
}
