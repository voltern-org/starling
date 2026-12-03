// Ported from V8 src/date/dateparser.h, dateparser-inl.h and dateparser.cc
// (commit 5f752dc05462). Copyright 2011 the V8 project authors. All rights
// reserved. BSD-3-Clause; see THIRD_PARTY_NOTICES.md.
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

public static partial class DateCtor
{
    private const int NoValue = int.MaxValue;
    private const int MaxSignificantDigits = 9;
    private const long MaxOffsetSeconds = (1L << 30) - 1;

    private enum DateTokenKind
    {
        Unset = 0,
        Invalid,
        Unknown,
        WhiteSpace,
        Number,
        Symbol,
        EndOfInput,
        Keyword,
    }

    private enum DateKeyword
    {
        Unknown = 0,
        MonthName,
        TimeZoneName,
        TimeSeparator,
        AmPm,
    }

    private static readonly (string Prefix, DateKeyword Type, int Value)[] DateKeywords =
    {
        ("jan", DateKeyword.MonthName, 1), ("feb", DateKeyword.MonthName, 2), ("mar", DateKeyword.MonthName, 3),
        ("apr", DateKeyword.MonthName, 4), ("may", DateKeyword.MonthName, 5), ("jun", DateKeyword.MonthName, 6),
        ("jul", DateKeyword.MonthName, 7), ("aug", DateKeyword.MonthName, 8), ("sep", DateKeyword.MonthName, 9),
        ("oct", DateKeyword.MonthName, 10), ("nov", DateKeyword.MonthName, 11), ("dec", DateKeyword.MonthName, 12),
        ("am", DateKeyword.AmPm, 0), ("pm", DateKeyword.AmPm, 12),
        ("ut", DateKeyword.TimeZoneName, 0), ("utc", DateKeyword.TimeZoneName, 0), ("z", DateKeyword.TimeZoneName, 0),
        ("gmt", DateKeyword.TimeZoneName, 0), ("cdt", DateKeyword.TimeZoneName, -5), ("cst", DateKeyword.TimeZoneName, -6),
        ("edt", DateKeyword.TimeZoneName, -4), ("est", DateKeyword.TimeZoneName, -5), ("mdt", DateKeyword.TimeZoneName, -6),
        ("mst", DateKeyword.TimeZoneName, -7), ("pdt", DateKeyword.TimeZoneName, -7), ("pst", DateKeyword.TimeZoneName, -8),
        ("t", DateKeyword.TimeSeparator, 0),
    };

    private static bool Between(int x, int lo, int hi) => (uint)(x - lo) <= (uint)(hi - lo);

    private static bool IsDateMonth(int x) => Between(x, 1, 12);

    private static bool IsDateDay(int x) => Between(x, 1, 31);

    private static bool IsTimeHour(int x) => Between(x, 0, 23);

    private static bool IsTimeMinute(int x) => Between(x, 0, 59);

