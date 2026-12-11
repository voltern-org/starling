// SPDX-License-Identifier: Apache-2.0

using AwesomeAssertions;
using Starling.Js.Runtime.Regex;
using Starling.RegExp;

namespace Starling.Js.Tests;

[TestClass]
public class GregsExParityTests
{
    public static IEnumerable<object[]> Cases =>
        RegexBackendParityTests.Translatable.Concat(RegexBackendParityTests.FallsBack).Concat(new List<object[]>
        {
            new object[] { @"\w", "İa", RegexFlags.None },
            new object[] { @"[^\w]\b", "İ", RegexFlags.None },
            new object[] { @"k", "Kk", RegexFlags.IgnoreCase },
            new object[] { @"[\b]x", "a\bx", RegexFlags.None },
            new object[] { @"^.$", "😀", RegexFlags.Unicode },
            new object[] { @"(?:)", "😀", RegexFlags.Unicode | RegexFlags.Global },
            new object[] { @"\p{Script=Greek}+", "abc αβγ", RegexFlags.Unicode },
            new object[] { @"[\p{L}--[a-z]]+", "abcÀÉ", RegexFlags.UnicodeSets },
            new object[] { @"\u{1F600}", "x😀", RegexFlags.Unicode },
            new object[] { @"ſ", "S", RegexFlags.IgnoreCase | RegexFlags.Unicode },
            new object[] { @"(?<=(\d+)(\d+))$", "1053", RegexFlags.None },
            new object[] { @"(?<a>x)|(?<a>y)", "y", RegexFlags.None },
            new object[] { @"a.c", "a" + (char)0x2028 + "c", RegexFlags.DotAll },
            new object[] { @"^b", "a\nb", RegexFlags.Multiline | RegexFlags.Sticky },
        });

    [TestMethod]
    [DynamicData(nameof(Cases))]
    public void GregsEx_matches_the_pike_vm(string pattern, string input, RegexFlags flags)
    {
        var pike = RegexBackendSelector.Compile(pattern, flags, RegexBackendKind.Starling);
        var gregs = RegexBackendSelector.Compile(pattern, flags, RegexBackendKind.GregsEx);
        gregs.Should().BeOfType<GregsExRegexMatcher>($"/{pattern}/ should parse under GregsEx");
        Drain(gregs, input).Should().Equal(Drain(pike, input), $"/{pattern}/{flags}");
    }

    private static List<string> Drain(IRegexMatcher m, string input)
    {
        var spans = new int[2 * (m.CaptureCount + 1)];
        var rows = new List<string>();
        for (int at = 0, n = 0; at <= input.Length && n < 50; n++)
        {
            if (!m.ExecSpans(input, at, spans, out var s, out var e))
            {
                rows.Add($"@{at}: none");
                break;
            }

            rows.Add($"@{at}: " + string.Join(",", spans));
            if ((m.Flags & (RegexFlags.Global | RegexFlags.Sticky)) == 0)
            {
                break;
            }

            bool unicode = (m.Flags & (RegexFlags.Unicode | RegexFlags.UnicodeSets)) != 0;
            at = e != s ? e : unicode && e + 1 < input.Length && char.IsSurrogatePair(input[e], input[e + 1]) ? e + 2 : e + 1;
        }

        return rows;
    }
}
