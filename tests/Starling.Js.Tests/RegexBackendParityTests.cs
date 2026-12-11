using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Starling.Js.Runtime.Regex;
using Starling.RegExp;
using Starling.Spec;

namespace Starling.Js.Tests;

/// <summary>
/// Parity between the two regex backends. Each case compiles the SAME pattern on
/// both the Pike VM (<c>starling</c>) and the .NET delegation (<c>dotnet</c>)
/// backend and asserts their exec output is identical: numbered groups, named
/// groups, the match index/span, the indices(d) spans, and sticky(y) iteration.
///
/// The tests are backend-explicit — they call
/// <see cref="RegexBackendSelector.Compile(string, RegexFlags, RegexBackendKind)"/>
/// directly rather than relying on the process env var, which the selector reads
/// only once. So they prove parity regardless of how the process is launched.
/// </summary>
[TestClass]
public class RegexBackendParityTests
{
    private static IRegexMatcher Starling(string p, RegexFlags f)
        => RegexBackendSelector.Compile(p, f, RegexBackendKind.Starling);

    private static IRegexMatcher DotNet(string p, RegexFlags f)
        => RegexBackendSelector.Compile(p, f, RegexBackendKind.DotNet);

    // ------------------------------------------------------------------
    // Cases that MUST translate to .NET (prove the .NET path is exercised).
    // ------------------------------------------------------------------
    public static IEnumerable<object[]> Translatable =>
        new List<object[]>
        {
            // pattern, input, flags
            new object[] { @"(\d+)-(\d+)", "ab 12-345 cd", RegexFlags.None },              // numbered captures
            new object[] { @"(?<y>\d{4})-(?<m>\d{2})", "x 2026-06 y", RegexFlags.None },   // named captures
            new object[] { @"(a)(b)(c)", "zabc", RegexFlags.None },                         // multiple unnamed
            new object[] { @"(a)(?<mid>b)(c)", "zabc", RegexFlags.None },                   // mixed named/unnamed ordering
            new object[] { @"foo|bar|baz", "xxbaryy", RegexFlags.None },                    // alternation
            new object[] { @"(\w+)\s+\1", "hello hello world", RegexFlags.None },           // backreference
            new object[] { @"(?<=\$)\d+", "price $42 now", RegexFlags.None },               // lookbehind
            new object[] { @"a*", "aaab", RegexFlags.None },                                // zero-width / greedy
            new object[] { @"x?", "y", RegexFlags.None },                                   // zero-width at start
            new object[] { @"^line$", "line\nline", RegexFlags.Multiline },                 // multiline
            new object[] { @"(?<n>\d+)", "a1b22c", RegexFlags.HasIndices },                 // indices(d) + named
            new object[] { @"(ab)+", "ababab", RegexFlags.None },                           // quantified group
            new object[] { @"colou?r", "color colour", RegexFlags.Global },                 // global iteration
            new object[] { @"\d", "a1b", RegexFlags.Sticky },                               // sticky
            new object[] { @"(\d{1,3}\.){3}\d{1,3}", "ip 10.0.255.7 x", RegexFlags.None },  // counted loop, last capture
            new object[] { @"a{2,3}?b", "aaab", RegexFlags.None },                          // lazy counted loop
            new object[] { @"(?:ab){2,}", "abababx", RegexFlags.None },                     // counted loop, no max
            new object[] { @"(?:(?:a{1,100})b){1,100}x", "aabaaabx", RegexFlags.None },     // nested counted loops
            new object[] { @"abc", "xxABCyy", RegexFlags.IgnoreCase },                      // ASCII case fold
            new object[] { @"k", "\u212Ak", RegexFlags.IgnoreCase },                        // legacy: Kelvin is not k
            new object[] { @"k", "\u212A", RegexFlags.IgnoreCase | RegexFlags.Unicode },    // simple fold: Kelvin is k
            new object[] { @"s", "\u017F", RegexFlags.IgnoreCase | RegexFlags.Unicode },    // simple fold: long s
            new object[] { @"\bword\b", "a word here", RegexFlags.None },                   // word boundary
            new object[] { @"\b", "a\u0130", RegexFlags.None },                             // U+0130 is not a word char
            new object[] { @"a.c", "a\nc", RegexFlags.DotAll },                             // dotAll, one code unit
            new object[] { @"[0-9]+", "ab12", RegexFlags.Unicode },                         // u flag, BMP class
            new object[] { @"[^]", "\n", RegexFlags.None },                                 // any code unit, including newline
            new object[] { @"[^]", "\U0001F600", RegexFlags.None },                         // one code unit of an emoji
            new object[] { @"[]a]", "a]", RegexFlags.None },                                // empty class, then literal
            new object[] { @"[\D]", "a1", RegexFlags.None },                                // lone complemented escape
            new object[] { @"[\D]", "1a", RegexFlags.None },
            new object[] { @"[a-\s]", "-", RegexFlags.None },                               // '-' beside \s is literal
            new object[] { @"(.)(?<a>a)(?<b>\1)(\2)", "baba", RegexFlags.None },            // renumbered backreference
            new object[] { @"(?<a>x)(y)\2", "xyy", RegexFlags.None },                       // \2 is the unnamed group
        };

