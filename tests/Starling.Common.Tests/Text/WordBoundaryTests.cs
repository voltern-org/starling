// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Starling.Common.Text;
using Starling.Spec;

namespace Starling.Common.Tests.Text;

[TestClass]
public sealed class WordBoundaryTests
{
    [SpecFact]
    [Spec("uax29", "https://www.unicode.org/reports/tr29/#Word_Boundary_Rules", "4.1.1")]
    public void Boundaries_match_the_unicode_word_break_test()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "testdata", "spec", "unicode", "WordBreakTest.txt");
        var failures = new List<string>();
        var cases = 0;
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Split('#', 2)[0].Trim();
            if (line.Length == 0)
            {
                continue;
            }

            cases++;
            var text = new StringBuilder();
            var expected = new List<int>();
            foreach (var token in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (token == "÷")
                {
                    expected.Add(text.Length);
                }
                else if (token != "×")
                {
                    text.Append(char.ConvertFromUtf32(int.Parse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
                }
            }

            var value = text.ToString();
            var actual = new List<int> { 0 };
            for (var i = 1; i < value.Length; i++)
            {
                if (WordBoundaries.IsBoundary(value, i))
                {
                    actual.Add(i);
                }
            }

            actual.Add(value.Length);
            if (!actual.SequenceEqual(expected))
            {
                failures.Add($"{line} => {string.Join(',', actual)}");
            }
        }

        cases.Should().BeGreaterThan(1000);
        failures.Should().BeEmpty();
    }

    [SpecFact]
    [Spec("uax29", "https://www.unicode.org/reports/tr29/#Word_Boundaries", "4.1")]
    public void Word_stops_skip_punctuation_and_white_space_like_browsers()
    {
        const string text = "can't stop, won't stop";

        WordBoundaries.NextWordEnd(text, 0).Should().Be(5);
        WordBoundaries.NextWordEnd(text, 5).Should().Be(10);
        WordBoundaries.NextWordStart(text, 0).Should().Be(6);
        WordBoundaries.NextWordStart(text, 6).Should().Be(10);
        WordBoundaries.NextWordStart(text, 10).Should().Be(12);
        WordBoundaries.PreviousWordStart(text, 12).Should().Be(6);
        WordBoundaries.PreviousWordStart(text, text.Length).Should().Be(18);
        WordBoundaries.PreviousWordStart(text, 3).Should().Be(0);
    }
}