    /// <summary>Accepts what V8 accepts beyond the Date Time String Format:
    /// legacy forms with month names, slashes, two-digit years, AM/PM, zone
    /// names and offsets. Returns NaN for a string V8 rejects. A string without
    /// an offset is local time, which is UTC in this engine.</summary>
    private static double ParseLegacyDate(string input)
    {
        var scanner = new DateScanner(input);
        var tz = new TimeZoneComposer();
        var time = new TimeComposer();
        var day = new DayComposer();

        var token = ParseEs5DateTime(scanner, day, time, tz);
        if (token.Kind == DateTokenKind.Invalid)
        {
            return double.NaN;
        }

        var hasReadNumber = !day.IsEmpty;
        for (; token.Kind != DateTokenKind.EndOfInput; token = scanner.Next())
        {
            if (token.Kind == DateTokenKind.Number)
            {
                hasReadNumber = true;
                var n = token.Value;
                if (scanner.SkipSymbol(':'))
                {
                    if (scanner.SkipSymbol(':'))
                    {
                        if (!time.IsEmpty)
                        {
                            return double.NaN;
                        }

                        time.Add(n);
                        time.Add(0);
                    }
                    else
                    {
                        if (!time.Add(n))
                        {
                            return double.NaN;
                        }

                        if (scanner.Peek().IsSymbol('.'))
                        {
                            scanner.Next();
                        }
                    }
                }
                else if (scanner.SkipSymbol('.') && time.IsExpecting(n))
                {
                    time.Add(n);
                    if (scanner.Peek().Kind != DateTokenKind.Number)
                    {
                        return double.NaN;
                    }

                    time.AddFinal(ReadMilliseconds(scanner.Next()));
                }
                else if (tz.IsExpecting(n))
                {
                    tz.AbsoluteMinute = n;
                }
                else if (time.IsExpecting(n))
                {
                    time.AddFinal(n);
                    // A finished time must be followed by the end, white space, "Z" or a sign.
                    var peek = scanner.Peek();
                    if (peek.Kind != DateTokenKind.EndOfInput && peek.Kind != DateTokenKind.WhiteSpace
                        && !peek.IsKeywordZ && !peek.IsAsciiSign)
                    {
                        return double.NaN;
                    }
                }
                else
                {
                    if (!day.Add(n, token.Length))
                    {
                        return double.NaN;
                    }

                    scanner.SkipSymbol('-');
                }
            }
            else if (token.Kind == DateTokenKind.Keyword)
            {
                if (token.Keyword == DateKeyword.AmPm && !time.IsEmpty)
                {
                    time.HourOffset = token.Value;
                }
                else if (token.Keyword == DateKeyword.MonthName)
                {
                    day.NamedMonth = token.Value;
                    scanner.SkipSymbol('-');
                }
                else if (token.Keyword == DateKeyword.TimeZoneName && hasReadNumber)
                {
                    tz.SetHours(token.Value);
                }
                else if (hasReadNumber || scanner.Peek().Kind == DateTokenKind.Number)
                {
                    // An unknown word after a number, or one joined to the first number, rejects the string.
                    return double.NaN;
                }
            }
            else if (token.IsAsciiSign && (tz.IsUtc || !time.IsEmpty))
            {
                tz.Sign = token.AsciiSign;
                var n = 0;
                var length = 0;
                if (scanner.Peek().Kind == DateTokenKind.Number)
                {
                    var number = scanner.Next();
                    length = number.Length;
                    n = number.Value;
                }

                hasReadNumber = true;
                if (scanner.Peek().IsSymbol(':'))
                {
                    tz.AbsoluteHour = n;
                    tz.AbsoluteMinute = NoValue;
                }
                else if (length is 1 or 2)
                {
                    tz.AbsoluteHour = n;
                    tz.AbsoluteMinute = 0;
                }
                else if (length is 3 or 4)
                {
                    tz.AbsoluteHour = n / 100;
                    tz.AbsoluteMinute = n % 100;
                }
                else
                {
                    return double.NaN;
                }
            }
            else if ((token.IsAsciiSign || token.IsSymbol(')')) && hasReadNumber)
            {
                return double.NaN;
            }
        }

        if (!day.TryWrite(out var year, out var month, out var date)
            || !time.TryWrite(out var hour, out var minute, out var second, out var milli)
            || !tz.TryWrite(out var offsetSeconds))
        {
            return double.NaN;
        }

        var t = MakeDate(MakeDay(year, month - 1, date), MakeTime(hour, minute, second, milli));
        if (offsetSeconds is { } offset)
        {
            t -= offset * 1000d;
        }

        return TimeClip(t);
    }