    // ------------------------------------------------------------------
    // Cases that MUST fall back to the Pike VM (translatability guard).
    // ------------------------------------------------------------------
    public static IEnumerable<object[]> FallsBack =>
        new List<object[]>
        {
            new object[] { @"\p{L}+", "abc", RegexFlags.None },                  // \p{ property escape
            new object[] { @"\P{L}", "a-b", RegexFlags.None },                   // \P{ property escape
            new object[] { @".", "café", RegexFlags.Unicode },                  // u flag, code-point atom
            // dotAll with u/v: '.' consumes a code point, which ECMAScript
            // mode cannot. Without u/v the translator rewrites '.' instead.
            new object[] { @"a.c", "a\U0001F600c", RegexFlags.DotAll | RegexFlags.Unicode },
            new object[] { @"[^]", "\U0001F600", RegexFlags.Unicode },           // [^] with u is any code point
            new object[] { @"café", "a café", RegexFlags.IgnoreCase },          // i + non-ASCII literal
            new object[] { @"é", "é", RegexFlags.IgnoreCase },             // i + non-ASCII literal
            // A backreference keeps its own case folding; .NET IgnoreCase would
            // also fold the referent, and it is not set.
            new object[] { @"(a)\1", "aA", RegexFlags.IgnoreCase },
            // .NET keeps a capture from an earlier iteration; JS clears it.
            new object[] { @"(z)((a+)?(b+)?(c))*", "zaacbbbcac", RegexFlags.None },
            new object[] { @"(?:(a)|(b)){2}", "ab", RegexFlags.None },
            new object[] { @"(?=(abc))?a", "abc", RegexFlags.None },
            new object[] { @"(a\1)+", "aaa", RegexFlags.None },
            new object[] { @"(a\1){2}", "aaa", RegexFlags.None },
            // .NET merges duplicate names into one group.
            new object[] { @"(?<x>a)|(?<x>b)", "b", RegexFlags.None },
            // .NET inline options are not JS modifiers.
            new object[] { @"(?i:a)b", "Ab", RegexFlags.None },
            new object[] { @"(?i:a){0}b", "b", RegexFlags.None },
            // Without a named group \k is a literal k; \< and \' are identity
            // escapes. .NET reads all three as backreferences.
            new object[] { @"(a)\k<1>", "aak<1>", RegexFlags.None },
            new object[] { @"(a)\<1>", "aa<1>", RegexFlags.None },
            new object[] { @"(a)\'1'", "aa'1'", RegexFlags.None },
            new object[] { @"(?<a>x)\<a>", "xx<a>", RegexFlags.None },
            // .NET splices a class escape beside '-' into a range.
            new object[] { @"[\d-a-z]", "b-", RegexFlags.None },
            // v-mode set syntax is not an ECMAScript class.
            new object[] { @"[\p{L}--[a-z]]", "B", RegexFlags.UnicodeSets },
        };

