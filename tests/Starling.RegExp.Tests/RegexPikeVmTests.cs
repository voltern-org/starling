// SPDX-License-Identifier: Apache-2.0

using AwesomeAssertions;
using Starling.Spec;

namespace Starling.RegExp.Tests;

/// <summary>
/// VM-level (no JS surface) coverage for <see cref="RegexPikeVm"/>.
/// Bypasses RegExp/RegExpCtor so failures pin to the matcher.
/// </summary>
[TestClass]
public class RegexPikeVmTests
{
    private static Starling.RegExp.RegexMatch? Run(string pattern, string flags, string input, int start = 0)
    {
        RegexFlagParser.TryParse(flags, out var f, out _);
        var re = CompiledRegex.Compile(pattern, f);
        return re.Exec(input, start);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-canonicalize-ch", "22.2.2.7.3 Canonicalize")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-wordcharacters", "22.2.2.9.4 WordCharacters")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regular-expressions-patterns", "B.1.2 Regular Expressions Patterns")]
    [SpecFact]
    [DataRow(@"\w", "\u0130a", RegexFlags.None, 1, 2)]
    [DataRow(@"[\w]", "\u0130a", RegexFlags.None, 1, 2)]
    [DataRow(@"[^\w]\b", "\u0130", RegexFlags.None, -1, -1)]
    [DataRow(@"a\B", "a\u0130", RegexFlags.None, -1, -1)]
    [DataRow(@"[\b]", "a\b", RegexFlags.None, 1, 2)]
    [DataRow(@"[\b]x", "a\bx", RegexFlags.None, 1, 3)]
    [DataRow(@"\\b", @"a\b", RegexFlags.None, 1, 3)]
    [DataRow(@"\bword\b", "a word here", RegexFlags.None, 2, 6)]
    [DataRow(@"[\x0\w]", "!a", RegexFlags.None, 1, 2)]
    [DataRow(@"[^\x0\w]", "!a", RegexFlags.None, 0, 1)]
    [DataRow(@"k", "\u212Ak", RegexFlags.IgnoreCase, 1, 2)]
    [DataRow(@"HELLO", "say hello", RegexFlags.IgnoreCase, 4, 9)]
    public void Word_characters_escapes_and_case_folding_follow_js_rules(string pattern, string input,
        RegexFlags flags, int start, int end)
    {
        var match = CompiledRegex.Compile(pattern, flags).Exec(input, 0);
        (match?.Start ?? -1).Should().Be(start);
        (match?.End ?? -1).Should().Be(end);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexpbuiltinexec", "22.2.7.2 RegExpBuiltinExec")]
    [SpecFact]
    public void Global_scans_skip_gaps_unless_sticky()
    {
        var bounds = new List<int>();
        var sticky = CompiledRegex.Compile(@"\d", RegexFlags.Sticky | RegexFlags.Global);
        sticky.ExecAll("12a34", 0, false, bounds);
        bounds.Should().Equal(0, 1, 1, 2);

        bounds.Clear();
        var words = CompiledRegex.Compile(@"\w+", RegexFlags.Global);
        words.ExecAll("  foo   bar baz ", 0, false, bounds);
        bounds.Should().Equal(2, 5, 8, 11, 12, 15);
    }

    [TestMethod]
    public void Literal_string_matches_at_first_occurrence()
    {
        var m = Run("foo", "", "abc foo bar");
        m.Should().NotBeNull();
        m!.Start.Should().Be(4);
        m.End.Should().Be(7);
        m.Group(0).Should().Be("foo");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexpbuiltinexec", "22.2.7.2 RegExpBuiltinExec")]
    [SpecFact]
    public void Earliest_start_wins_over_a_later_start_that_matches_first()
    {
        // "bc" from index 2 completes before "abcd" from index 1 does.
        var m = Run("bc|abcd", "", "xabcd");
        m!.Start.Should().Be(1);
        m.Group(0).Should().Be("abcd");

        Run("(b)|(a)bc", "", "xxabc")!.Group(2).Should().Be("a");
        Run("abc", "", "xab", start: 3).Should().BeNull();
        Run("a?", "", "xab", start: 3)!.Start.Should().Be(3);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexpbuiltinexec", "22.2.7.2 RegExpBuiltinExec")]
    [SpecFact]
    public void Search_skips_only_starts_that_cannot_match()
    {
        Run("\\b(?:k|dog)\\b", "ui", "x \u212A")!.Start.Should().Be(2);
        Run("\\b(?:fox|dog)\\b", "i", "the FOX")!.Start.Should().Be(4);
        Run("\\u{1F600}|z", "u", "a\uD83D\uDE00")!.Start.Should().Be(1);
        // Index 2 is inside the pair, so a u-mode search never starts there.
        Run("\\uDE00|z", "u", "x\uD83D\uDE00").Should().BeNull();
        Run("\\b(?:fox|dog)", "y", "a fox").Should().BeNull();
        Run("\\b(?:fox|dog)", "y", "a fox", start: 2)!.Start.Should().Be(2);
        Run("(?<=a)b|c", "", "xbab")!.Start.Should().Be(3);
        // A failed \b at index 2 must not hide the seed at the next candidate.
        Run("x??\\ba", "", "xxy-a")!.Start.Should().Be(4);
        Run("\u017F??\\ba", "iv", "S\u017F\u212A-a")!.Start.Should().Be(4);

        // The first separator belongs to a failed candidate that overlaps the match.
        Run(@"[\d-]-\d", "", "1--2")!.Start.Should().Be(1);
        Run(@"[\d-]-\d", "y", "1--2").Should().BeNull();
        Run(@"[\d-]-\d", "y", "1--2", start: 1)!.End.Should().Be(4);
        Run(@"[\d-]-\d", "", "1--2", start: 2).Should().BeNull();
        Run(@"[\s\S]-\d", "u", "😀-2")!.Start.Should().Be(0);
        Run(@"\bword\b", "", new string('x', 300) + "word word")!.Start.Should().Be(305);
        Run(@"aba\b", "", "ababa")!.Start.Should().Be(2);
        Run(@"\bword\b", "y", " word").Should().BeNull();
        Run(@"\bword\b", "y", " word", start: 1)!.End.Should().Be(5);
        Run(@"(x){0}\b(word)\b", "", "words word")!.Captures.ToArray().Should().Equal(6, 10, -1, -1, 6, 10);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-compiledisjunction", "22.2.2.3 Disjunction")]
    [SpecFact]
    public void Literal_alternatives_keep_priority_and_drop_failed_captures()
    {
        Run("\\b(?:fox|dog)\\b", "", "foxy dog")!.Start.Should().Be(5);
        Run("do|dog", "", "a dog")!.Group(0).Should().Be("do");
        var m = Run("(ab)\\b|a", "", "xabc");
        m!.Group(0).Should().Be("a");
        m.Group(1).Should().BeNull();
    }

    [TestMethod]
    public void Dot_matches_any_except_newline_unless_dotAll()
    {
        Run("a.b", "", "a\nb").Should().BeNull();
        Run("a.b", "s", "a\nb").Should().NotBeNull();
        Run("a.b", "", "axb")!.Group(0).Should().Be("axb");
    }

    [TestMethod]
    public void Anchors_start_and_end()
    {
        Run("^abc", "", "abcdef")!.Group(0).Should().Be("abc");
        Run("^abc", "", "xabcdef").Should().BeNull();
        Run("def$", "", "abcdef")!.Group(0).Should().Be("def");
        Run("def$", "", "abcdefx").Should().BeNull();
    }

    [TestMethod]
    public void Multiline_anchors_match_per_line()
    {
        Run("^foo$", "m", "hello\nfoo\nbar")!.Group(0).Should().Be("foo");
    }

    [TestMethod]
    public void Predefined_classes_match()
    {
        Run("\\d+", "", "abc123def")!.Group(0).Should().Be("123");
        Run("\\w+", "", "  hello!")!.Group(0).Should().Be("hello");
        Run("\\s+", "", "ab   cd")!.Group(0).Should().Be("   ");
        Run("\\D+", "", "12abc34")!.Group(0).Should().Be("abc");
    }

    [TestMethod]
    public void Character_classes_ranges_and_negation()
    {
        Run("[a-c]+", "", "xxabbcyz")!.Group(0).Should().Be("abbc");
        Run("[^0-9]+", "", "12abc34")!.Group(0).Should().Be("abc");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-repeatmatcher-abstract-operation", "22.2.2.3.1 RepeatMatcher")]
    [SpecFact]
    public void Greedy_runs_leave_a_separator_and_a_nonempty_suffix()
    {
        const string pattern = @"^[a-z]+@[a-z.]+\.[a-z.]+$";
        Run(pattern, "", "a@b.c.")!.Group(0).Should().Be("a@b.c.");
        Run(pattern, "", "a@b..")!.End.Should().Be(5);
        Run(pattern, "", "a@.c").Should().BeNull();
        Run(pattern, "", "a@b.").Should().BeNull();
        Run(pattern, "", "a@b.c!d").Should().BeNull();
        Run(pattern, "", "a@b.c", start: 1).Should().BeNull();
        Run(@"^[a.]+\.[a]+:[b]+$", "", "a.a:b")!.End.Should().Be(5);
        Run(@"^[a]+:[b]+$", "m", "!\na:b\n")!.Start.Should().Be(2);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-repeatmatcher-abstract-operation", "22.2.2.3.1 RepeatMatcher")]
    [SpecFact]
    public void Class_runs_preserve_greediness_and_position_constraints()
    {
        Run(@"\p{L}+", "u", "😀𐐀a!")!.Captures.ToArray().Should().Equal(2, 5);
        Run(@"[\p{L}--[a-z]]+", "v", "a𐐀Éb")!.Group(0).Should().Be("𐐀É");
        Run("[a-z]+", "iu", "Kat")!.Group(0).Should().Be("Kat");
        Run("[a-z]+", "y", "!cat").Should().BeNull();
        Run("[a-z]+", "y", "!cat", start: 1)!.Group(0).Should().Be("cat");
        Run(@"^[a-z]\d*$", "", "a").Should().NotBeNull();
        Run(@"^[a-z]\d*$", "", "a1\n").Should().BeNull();
        Run(@"^[a-z]\d*$", "m", "!\na1\n")!.Group(0).Should().Be("a1");
        Run("[a-z]+?", "", "ab")!.Group(0).Should().Be("a");
        Run("[a-z]+$", "", "a!b")!.Start.Should().Be(2);
        Run("[a-z]+z", "", "az")!.Group(0).Should().Be("az");

        var letters = new string('a', 300);
        Run("[a-z]+", "u", letters + "K!")!.End.Should().Be(300);
        Run("[a-z]+", "iu", letters + "K!")!.End.Should().Be(301);
        Run("^[a-z][a-z0-9]*$", "", letters + "9").Should().NotBeNull();
        Run("^[a-z][a-z0-9]*$", "", letters + "!").Should().BeNull();
    }

    [TestMethod]
    public void Alternation_matches_first_alternative()
    {
        Run("cat|dog|bird", "", "saw a dog yesterday")!.Group(0).Should().Be("dog");
    }

    [TestMethod]
    public void Greedy_and_lazy_quantifiers()
    {
        Run("a+", "", "aaaab")!.Group(0).Should().Be("aaaa");
        Run("a+?", "", "aaaab")!.Group(0).Should().Be("a");
        Run("a*", "", "bbb")!.Group(0).Should().Be("");
        Run("a{2}", "", "aaaab")!.Group(0).Should().Be("aa");
        Run("a{2,3}", "", "aaaaa")!.Group(0).Should().Be("aaa");
        Run("a{2,}", "", "aaaaa")!.Group(0).Should().Be("aaaaa");
    }

    [TestMethod]
    public void Capture_groups_record_spans()
    {
        var m = Run("(\\d+)-(\\d+)", "", "abc 12-345 xyz");
        m.Should().NotBeNull();
        m!.Group(0).Should().Be("12-345");
        m.Group(1).Should().Be("12");
        m.Group(2).Should().Be("345");
    }

    [TestMethod]
    public void Non_capturing_groups_dont_create_a_slot()
    {
        var re = CompiledRegex.Compile("(?:foo)(bar)", RegexFlags.None);
        var m = re.Exec("foobar", 0);
        m.Should().NotBeNull();
        m!.Group(1).Should().Be("bar");
    }

    [TestMethod]
    public void Named_capture_groups_round_trip()
    {
        var re = CompiledRegex.Compile("(?<y>\\d{4})-(?<m>\\d{2})", RegexFlags.None);
        re.NamedCaptures.Should().ContainKey("y");
        re.NamedCaptures.Should().ContainKey("m");
        var m = re.Exec("2024-01", 0);
        m!.Group(re.NamedCaptures["y"]).Should().Be("2024");
        m.Group(re.NamedCaptures["m"]).Should().Be("01");

        var mixed = CompiledRegex.Compile("(a)(?<mid>b)(c)", RegexFlags.None);
        mixed.CaptureCount.Should().Be(3);
        mixed.NamedCaptures["mid"].Should().Be(2);
    }

    [TestMethod]
    public void Backreferences_match_prior_capture()
    {
        Run("(.)\\1", "", "aab")!.Group(0).Should().Be("aa");
        Run("(.)\\1", "", "abc").Should().BeNull();
    }

    [TestMethod]
    public void Positive_and_negative_lookahead()
    {
        Run("foo(?=bar)", "", "foobar")!.Group(0).Should().Be("foo");
        Run("foo(?=bar)", "", "foobaz").Should().BeNull();
        Run("foo(?!bar)", "", "foobaz")!.Group(0).Should().Be("foo");
        Run("foo(?!bar)", "", "foobar").Should().BeNull();
    }

    [TestMethod]
    public void Positive_and_negative_lookbehind()
    {
        Run("(?<=\\$)\\d+", "", "$42")!.Group(0).Should().Be("42");
        Run("(?<=\\$)\\d+", "", "#42").Should().BeNull();
        Run("(?<!\\$)\\d+", "", "#42")!.Group(0).Should().Be("42");
    }

    [TestMethod]
    public void Sticky_flag_anchors_at_start_position()
    {
        var re = CompiledRegex.Compile("foo", RegexFlags.Sticky);
        re.Exec("foobar", 0).Should().NotBeNull();
        re.Exec("foobar", 3).Should().BeNull();
    }

    [TestMethod]
    public void Case_insensitivity()
    {
        Run("abc", "i", "ABCDE")!.Group(0).Should().Be("ABC");
        Run("[a-z]+", "i", "XYZ")!.Group(0).Should().Be("XYZ");
    }

    [TestMethod]
    public void Word_boundaries()
    {
        Run("\\bfoo\\b", "", "foo bar")!.Group(0).Should().Be("foo");
        Run("\\bfoo\\b", "", "barfoobaz").Should().BeNull();
        Run("\\Bfoo\\B", "", "barfoobaz")!.Group(0).Should().Be("foo");
    }

    [TestMethod]
    public void Escaped_specials_match_literal_text()
    {
        Run("a\\.b", "", "a.b")!.Group(0).Should().Be("a.b");
        Run("a\\.b", "", "axb").Should().BeNull();
        Run("\\(\\)", "", "()")!.Group(0).Should().Be("()");
    }

    [TestMethod]
    public void Pathological_input_runs_in_linear_time()
    {
        // Pike VM is linear; classic backtracking PCRE engines would be
        // exponential in n on this. We just want a fast null result.
        var input = new string('a', 30);
        var m = Run("a*a*a*a*a*b", "", input);
        m.Should().BeNull();
    }

    [TestMethod]
    public void Invalid_pattern_throws_syntax_exception()
    {
        var act = () => CompiledRegex.Compile("[a-", RegexFlags.None);
        act.Should().Throw<RegexSyntaxException>();
    }

    [TestMethod]
    public void Unicode_property_escape_letter_matches_in_class()
    {
        Run("\\p{Letter}+", "u", "abc 123")!.Group(0).Should().Be("abc");
    }

    [TestMethod]
    public void Hex_and_unicode_escapes_decode()
    {
        Run("\\x41", "", "A")!.Group(0).Should().Be("A");
        Run("\\u0041", "", "A")!.Group(0).Should().Be("A");
    }

    [TestMethod]
    public void SlowMatcher_googleClosure_uri_regex_on_long_input_does_not_overflow_native_stack()
    {
        // Google Closure's goog.uri.utils.split URL parser. The `(?=...)` lookahead
        // forces HasBackrefOrLookaround → slow recursive matcher. On a long uniform
        // payload (e.g. Google's `am=AAAA...` xjs URLs, ~2 KB) the recursive Split
        // at RegexPikeVm.cs:311 backtracks one character at a time, recursing once
        // per char and blowing the native stack. Real crash repro: loading
        // https://www.google.com via the headless renderer.
        const string pattern =
            "^(?:([^:/?#.]+):)?(?://(?:([^\\/?#]*)@)?([^\\/?#]*?)" +
            "(?::([0-9]+))?(?=[\\/?#]|$))?([^?#]+)?(?:\\?([^#]*))?(?:#([\\s\\S]*))?$";
        var input = "/" + new string('A', 2000);

        Exception? failure = null;
        var worker = new System.Threading.Thread(() =>
        {
            try { Run(pattern, "", input); }
            catch (Exception ex) { failure = ex; }
        }, maxStackSize: 256 * 1024);
        worker.Start();
        worker.Join();

        failure.Should().BeNull();
    }

    [TestMethod]
    public void AddThread_split_chain_does_not_overflow_native_stack()
    {
        // Each (?:|a) compiles to Split(jmp-to-next, char). The Arg1 path
        // (empty branch) flows directly into the next Split, so the
        // epsilon-closure walk that AddThread performs recurses once per
        // group. Pre-fix AddThread used true recursion on the Arg1 branch,
        // overflowing the native stack on long chains. Run on a small-stack
        // worker so the regression is caught regardless of the main test
        // thread's stack.
        const int reps = 8000;
        var sb = new System.Text.StringBuilder(reps * 6);
        for (var i = 0; i < reps; i++)
        {
            sb.Append("(?:|a)");
        }

        var pattern = sb.ToString();

        RegexMatch? result = null;
        Exception? failure = null;
        var worker = new System.Threading.Thread(() =>
        {
            try { result = Run(pattern, "", ""); }
            catch (Exception ex) { failure = ex; }
        }, maxStackSize: 256 * 1024);
        worker.Start();
        worker.Join();

        failure.Should().BeNull();
        result.Should().NotBeNull();
        result!.Group(0).Should().Be("");
    }

    private const string CompileAtomUrl = "https://tc39.es/ecma262/#sec-compileatom";

    [Spec("ecma262", CompileAtomUrl, "22.2.2.7 CompileAtom")]
    [SpecFact]
    public void Named_backreference_reads_the_participating_duplicate_group()
    {
        Run("(?:(?<a>x)|(?<a>y))\\k<a>", "", "yy")!.Group(0).Should().Be("yy");
        Run("(?:(?<a>x)|(?<a>y))\\k<a>", "", "yx").Should().BeNull();
    }

    [Spec("ecma262", CompileAtomUrl, "22.2.2.7 CompileAtom")]
    [SpecFact]
    public void Modifier_groups_scope_their_flags_to_their_body()
    {
        Run("(?i:a)b", "", "Ab").Should().NotBeNull();
        Run("(?i:a)b", "", "AB").Should().BeNull();
        Run("(?-i:a)b", "i", "aB").Should().NotBeNull();
        Run("(?-i:a)b", "i", "Ab").Should().BeNull();
        Run("(?m:^b)", "", "a\nb").Should().NotBeNull();
        Run("(?s:a.b)", "", "a\nb").Should().NotBeNull();
        Run("a(?-s:.)b", "s", "a\nb").Should().BeNull();
        Run("(?i:(a)\\1)", "", "aA").Should().NotBeNull();
        Run("(?i:(a))\\1", "", "aA").Should().BeNull();
        Run("(a)(?-i:\\1)", "i", "aA").Should().BeNull();
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-backreference-matcher", "22.2.2.7.2 BackreferenceMatcher")]
    [SpecFact]
    public void Unicode_backreference_does_not_match_half_of_a_surrogate_pair()
    {
        Run("foo(.+)bar\\1", "u", "foo\uD834bar\uD834\uDC00").Should().BeNull();
        Run("foo(.+)bar\\1", "u", "foo\uD834bar\uD834A")!.Group(0).Should().Be("foo\uD834bar\uD834");
        Run("(?<=\\1(.+))bar", "u", "\uD834\uDC00\uDC00bar").Should().BeNull();
        Run("foo(.+)bar\\1", "", "foo\uD834bar\uD834\uDC00")!.Group(0).Should().Be("foo\uD834bar\uD834");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-canonicalize-ch", "22.2.2.7.3 Canonicalize")]
    [SpecFact]
    public void Case_insensitive_classes_match_characters_with_the_same_canonical_value()
    {
        // Under u, simple case folding: U+1FD3 and U+0390 fold together, and
        // so do U+FB05 and U+FB06, in either direction.
        Run("[\u0390]", "ui", "\u1FD3").Should().NotBeNull();
        Run("[\u1FD3]", "ui", "\u0390").Should().NotBeNull();
        Run("[\uFB05]", "ui", "\uFB06").Should().NotBeNull();
        Run("[k]", "ui", "\u212A").Should().NotBeNull();
        Run("[\u212A]", "ui", "k").Should().NotBeNull();

        // Without u, toUppercase: U+212A KELVIN SIGN is its own uppercase, and
        // U+1F80 keeps itself because its full uppercase is two characters.
        Run("[k]", "i", "\u212A").Should().BeNull();
        Run("[\u1F80]", "i", "\u1F88").Should().BeNull();
        Run("[\u00E0]", "i", "\u00C0").Should().NotBeNull();
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-compiletocharset", "22.2.2.9 CompileToCharSet")]
    [SpecFact]
    public void A_complemented_escape_in_a_class_covers_astral_code_points()
    {
        Run("[\\p{Hex}\\P{Hex}]", "u", "\U0001D306")!.Group(0).Should().Be("\U0001D306");
        Run("[a\\D]", "u", "\U0001D306")!.Group(0).Should().Be("\U0001D306");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-wordcharacters", "22.2.2.9.4 WordCharacters")]
    [SpecFact]
    public void Word_escapes_in_a_class_include_the_folded_word_characters_under_unicode_ignore_case()
    {
        foreach (var flags in new[] { "ui", "vi" })
        {
            Run("[\\W]", flags, "S").Should().BeNull(flags);
            Run("[\\W]", flags, "\u017F").Should().BeNull(flags);
            Run("[^\\W]", flags, "\u212A").Should().NotBeNull(flags);
            Run("[\\W]", flags, "\u0130").Should().NotBeNull(flags);
        }

        Run("[\\W]", "i", "\u017F").Should().NotBeNull();
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-compiletocharset", "22.2.2.9 CompileToCharSet")]
    [SpecFact]
    public void Class_set_operands_fold_before_complement_and_subtraction_under_v_with_i()
    {
        Run("[\\P{ASCII}]", "vi", "k").Should().BeNull();
        Run("[[\u212A]--[k]]", "vi", "k").Should().BeNull();
        Run("[^\\P{ASCII}]", "vi", "\u212A").Should().NotBeNull();
        Run("[[a-z]&&[\u212A]]", "vi", "K").Should().NotBeNull();

        // Under u the complement comes first, so U+212A in it matches k.
        Run("[\\P{ASCII}]", "ui", "k").Should().NotBeNull();
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-compiletocharset", "22.2.2.9 CompileToCharSet")]
    [SpecFact]
    public void Class_set_operations_apply_to_properties_of_strings()
    {
        const string Be = "\U0001F1E7\U0001F1EA";
        const string Fr = "\U0001F1EB\U0001F1F7";
        Run("^[\\p{RGI_Emoji}&&\\q{" + Be + "|x}]$", "v", Be).Should().NotBeNull();
        Run("^[\\p{RGI_Emoji}&&\\q{" + Be + "|x}]$", "v", "x").Should().BeNull();
        Run("^[\\p{RGI_Emoji}--\\q{" + Be + "}]$", "v", Fr).Should().NotBeNull();
        Run("^[\\p{RGI_Emoji}--\\q{" + Be + "}]$", "v", Be).Should().BeNull();
        Run("^[\\q{" + Be + "|ab}--\\p{RGI_Emoji}]$", "v", Be).Should().BeNull();
        Run("^[\\q{" + Be + "|ab}--\\p{RGI_Emoji}]$", "v", "ab").Should().NotBeNull();
        Run("^[\\p{RGI_Emoji}--\\p{RGI_Emoji_Flag_Sequence}]$", "v", "\U0001F600").Should().NotBeNull();
        Run("^[\\p{RGI_Emoji}--\\p{RGI_Emoji_Flag_Sequence}]$", "v", Be).Should().BeNull();

        // A nested operation inside another one runs its check in the other direction.
        Run("^[\\p{RGI_Emoji}&&[\\p{RGI_Emoji_Flag_Sequence}--\\q{" + Be + "}]]$", "v", Fr).Should().NotBeNull();
        Run("^[\\p{RGI_Emoji}&&[\\p{RGI_Emoji_Flag_Sequence}--\\q{" + Be + "}]]$", "v", Be).Should().BeNull();

        // A property of strings after the first union operand is kept.
        Run("^[a\\p{RGI_Emoji_Flag_Sequence}]$", "v", Be).Should().NotBeNull();
        Run("(a)[\\p{RGI_Emoji}&&\\q{" + Be + "}](b)", "v", "a" + Be + "b")!.Group(2).Should().Be("b");

        // A set operation whose result cannot contain strings stays a set of
        // characters: it keeps the longest-member order and may be complemented.
        Run("[[a--\\p{RGI_Emoji}]\\q{ab}]", "v", "ab")!.Group(0).Should().Be("ab");
        Run("[[\\q{}--\\p{RGI_Emoji}]a]", "v", "a")!.Group(0).Should().Be("a");
        var captures = Run("(x)[[a--\\p{RGI_Emoji}]\\q{ab}](y)", "v", "xaby")!;
        captures.Group(0).Should().Be("xaby");
        captures.Group(2).Should().Be("y");
        Run("[[^a--\\p{RGI_Emoji}]]", "v", "a").Should().BeNull();
        Run("[^a--\\p{RGI_Emoji}]", "v", "a").Should().BeNull();
        Run("[^\\p{RGI_Emoji}&&a]", "v", "a")!.Group(0).Should().Be("a");
        Run("^[\\p{RGI_Emoji}&&[\u231A\\q{ab}]]$", "v", "\u231A").Should().NotBeNull();
        Run("^[[\u231Ab]--\\p{RGI_Emoji}]$", "v", "\u231A").Should().BeNull();
        Run("^[[\u231Ab]--\\p{RGI_Emoji}]$", "v", "b").Should().NotBeNull();

        // Members of a property of strings and explicit strings match longest
        // first together, and backtracking then tries the shorter ones.
        const string Family = "\U0001F468\u200D\U0001F469\u200D\U0001F467";
        const string Couple = "\U0001F468\u200D\U0001F469";
        const string Flags = "[[\\p{RGI_Emoji_Flag_Sequence}--\\q{" + Be + "}]\\q{" + Fr + "a}]";
        Run(Flags, "v", Fr + "a")!.Group(0).Should().Be(Fr + "a");
        Run(Flags + "a", "v", Fr + "a")!.Group(0).Should().Be(Fr + "a");
        Run("[[\\p{RGI_Emoji}--\\q{" + Be + "}]\\q{" + Couple + "}]", "v", Family)!.Group(0).Should().Be(Family);
        Run("[[\\p{RGI_Emoji}--\\q{" + Be + "}]\\q{" + Couple + "}]\u200D\U0001F467", "v", Family)!.Group(0).Should().Be(Family);
        Run("[\\p{RGI_Emoji_Flag_Sequence}\\q{" + Fr + "ab|" + Fr + "a}]", "v", Fr + "ab")!.Group(0).Should().Be(Fr + "ab");

        // A count above the unroll budget runs the check on the backtracking matcher.
        var counted = Run("(?:[\\p{RGI_Emoji_Flag_Sequence}--\\q{" + Be + "}]){0,2000}x", "v", Fr + Be + "x")!;
        counted.Start.Should().Be(8);
        counted.Group(0).Should().Be("x");
        Run("(?:[\\p{RGI_Emoji_Flag_Sequence}--\\q{" + Be + "}]){0,2000}x", "v", Fr + Fr + "x")!.Group(0).Should().Be(Fr + Fr + "x");
        Run("(?:[\\p{RGI_Emoji}&&\\q{" + Be + "|ab}]){2,2000}x", "v", Be + Be + "x")!.Start.Should().Be(0);
        Run("(?:[\\p{RGI_Emoji}&&\\q{" + Be + "|ab}]){2,2000}x", "v", Be + Fr + "x").Should().BeNull();
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-compiletocharset", "22.2.2.9 CompileToCharSet")]
    [SpecFact]
    public void Class_strings_fold_under_v_with_i_and_keep_the_empty_string()
    {
        Run("^[\\q{ABC}&&\\q{abc}]$", "vi", "aBc").Should().NotBeNull();
        Run("^[\\q{ABC|x}--\\q{abc}]$", "vi", "abc").Should().BeNull();
        Run("^[\\q{ABC|x}--\\q{abc}]$", "vi", "x").Should().NotBeNull();

        Run("^[\\q{}]$", "v", "").Should().NotBeNull();
        Run("^[\\q{|a}&&\\q{}]$", "v", "").Should().NotBeNull();
        Run("^[\\q{a|}--\\q{}]$", "v", "").Should().BeNull();
        Run("[\\q{a|}]", "v", "a")!.Group(0).Should().Be("a");
    }

    [TestMethod]
    public void ExecSpans_writes_the_captures_of_Exec_and_leaves_the_buffer_on_failure()
    {
        var pike = CompiledRegex.Compile("(\\w+)@(\\w+)?\\.com", RegexFlags.None);
        var spans = new int[6];
        pike.ExecSpans("x@.com a@b.com", 0, spans).Should().BeTrue();
        spans.Should().Equal(0, 6, 0, 1, -1, -1);
        pike.ExecSpans("x@.com a@b.com", 6, spans).Should().BeTrue();
        spans.Should().Equal(7, 14, 7, 8, 9, 10);
        pike.Exec("x@.com a@b.com", 6)!.Captures.ToArray().Should().Equal(spans);

        pike.ExecSpans("x@.com a@b.com", 15, spans).Should().BeFalse();
        pike.ExecSpans("no mail", 0, spans).Should().BeFalse();
        spans.Should().Equal(7, 14, 7, 8, 9, 10);

        var sequence = CompiledRegex.Compile(@"(x){0}((\d{2})-\d)", RegexFlags.None);
        var pairs = new int[8];
        sequence.ExecSpans("12-x34-5", 0, pairs).Should().BeTrue();
        pairs.Should().Equal(4, 8, -1, -1, 4, 8, 4, 6);
        sequence.ExecSpans("67-x", 0, pairs).Should().BeFalse();
        pairs.Should().Equal(4, 8, -1, -1, 4, 8, 4, 6);

        var backtrack = CompiledRegex.Compile("(\\w)\\1", RegexFlags.Sticky);
        var two = new int[] { 9, 9, 9, 9, 9 };
        backtrack.ExecSpans("ab cc", 3, two).Should().BeTrue();
        two.Should().Equal(3, 5, 3, 4, 9);
        backtrack.ExecSpans("ab cc", 0, two).Should().BeFalse();
        two.Should().Equal(3, 5, 3, 4, 9);

        var act = () => pike.ExecSpans("a@b.com", 0, new int[5]);
        act.Should().Throw<ArgumentException>();
    }

    [TestMethod]
    public void Step_budget_stops_exponential_backtracking_and_leaves_later_runs_unbounded()
    {
        var re = CompiledRegex.Compile("^(?:(?=(a+)+$)a+)$", RegexFlags.UnicodeSets);
        var hostile = new string('a', 40) + "!";

        var act = () => re.Exec(hostile, 0, 100_000);

        act.Should().Throw<RegexStepLimitException>();
        re.Exec("aaaa", 0)!.Group(0).Should().Be("aaaa");
    }
}