    /// <summary>Reads as much of the Date Time String Format as matches and
    /// returns the first token it did not use. Returns an Invalid token when
    /// the string can no longer be a legacy date either.</summary>
    private static DateToken ParseEs5DateTime(DateScanner scanner, DayComposer day, TimeComposer time, TimeZoneComposer tz)
    {
        if (scanner.Peek().IsAsciiSign)
        {
            var signToken = scanner.Next();
            if (!scanner.Peek().IsFixedLengthNumber(6))
            {
                return signToken;
            }

            var sign = signToken.AsciiSign;
            var year = scanner.Next().Value;
            if (sign < 0 && year == 0)
            {
                return signToken;
            }

            day.Add(sign * year, 6);
        }
        else if (scanner.Peek().IsFixedLengthNumber(4))
        {
            day.Add(scanner.Next().Value, 4);
        }
        else
        {
            return scanner.Next();
        }

        if (scanner.SkipSymbol('-'))
        {
            if (!scanner.Peek().IsFixedLengthNumber(2) || !IsDateMonth(scanner.Peek().Value))
            {
                return scanner.Next();
            }

            day.Add(scanner.Next().Value, 2);
            if (scanner.SkipSymbol('-'))
            {
                if (!scanner.Peek().IsFixedLengthNumber(2) || !IsDateDay(scanner.Peek().Value))
                {
                    return scanner.Next();
                }

                day.Add(scanner.Next().Value, 2);
            }
        }

        if (!scanner.Peek().IsKeyword(DateKeyword.TimeSeparator))
        {
            if (scanner.Peek().Kind != DateTokenKind.EndOfInput)
            {
                return scanner.Next();
            }
        }
        else
        {
            scanner.Next();
            if (!scanner.Peek().IsFixedLengthNumber(2) || !Between(scanner.Peek().Value, 0, 24))
            {
                return DateToken.Invalid;
            }

            var hourIs24 = scanner.Peek().Value == 24;
            time.Add(scanner.Next().Value);
            if (!scanner.SkipSymbol(':'))
            {
                return DateToken.Invalid;
            }

            if (!scanner.Peek().IsFixedLengthNumber(2) || !IsTimeMinute(scanner.Peek().Value)
                || (hourIs24 && scanner.Peek().Value > 0))
            {
                return DateToken.Invalid;
            }

            time.Add(scanner.Next().Value);
            if (scanner.SkipSymbol(':'))
            {
                if (!scanner.Peek().IsFixedLengthNumber(2) || !IsTimeMinute(scanner.Peek().Value)
                    || (hourIs24 && scanner.Peek().Value > 0))
                {
                    return DateToken.Invalid;
                }

                time.Add(scanner.Next().Value);
                if (scanner.SkipSymbol('.'))
                {
                    if (scanner.Peek().Kind != DateTokenKind.Number || (hourIs24 && scanner.Peek().Value > 0))
                    {
                        return DateToken.Invalid;
                    }

                    time.Add(ReadMilliseconds(scanner.Next()));
                }
            }

            if (scanner.Peek().IsKeywordZ)
            {
                scanner.Next();
                tz.SetHours(0);
            }
            else if (scanner.Peek().IsAsciiSign)
            {
                tz.Sign = scanner.Next().AsciiSign;
                if (scanner.Peek().IsFixedLengthNumber(4))
                {
                    var hourMinute = scanner.Next().Value;
                    if (!IsTimeHour(hourMinute / 100) || !IsTimeMinute(hourMinute % 100))
                    {
                        return DateToken.Invalid;
                    }

                    tz.AbsoluteHour = hourMinute / 100;
                    tz.AbsoluteMinute = hourMinute % 100;
                }
                else
                {
                    if (!scanner.Peek().IsFixedLengthNumber(2) || !IsTimeHour(scanner.Peek().Value))
                    {
                        return DateToken.Invalid;
                    }

                    tz.AbsoluteHour = scanner.Next().Value;
                    if (!scanner.SkipSymbol(':'))
                    {
                        return DateToken.Invalid;
                    }

                    if (!scanner.Peek().IsFixedLengthNumber(2) || !IsTimeMinute(scanner.Peek().Value))
                    {
                        return DateToken.Invalid;
                    }

                    tz.AbsoluteMinute = scanner.Next().Value;
                }
            }

            if (scanner.Peek().Kind != DateTokenKind.EndOfInput)
            {
                return DateToken.Invalid;
            }
        }

        if (tz.IsEmpty && time.IsEmpty)
        {
            tz.SetHours(0);
        }

        day.IsIsoDate = true;
        return DateToken.EndOfInput;
    }

    /// <summary>The first three significant digits of a fraction, from its value and digit count.</summary>
    private static int ReadMilliseconds(DateToken number)
    {
        var value = number.Value;
        var length = number.Length;
        if (length == 1)
        {
            return value * 100;
        }

        if (length == 2)
        {
            return value * 10;
        }

        for (length = Math.Min(length, MaxSignificantDigits); length > 3; length--)
        {
            value /= 10;
        }

        return value;
    }

    private readonly record struct DateToken(DateTokenKind Kind, int Length, int Value, DateKeyword Keyword)
    {
        public static readonly DateToken Invalid = new(DateTokenKind.Invalid, 0, -1, DateKeyword.Unknown);
        public static readonly DateToken EndOfInput = new(DateTokenKind.EndOfInput, 0, -1, DateKeyword.Unknown);

        public bool IsSymbol(char symbol) => Kind == DateTokenKind.Symbol && Value == symbol;

        public bool IsAsciiSign => Kind == DateTokenKind.Symbol && (Value == '-' || Value == '+');

        /// <summary>+1 for '+', -1 for '-'.</summary>
        public int AsciiSign => 44 - Value;

        public bool IsFixedLengthNumber(int length) => Kind == DateTokenKind.Number && Length == length;

        public bool IsKeyword(DateKeyword keyword) => Kind == DateTokenKind.Keyword && Keyword == keyword;

        public bool IsKeywordZ => IsKeyword(DateKeyword.TimeZoneName) && Length == 1 && Value == 0;
    }