    // .NET's ECMAScript mode differs from JS here: its \w and \b include
    // U+0130 and U+0131, and its case equivalence takes U+212A for k.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-canonicalize-ch", "22.2.2.7.3 Canonicalize")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-wordcharacters", "22.2.2.9.4 WordCharacters")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regular-expressions-patterns", "B.1.2 Regular Expressions Patterns")]
    [SpecFact]
    [DataRow(@"\w", "\u0130a", RegexFlags.None, 1, 2, true)]
    [DataRow(@"[\w]", "\u0130a", RegexFlags.None, 1, 2, true)]
    [DataRow(@"[^\w]\b", "\u0130", RegexFlags.None, -1, -1, true)]
    [DataRow(@"a\B", "a\u0130", RegexFlags.None, -1, -1, true)]
    [DataRow(@"\ba\b", "\u0130a ", RegexFlags.None, 1, 2, true)]
    [DataRow(@"a\B", "a\u017F", RegexFlags.IgnoreCase | RegexFlags.Unicode, 0, 1, true)]
    [DataRow(@"a\B", "a\u212A", RegexFlags.IgnoreCase | RegexFlags.Unicode, 0, 1, true)]
    [DataRow(@"[\b]", "a\b", RegexFlags.None, 1, 2, true)]
    [DataRow(@"[\b]x", "a\bx", RegexFlags.None, 1, 3, true)]
    [DataRow(@"\\b", @"a\b", RegexFlags.None, 1, 3, true)]
    [DataRow(@"\bword\b", "a word here", RegexFlags.None, 2, 6, true)]
    [DataRow(@"[\x0\w]", "!a", RegexFlags.None, 1, 2, false)]
    [DataRow(@"[^\x0\w]", "!a", RegexFlags.None, 0, 1, false)]
    [DataRow(@"k", "\u212Ak", RegexFlags.IgnoreCase, 1, 2, true)]
    [DataRow(@"HELLO", "say hello", RegexFlags.IgnoreCase, 4, 9, true)]
    [DataRow(@"k", "\u212A", RegexFlags.IgnoreCase | RegexFlags.Unicode, 0, 1, true)]
    [DataRow(@"s", "\u017F", RegexFlags.IgnoreCase | RegexFlags.Unicode, 0, 1, true)]
    [DataRow(@"(a)\1", "aA", RegexFlags.IgnoreCase, 0, 2, false)]
    [DataRow(@"\b", "a\u0130", RegexFlags.None, 0, 0, true)]
    [DataRow(@"abc", "xxABCyy", RegexFlags.IgnoreCase, 2, 5, true)]
    [DataRow(@"a.c", "a\nc", RegexFlags.DotAll, 0, 3, true)]
    [DataRow(@"[^]", "\n", RegexFlags.None, 0, 1, true)]
    [DataRow(@"[^]", "\U0001F600", RegexFlags.None, 0, 1, true)]
    [DataRow(@"[^]", "\U0001F600", RegexFlags.Unicode, 0, 2, false)]
    [DataRow(@"[0-9]+", "ab12", RegexFlags.Unicode, 2, 4, true)]
    [DataRow(@"[]a]", "a]", RegexFlags.None, -1, -1, true)]
    [DataRow(@"[\D]", "a1", RegexFlags.None, 0, 1, true)]
    [DataRow(@"[\D]", "1", RegexFlags.None, -1, -1, true)]
    [DataRow(@"[a-\s]", "-", RegexFlags.None, 0, 1, true)]
    public void Both_backends_give_the_js_match_where_dotnet_differs(string pattern, string input,
        RegexFlags flags, int start, int end, bool translates)
    {
        var dotnet = DotNet(pattern, flags);
        if (translates)
        {
            dotnet.Should().BeOfType<DotNetRegexMatcher>($"/{pattern}/ ({flags}) translates");
        }
        else
        {
            dotnet.Should().BeOfType<StarlingRegexMatcher>($"/{pattern}/ ({flags}) stays on the Pike VM");
        }

        foreach (var matcher in new[] { Starling(pattern, flags), dotnet })
        {
            var m = matcher.Exec(input, 0);
            if (start < 0)
            {
                m.Should().BeNull($"/{pattern}/ on {matcher.GetType().Name}");
                continue;
            }

            m.Should().NotBeNull($"/{pattern}/ on {matcher.GetType().Name}");
            m!.Start.Should().Be(start, $"/{pattern}/ on {matcher.GetType().Name}");
            m.End.Should().Be(end, $"/{pattern}/ on {matcher.GetType().Name}");
        }
    }

    [TestMethod]
    [DynamicData(nameof(Translatable))]
    public void Translatable_backends_agree(string pattern, string input, RegexFlags flags)
    {
        // The .NET backend must actually translate these (not silently fall back),
        // otherwise the parity assertion would be vacuous.
        var dn = DotNet(pattern, flags);
        dn.Should().BeOfType<DotNetRegexMatcher>(
            $"pattern /{pattern}/ ({flags}) is in the translatable set");

        AssertParity(pattern, input, flags, Starling(pattern, flags), dn);
    }

    [TestMethod]
    [DynamicData(nameof(FallsBack))]
    public void NonTranslatable_falls_back_to_pike(string pattern, string input, RegexFlags flags)
    {
        var dn = DotNet(pattern, flags);
        dn.Should().BeOfType<StarlingRegexMatcher>(
            $"pattern /{pattern}/ ({flags}) must fall back to the Pike VM");

        // Still parity-check (both are the Pike VM here, but the harness stays uniform).
        AssertParity(pattern, input, flags, Starling(pattern, flags), dn);
    }

    [TestMethod]
    public void Metadata_matches_pike_for_translatable()
    {
        // CaptureCount + NamedCaptures come from the Pike VM form on both backends.
        var s = Starling(@"(a)(?<mid>b)(c)", RegexFlags.None);
        var d = DotNet(@"(a)(?<mid>b)(c)", RegexFlags.None);
        d.CaptureCount.Should().Be(s.CaptureCount).And.Be(3);
        d.NamedCaptures.Should().BeEquivalentTo(s.NamedCaptures);
        d.NamedCaptures["mid"].Should().Be(2); // JS left-to-right index, not .NET's post-unnamed numbering
    }

    [TestMethod]
    public void DotNet_backend_compiles_when_the_runtime_can_emit()
    {
        var matcher = DotNet(@"\bword\b", RegexFlags.None);
        matcher.Should().BeOfType<DotNetRegexMatcher>();
        matcher.Exec(" word ", 0).Should().NotBeNull();

        var canEmit = RuntimeFeature.IsDynamicCodeSupported && RuntimeFeature.IsDynamicCodeCompiled;
        var count = 0;
        foreach (var options in NetRegexOptions(matcher))
        {
            count++;
            if (canEmit)
            {
                options.Should().HaveFlag(RegexOptions.Compiled);
            }
            else
            {
                options.Should().NotHaveFlag(RegexOptions.Compiled);
            }
        }

        // The exact pattern and the native-\b fast pattern.
        count.Should().Be(2);
    }