    /// <summary>Splits a date string into numbers, symbols, words and white space, one token ahead.</summary>
    private sealed class DateScanner
    {
        private readonly string _text;
        private int _index;
        private int _ch;
        private DateToken _next;

        public DateScanner(string text)
        {
            _text = text;
            Advance();
            _next = Scan();
        }

        public DateToken Next()
        {
            var result = _next;
            _next = Scan();
            return result;
        }

        public DateToken Peek() => _next;

        public bool SkipSymbol(char symbol)
        {
            if (!_next.IsSymbol(symbol))
            {
                return false;
            }

            _next = Scan();
            return true;
        }

        // A NUL character ends the input, as in V8.
        private void Advance()
        {
            _ch = _index < _text.Length ? _text[_index] : 0;
            _index++;
        }

        private bool IsDigit => _ch is >= '0' and <= '9';

        private bool IsWhiteSpaceOrLineTerminator => AbstractOperations.IsJsWhiteSpace((char)_ch);

        // A word ends at white space but not at a line terminator, so U+2028 inside "Nov\u2028em" keeps the month name.
        private bool IsWhiteSpace => _ch is not ('\n' or '\r' or 0x2028 or 0x2029) && IsWhiteSpaceOrLineTerminator;

        private DateToken Scan()
        {
            var start = _index;
            if (_ch == 0)
            {
                return DateToken.EndOfInput;
            }

            if (IsDigit)
            {
                var n = 0;
                var digits = 0;
                while (_ch == '0')
                {
                    Advance();
                }

                while (IsDigit)
                {
                    if (digits < MaxSignificantDigits)
                    {
                        n = n * 10 + _ch - '0';
                    }

                    digits++;
                    Advance();
                }

                return new DateToken(DateTokenKind.Number, _index - start, n, DateKeyword.Unknown);
            }

            if (_ch is ':' or '-' or '+' or '.' or ')')
            {
                var symbol = _ch;
                Advance();
                return new DateToken(DateTokenKind.Symbol, 1, symbol, DateKeyword.Unknown);
            }

            if (_ch >= 'A' && !IsWhiteSpace)
            {
                Span<int> prefix = stackalloc int[3];
                var length = 0;
                for (; _ch >= 'A' && !IsWhiteSpace; Advance(), length++)
                {
                    if (length < 3)
                    {
                        prefix[length] = _ch | 0x20;
                    }
                }

                foreach (var (keyword, type, value) in DateKeywords)
                {
                    if (prefix[0] == keyword[0]
                        && prefix[1] == (keyword.Length > 1 ? keyword[1] : 0)
                        && prefix[2] == (keyword.Length > 2 ? keyword[2] : 0)
                        && (length <= 3 || type == DateKeyword.MonthName))
                    {
                        return new DateToken(DateTokenKind.Keyword, length, value, type);
                    }
                }

                return new DateToken(DateTokenKind.Keyword, length, 0, DateKeyword.Unknown);
            }

            if (IsWhiteSpaceOrLineTerminator)
            {
                Advance();
                return new DateToken(DateTokenKind.WhiteSpace, _index - start, -1, DateKeyword.Unknown);
            }

            if (_ch == '(')
            {
                var balance = 0;
                do
                {
                    if (_ch == ')')
                    {
                        balance--;
                    }
                    else if (_ch == '(')
                    {
                        balance++;
                    }

                    Advance();
                }
                while (balance > 0 && _ch != 0);

                return new DateToken(DateTokenKind.Unknown, 1, -1, DateKeyword.Unknown);
            }

            Advance();
            return new DateToken(DateTokenKind.Unknown, 1, -1, DateKeyword.Unknown);
        }
    }

    /// <summary>Year, month and day numbers in the order read, plus a named month.</summary>
    private sealed class DayComposer
    {
        private readonly int[] _comp = new int[3];
        private readonly int[] _width = new int[3];
        private int _count;

        public int NamedMonth { get; set; } = NoValue;

        public bool IsIsoDate { get; set; }

        public bool IsEmpty => _count == 0;

        // width is the number of digits written, leading zeros included.
        public bool Add(int n, int width)
        {
            if (_count >= _comp.Length)
            {
                return false;
            }

            _width[_count] = width;
            _comp[_count++] = n;
            return true;
        }

        public bool TryWrite(out int year, out int month, out int day)
        {
            year = 0;
            month = NoValue;
            day = NoValue;
            if (_count < 1)
            {
                return false;
            }

            // Missing fields are 1, so a missing year is 1 (2001), as in V8.
            for (var i = _count; i < _comp.Length; i++)
            {
                _comp[i] = 1;
                _width[i] = 0;
            }

            int yearIndex;

            if (NamedMonth == NoValue)
            {
                if (IsIsoDate || !IsDateDay(_comp[0]))
                {
                    (year, month, day, yearIndex) = (_comp[0], _comp[1], _comp[2], 0);
                }
                else
                {
                    (month, day, year, yearIndex) = (_comp[0], _comp[1], _comp[2], 2);
                }
            }
            else
            {
                month = NamedMonth;
                if (!IsDateDay(_comp[0]))
                {
                    (year, day, yearIndex) = (_comp[0], _comp[1], 0);
                }
                else
                {
                    (day, year, yearIndex) = (_comp[0], _comp[1], 1);
                }
            }

            // A year written with three or more digits is literal, so a year from 0 to 99 that
            // toString or toUTCString prints as "0049" parses back to itself (§21.4.3.2).
            // V8 maps it to 2049 instead.
            if (!IsIsoDate && _width[yearIndex] <= 2)
            {
                if (Between(year, 0, 49))
                {
                    year += 2000;
                }
                else if (Between(year, 50, 99))
                {
                    year += 1900;
                }
            }

            return IsDateMonth(month) && IsDateDay(day);
        }
    }

    /// <summary>Hour, minute, second and millisecond in the order read, plus an AM/PM offset.</summary>
    private sealed class TimeComposer
    {
        private readonly int[] _comp = new int[4];
        private int _count;

        public int HourOffset { get; set; } = NoValue;

        public bool IsEmpty => _count == 0;

        public bool IsExpecting(int n) =>
            (_count == 1 && IsTimeMinute(n)) || (_count == 2 && IsTimeMinute(n)) || (_count == 3 && Between(n, 0, 999));

        public bool Add(int n)
        {
            if (_count >= _comp.Length)
            {
                return false;
            }

            _comp[_count++] = n;
            return true;
        }

        public bool AddFinal(int n)
        {
            if (!Add(n))
            {
                return false;
            }

            while (_count < _comp.Length)
            {
                _comp[_count++] = 0;
            }

            return true;
        }

        public bool TryWrite(out int hour, out int minute, out int second, out int millisecond)
        {
            for (var i = _count; i < _comp.Length; i++)
            {
                _comp[i] = 0;
            }

            (hour, minute, second, millisecond) = (_comp[0], _comp[1], _comp[2], _comp[3]);
            if (HourOffset != NoValue)
            {
                if (!Between(hour, 0, 12))
                {
                    return false;
                }

                hour = hour % 12 + HourOffset;
            }

            if (!IsTimeHour(hour) || !IsTimeMinute(minute) || !IsTimeMinute(second) || !Between(millisecond, 0, 999))
            {
                // Hour 24 is allowed when the other fields are 0.
                return hour == 24 && minute == 0 && second == 0 && millisecond == 0;
            }

            return true;
        }
    }

    /// <summary>A UTC offset from a zone name, "Z" or a signed hour and minute.</summary>
    private sealed class TimeZoneComposer
    {
        private int _sign = NoValue;

        public int AbsoluteHour { get; set; } = NoValue;

        public int AbsoluteMinute { get; set; } = NoValue;

        public int Sign
        {
            set => _sign = value < 0 ? -1 : 1;
        }

        public bool IsEmpty => AbsoluteHour == NoValue;

        public bool IsUtc => AbsoluteHour == 0 && AbsoluteMinute == 0;

        public bool IsExpecting(int n) => AbsoluteHour != NoValue && AbsoluteMinute == NoValue && IsTimeMinute(n);

        public void SetHours(int offsetInHours)
        {
            _sign = offsetInHours < 0 ? -1 : 1;
            AbsoluteHour = offsetInHours * _sign;
            AbsoluteMinute = 0;
        }

        /// <summary>Null when the string gave no offset.</summary>
        public bool TryWrite(out long? offsetSeconds)
        {
            offsetSeconds = null;
            if (_sign == NoValue)
            {
                return true;
            }

            var hour = AbsoluteHour == NoValue ? 0 : AbsoluteHour;
            var minute = AbsoluteMinute == NoValue ? 0 : AbsoluteMinute;
            // V8 computes this in 32-bit unsigned arithmetic, so a huge hour wraps to a small
            // offset there; rejecting it here is a deliberate difference.
            var total = hour * 3600L + minute * 60L;
            if (total > MaxOffsetSeconds)
            {
                return false;
            }

            offsetSeconds = _sign * total;
            return true;
        }
    }
}