    private static IEnumerable<RegexOptions> NetRegexOptions(IRegexMatcher matcher)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = matcher.GetType();
        foreach (var name in new[] { "_regex", "_fastRegex" })
        {
            if (type.GetField(name, flags)?.GetValue(matcher) is Regex regex)
            {
                yield return regex.Options;
            }
        }
    }

    [TestMethod]
    public void Sticky_iteration_agrees()
    {
        // Drive a sticky scan across the string on both backends and assert the
        // same lastIndex progression (the y-flag reject-unless-anchored rule).
        const string pattern = @"\d";
        const string input = "12a34";
        var s = Starling(pattern, RegexFlags.Sticky);
        var d = DotNet(pattern, RegexFlags.Sticky);
        d.Should().BeOfType<DotNetRegexMatcher>();

        int sPos = 0, dPos = 0;
        var sStarts = new List<int>();
        var dStarts = new List<int>();
        while (true)
        {
            var sm = s.Exec(input, sPos);
            var dm = d.Exec(input, dPos);
            (sm is null).Should().Be(dm is null);
            if (sm is null)
            {
                break;
            }

            sm!.Start.Should().Be(dm!.Start);
            sm.End.Should().Be(dm.End);
            sStarts.Add(sm.Start);
            dStarts.Add(dm.Start);
            sPos = sm.End == sm.Start ? sm.End + 1 : sm.End;
            dPos = dm.End == dm.Start ? dm.End + 1 : dm.End;
        }
        dStarts.Should().Equal(sStarts);
        // Sticky must NOT skip the non-digit 'a': it stops at index 2.
        sStarts.Should().Equal(new List<int> { 0, 1 });
    }

    [TestMethod]
    public void Global_iteration_agrees()
    {
        // Non-sticky scan forward from a moving start, same as the intrinsic does
        // for the g flag.
        const string pattern = @"\w+";
        const string input = "  foo   bar baz ";
        var s = Starling(pattern, RegexFlags.Global);
        var d = DotNet(pattern, RegexFlags.Global);
        d.Should().BeOfType<DotNetRegexMatcher>();

        int sPos = 0, dPos = 0;
        var sSpans = new List<(int, int)>();
        var dSpans = new List<(int, int)>();
        while (sPos <= input.Length)
        {
            var sm = s.Exec(input, sPos);
            var dm = d.Exec(input, dPos);
            (sm is null).Should().Be(dm is null);
            if (sm is null)
            {
                break;
            }

            sSpans.Add((sm!.Start, sm.End));
            dSpans.Add((dm!.Start, dm.End));
            sPos = sm.End == sm.Start ? sm.End + 1 : sm.End;
            dPos = dm.End == dm.Start ? dm.End + 1 : dm.End;
        }
        dSpans.Should().Equal(sSpans);
        sSpans.Should().Equal(new List<(int, int)> { (2, 5), (8, 11), (12, 15) });
    }

    // ------------------------------------------------------------------
    // Compare full exec output of two matchers at start=0.
    // ------------------------------------------------------------------
    private static void AssertParity(string pattern, string input, RegexFlags flags,
        IRegexMatcher expected, IRegexMatcher actual)
    {
        actual.Source.Should().Be(expected.Source);
        actual.Flags.Should().Be(expected.Flags);
        actual.CaptureCount.Should().Be(expected.CaptureCount);
        actual.NamedCaptures.Should().BeEquivalentTo(expected.NamedCaptures);

        var em = expected.Exec(input, 0);
        var am = actual.Exec(input, 0);

        (am is null).Should().Be(em is null,
            $"/{pattern}/ ({flags}) on \"{input}\": match presence must agree");
        if (em is null)
        {
            return;
        }

        am!.Start.Should().Be(em!.Start, $"/{pattern}/ start");
        am.End.Should().Be(em.End, $"/{pattern}/ end");

        // Numbered groups 0..CaptureCount (text + span, incl. non-participating null).
        for (int i = 0; i <= expected.CaptureCount; i++)
        {
            am.Group(i).Should().Be(em.Group(i), $"/{pattern}/ group {i} text");
            am.GroupSpan(i).Should().Be(em.GroupSpan(i), $"/{pattern}/ group {i} span");
        }

        // Named groups resolve to the same text via their JS index.
        foreach (var (name, idx) in expected.NamedCaptures)
        {
            am.Group(idx).Should().Be(em.Group(idx), $"/{pattern}/ named group '{name}'");
        }
    }
}
