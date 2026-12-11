using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;
namespace Starling.Js.Tests.Intrinsics;

/// <summary>JS-surface tests for the RegExp intrinsic + String.prototype regex paths.</summary>
[TestClass]
public class RegExpTests
{
    [TestMethod]
    public void Construct_with_pattern_and_flags()
    {
        Run("var r = new RegExp('abc', 'gi'); r.source;").AsString.Should().Be("abc");
        Run("var r = new RegExp('abc', 'gi'); r.flags;").AsString.Should().Be("gi");
        Run("var r = new RegExp('abc', 'gi'); r.global;").AsBool.Should().BeTrue();
        Run("var r = new RegExp('abc', 'gi'); r.ignoreCase;").AsBool.Should().BeTrue();
        Run("var r = new RegExp('abc', 'gi'); r.multiline;").AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void Duplicate_flags_throw_syntax_error()
    {
        var act = () => Run("new RegExp('a', 'gg');");
        act.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void Invalid_pattern_throws_syntax_error()
    {
        var act = () => Run("new RegExp('[a-');");
        act.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void Test_returns_boolean()
    {
        Run("new RegExp('foo').test('foobar');").AsBool.Should().BeTrue();
        Run("new RegExp('foo').test('barbaz');").AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void Run_returns_array_with_index_and_input()
    {
        Run("var r = new RegExp('(\\\\d+)-(\\\\d+)'); var m = r.exec('abc 12-34 xyz'); m[0];").AsString.Should().Be("12-34");
        Run("var r = new RegExp('(\\\\d+)-(\\\\d+)'); var m = r.exec('abc 12-34 xyz'); m[1];").AsString.Should().Be("12");
        Run("var r = new RegExp('(\\\\d+)-(\\\\d+)'); var m = r.exec('abc 12-34 xyz'); m[2];").AsString.Should().Be("34");
        Run("var r = new RegExp('(\\\\d+)-(\\\\d+)'); var m = r.exec('abc 12-34 xyz'); m.index;").AsNumber.Should().Be(4);
        Run("var r = new RegExp('(\\\\d+)-(\\\\d+)'); var m = r.exec('abc 12-34 xyz'); m.input;").AsString.Should().Be("abc 12-34 xyz");
    }

    [TestMethod]
    public void Run_no_match_returns_null()
    {
        Run("new RegExp('foo').exec('bar');").IsNull.Should().BeTrue();
    }

    [TestMethod]
    public void Named_groups_appear_on_groups_object()
    {
        Run("var r = new RegExp('(?<year>\\\\d{4})-(?<month>\\\\d{2})'); r.exec('2024-01').groups.year;").AsString.Should().Be("2024");
        Run("var r = new RegExp('(?<year>\\\\d{4})-(?<month>\\\\d{2})'); r.exec('2024-01').groups.month;").AsString.Should().Be("01");
    }

    [TestMethod]
    public void Backreference_matches_repeated_chars()
    {
        Run("new RegExp('(.)\\\\1').test('aa');").AsBool.Should().BeTrue();
        Run("new RegExp('(.)\\\\1').test('ab');").AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void Lookaheads_constrain_matches()
    {
        Run("new RegExp('foo(?=bar)').test('foobar');").AsBool.Should().BeTrue();
        Run("new RegExp('foo(?=bar)').test('foobaz');").AsBool.Should().BeFalse();
        Run("new RegExp('foo(?!bar)').test('foobaz');").AsBool.Should().BeTrue();
        Run("new RegExp('foo(?!bar)').test('foobar');").AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void IgnoreCase_flag_folds_letters()
    {
        Run("new RegExp('abc', 'i').test('ABC');").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Multiline_anchors_match_per_line()
    {
        Run("new RegExp('^foo$', 'm').test('hello\\nfoo');").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void DotAll_flag_makes_dot_match_newline()
    {
        Run("new RegExp('a.b', 's').test('a\\nb');").AsBool.Should().BeTrue();
        Run("new RegExp('a.b').test('a\\nb');").AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void Global_flag_advances_lastIndex()
    {
        Run("var r = new RegExp('a', 'g'); r.exec('aaa'); r.lastIndex;").AsNumber.Should().Be(1);
        Run("var r = new RegExp('a', 'g'); r.exec('aaa'); r.exec('aaa'); r.lastIndex;").AsNumber.Should().Be(2);
    }

    [TestMethod]
    public void Repeated_construction_returns_independent_objects()
    {
        Run(@"var a = new RegExp('a', 'g'), b = new RegExp('a', 'g');
              a.exec('aaa'); a.exec('aaa');
              [a !== b, a.lastIndex, b.lastIndex, b.exec('aaa').index, b.lastIndex].join();")
            .AsString.Should().Be("true,2,0,0,1");
        Run("[new RegExp('a').test('A'), new RegExp('a', 'i').test('A'), new RegExp('a', 'y').test('ba'), new RegExp('a').flags].join();")
            .AsString.Should().Be("false,true,false,");
        Run(@"[0, 1].map(function () {
                  try { new RegExp('[a-'); return 'no error'; } catch (e) { return e.name + ':' + e.message; } }).join('|');")
            .AsString.Should().Be("SyntaxError:Invalid regular expression: /[a-/: Unterminated character class|SyntaxError:Invalid regular expression: /[a-/: Unterminated character class");
    }

    [TestMethod]
    public void Sticky_flag_only_matches_at_lastIndex()
    {
        Run("var r = new RegExp('foo', 'y'); r.lastIndex = 3; r.test('barfoo');").AsBool.Should().BeTrue();
        Run("var r = new RegExp('foo', 'y'); r.lastIndex = 0; r.test('barfoo');").AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void ToString_is_generic_and_reads_source_and_flags_properties()
    {
        Run("/./['toString'].call({});").AsString.Should().Be("/undefined/undefined");
        Run("/./['toString'].call({ source: 'a', flags: 'b' });").AsString.Should().Be("/a/b");
    }

    [TestMethod]
    public void ToString_with_real_RegExp_instance_uses_source_and_flags()
    {
        Run("/./['toString'].call(/test/g);").AsString.Should().Be("/test/g");
    }

    [TestMethod]
    public void Source_escapes_constructor_slashes_and_line_terminators()
    {
        Run("new RegExp('/').source;").AsString.Should().Be("\\/");
        Run("new RegExp('[/]').source;").AsString.Should().Be("[/]");
        Run("new RegExp('\\n').source;").AsString.Should().Be("\\n");
        Run("new RegExp('\\r').source;").AsString.Should().Be("\\r");
        Run("new RegExp('\\u2028').source;").AsString.Should().Be("\\u2028");
        Run("new RegExp('\\u2029').source;").AsString.Should().Be("\\u2029");
    }

    [TestMethod]
    public void Source_preserves_literal_slash_escapes()
    {
        Run(@"/\/\//.source;").AsString.Should().Be("\\/\\/");
        Run(@"/\/\//.toString();").AsString.Should().Be("/\\/\\//");
    }

    [TestMethod]
    public void Empty_pattern_source_is_non_capturing_group()
    {
        Run("new RegExp().source;").AsString.Should().Be("(?:)");
        Run("new RegExp().toString();").AsString.Should().Be("/(?:)/");
    }

    // ---------------- String back-fills ----------------

    [TestMethod]
    public void StringMatch_with_global_regex_returns_all_matches()
    {
        var arr = Run("var a = 'hello'.match(new RegExp('l', 'g')); a[0] + a[1] + a.length;");
        arr.AsString.Should().Be("ll2");
    }

    [TestMethod]
    public void StringMatch_with_non_global_regex_returns_single_match_array()
    {
        Run("'hello'.match(new RegExp('l'))[0];").AsString.Should().Be("l");
    }

    [TestMethod]
    public void StringReplace_uses_regex_capture_in_substitution()
    {
        Run("'abc123'.replace(new RegExp('(\\\\d+)'), '[$1]');").AsString.Should().Be("abc[123]");
    }

    [TestMethod]
    public void StringReplace_with_global_regex_replaces_all()
    {
        Run("'a-b-c'.replace(new RegExp('-', 'g'), '_');").AsString.Should().Be("a_b_c");
    }

    [TestMethod]
    public void StringReplaceAll_with_global_regex_replaces_all()
    {
        Run("'a-b-c'.replaceAll(new RegExp('-', 'g'), '_');").AsString.Should().Be("a_b_c");
    }

    [TestMethod]
    public void StringReplaceAll_with_non_global_regex_throws()
    {
        var act = () => Run("'a-b-c'.replaceAll(new RegExp('-'), '_');");
        act.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void StringSearch_returns_first_match_index()
    {
        Run("'foo'.search(new RegExp('o'));").AsNumber.Should().Be(1);
        Run("'foo'.search(new RegExp('x'));").AsNumber.Should().Be(-1);
    }

    [TestMethod]
    public void StringReplace_with_function_replacer()
    {
        Run("'foo bar baz'.replace(new RegExp('\\\\b(\\\\w)', 'g'), function(c) { return c.toUpperCase(); });")
            .AsString.Should().Be("Foo Bar Baz");
    }

    [TestMethod]
    public void StringSplit_with_regex_preserves_captures()
    {
        Run("var a = 'a1b2c'.split(new RegExp('(\\\\d)')); a.length;").AsNumber.Should().Be(5);
        Run("var a = 'a1b2c'.split(new RegExp('(\\\\d)')); a[0] + a[1] + a[2] + a[3] + a[4];").AsString.Should().Be("a1b2c");
    }

    [TestMethod]
    public void Match_with_string_pattern_wraps_in_regex()
    {
        Run("'hello'.match('l')[0];").AsString.Should().Be("l");
    }

    [TestMethod]
    public void Match_global_empty_alternative_advances_without_infinite_loop()
    {
        Run("var m = 'x'.match(/|/g); m.length + ':' + JSON.stringify(m);")
            .AsString.Should().Be("2:[\"\",\"\"]");
    }

    // ---------------- matchAll iterator (B4-1-followup-b) ----------------

    [TestMethod]
    public void MatchAll_returns_iterator_spreadable_to_two_matches()
    {
        Run("[...'abc abc'.matchAll(new RegExp('[a-z]+', 'g'))].length;").AsNumber.Should().Be(2);
    }

    [TestMethod]
    public void MatchAll_iterator_yields_match_arrays_with_groups()
    {
        Run("var r=[]; for (var m of 'a1b2'.matchAll(new RegExp('(\\\\w)(\\\\d)', 'g'))) r.push(m[1]+m[2]); r.join(',');")
            .AsString.Should().Be("a1,b2");
    }

    [TestMethod]
    public void MatchAll_iterator_next_callable_directly()
    {
        Run("var it = 'abc'.matchAll(new RegExp('[a-z]', 'g')); it.next().value[0];")
            .AsString.Should().Be("a");
    }

    [TestMethod]
    public void MatchAll_iterator_is_self_iterable_via_symbol_iterator()
    {
        Run("var it = 'ab'.matchAll(new RegExp('.', 'g')); it[Symbol.iterator]() === it;")
            .AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void MatchAll_spread_collects_match_arrays_in_order()
    {
        Run("var ms = [...'hello'.matchAll(new RegExp('l', 'g'))]; ms[0][0];").AsString.Should().Be("l");
        Run("var ms = [...'hello'.matchAll(new RegExp('l', 'g'))]; ms.length;").AsNumber.Should().Be(2);
    }

    [TestMethod]
    public void MatchAll_throws_when_regex_not_global()
    {
        Action act = () => Run("'abc'.matchAll(new RegExp('a'));");
        act.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void MatchAll_result_is_not_array()
    {
        // Pin the iterator-shape regression: Array.isArray must be false now.
        Run("Array.isArray('a'.matchAll(new RegExp('a', 'g')));").AsBool.Should().BeFalse();
    }

    // ----- Annex B §B.1.2: lone { } ] are literals in non-Unicode mode -----

    [TestMethod]
    public void Lone_brace_is_a_literal_without_u_flag()
    {
        // Real-world bundles (e.g. google.com's) embed a bare '{' that isn't a
        // valid quantifier; it must match literally rather than throw.
        Run("/{/.test('a{b');").AsBool.Should().BeTrue();
        Run("new RegExp('{').test('{');").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Stray_close_brace_and_bracket_are_literals_without_u_flag()
    {
        Run("/a}b/.test('a}b');").AsBool.Should().BeTrue();
        Run("/a]b/.test('a]b');").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Incomplete_quantifier_brace_is_literal()
    {
        // `a{2` — `{` doesn't open a valid quantifier, so it's a literal run.
        Run("/a{2/.test('a{2');").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Lone_brace_is_a_syntax_error_under_u_flag()
    {
        var act = () => Run("new RegExp('{', 'u').test('{');");
        act.Should().Throw<JsThrow>();
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-advancestringindex", "22.2.7.3 AdvanceStringIndex")]
    [SpecFact]
    public void MatchAll_empty_unicode_global_advances_by_code_point()
    {
        Run("var a = [...'\\uD83D\\uDE00'.matchAll(/(?:)/gu)]; a.length + ':' + a[0].index + ',' + a[1].index;")
            .AsString.Should().Be("2:0,2");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-advancestringindex", "22.2.7.3 AdvanceStringIndex")]
    [SpecFact]
    public void Replace_empty_unicode_global_advances_by_code_point()
        => Run("'\\uD83D\\uDE00'.replace(/(?:)/gu, '|');").AsString.Should().Be("|\uD83D\uDE00|");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexpexec", "22.2.7.1 RegExpExec")]
    [SpecFact]
    public void Proxy_prototype_sees_only_exec_get()
        => Run("""
            var log = [];
            function rx() {
                var r = /a/g;
                Object.setPrototypeOf(r, new Proxy(RegExp.prototype, {
                    get: function (t, k, rc) { if (k === 'exec') { log.push('get'); } return Reflect.get(t, k, rc); },
                    getOwnPropertyDescriptor: function (t, k) { log.push('gopd ' + k); return Reflect.getOwnPropertyDescriptor(t, k); }
                }));
                return r;
            }
            [rx().test('a'), 'a'.replace(rx(), 'b'), log.join()].join(';');
            """).AsString.Should().Be("true;b;get,get,get");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp.prototype.test", "22.2.6.16 RegExp.prototype.test")]
    [SpecFact]
    public void Test_and_exec_see_exec_replaced_after_warm_calls()
        => Run("""
            var r = /a/g, out = [];
            function run() { r.lastIndex = 0; return r.test('a') + '/' + (r.exec('a') === null) + '/' + r.lastIndex; }
            for (var i = 0; i < 2000; i++) { run(); }
            out.push(run());
            var builtin = RegExp.prototype.exec;
            RegExp.prototype.exec = function () { return null; };
            out.push(run());
            delete RegExp.prototype.exec;
            try { run(); } catch (e) { out.push(e.constructor.name); }
            RegExp.prototype.exec = builtin;
            out.push(run());
            out.join(';');
            """).AsString.Should().Be("true/true/0;false/true/0;TypeError;true/true/0");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp.prototype-@@split", "22.2.6.14 RegExp.prototype [ @@split ]")]
    [SpecFact]
    public void Split_empty_unicode_separator_does_not_split_surrogate_pair()
        => Run("'\\uD83D\\uDE00'.split(/(?:)/u).length;").AsNumber.Should().Be(1);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexpunicodeescape-sequence", "22.2.1 RegExp UnicodeEscapeSequence")]
    [SpecFact]
    public void Unicode_fixed_surrogate_escape_pair_matches_as_code_point()
        => Run("new RegExp('\\\\uD83D\\\\uDE00', 'u').test('\\uD83D\\uDE00');").AsBool.Should().BeTrue();

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-unicodematchproperty-p", "22.2.1 RegExp Unicode mode")]
    [SpecFact]
    public void Named_backreference_to_unicode_escape_pair_matches_as_code_point()
        => Run("new RegExp('(?<x>\\\\uD83D\\\\uDE00)\\\\k<x>', 'u').test('\\uD83D\\uDE00\\uD83D\\uDE00');")
            .AsBool.Should().BeTrue();

    private const string RepeatMatcherUrl = "https://tc39.es/ecma262/#sec-runtime-semantics-repeatmatcher-abstract-operation";

    [Spec("ecma262", RepeatMatcherUrl, "22.2.2.3.1 RepeatMatcher")]
    [SpecFact]
    public void Nested_counted_quantifiers_match()
    {
        Run("/(?:(?:(?:a{1,100}){1,100}){1,100}){1,100}x/.exec('aaaax')[0];").AsString.Should().Be("aaaax");
        Run("/(?:(?:(?:a{1,100}){1,100}){1,100}){1,100}x/.test('aaa');").AsBool.Should().BeFalse();
    }

    // Counts this large compile as a counted loop; the u flag keeps the
    // pattern off the .NET backend.
    [Spec("ecma262", RepeatMatcherUrl, "22.2.2.3.1 RepeatMatcher")]
    [SpecFact]
    public void Counted_loop_honors_min_max_and_greediness()
    {
        Run("/a{2,3000}/u.exec('aaaaa')[0];").AsString.Should().Be("aaaaa");
        Run("/a{2,3000}?b/u.exec('aaab')[0];").AsString.Should().Be("aaab");
        Run("/a{2,3000}?/u.exec('aaaaa')[0];").AsString.Should().Be("aa");
        Run("/^(?:a{2,3000}|b){3}$/u.test('aabaa');").AsBool.Should().BeTrue();
        Run("/^(?:a{2,3000}|b){3}$/u.test('aaba');").AsBool.Should().BeFalse();
        Run("/x{2147483647}/u.test('xx');").AsBool.Should().BeFalse();
    }

    [Spec("ecma262", RepeatMatcherUrl, "22.2.2.3.1 RepeatMatcher")]
    [SpecFact]
    public void Captures_reset_at_the_start_of_each_iteration()
    {
        Run("String(/(?:(a)|(b)){2}/.exec('ab'));").AsString.Should().Be("ab,,b");
        Run("String(/(?:(a)|(b)){2,3000}/u.exec('ab'));").AsString.Should().Be("ab,,b");
        Run("String(/(a\\1)+/.exec('aaa'));").AsString.Should().Be("aaa,a");
        Run("/(a\\1){2}/.exec('aaa')[0];").AsString.Should().Be("aa");
    }

    [Spec("ecma262", RepeatMatcherUrl, "22.2.2.3.1 RepeatMatcher")]
    [SpecFact]
    public void An_empty_iteration_after_min_fails()
    {
        Run("String(/(a*){2,3}/.exec('b'));").AsString.Should().Be(",");
        Run("JSON.stringify(/(a*){0,111}/.exec('b'));").AsString.Should().Be("[\"\",null]");
        Run("JSON.stringify(/(?:(a)|){1,2}/.exec('a'));").AsString.Should().Be("[\"a\",\"a\"]");
        Run("/(?:(a*)){0,1}b/.exec('b')[1] === undefined;").AsBool.Should().BeTrue();
        Run("/(?=(abc))?a/.exec('abc')[1] === undefined;").AsBool.Should().BeTrue();
    }

    [Spec("ecma262", RepeatMatcherUrl, "22.2.2.3.1 RepeatMatcher")]
    [SpecFact]
    [Timeout(10000)]
    public void Deeply_nested_optional_groups_compile_in_linear_time()
        => Run("new RegExp('(?:'.repeat(40) + 'a' + ')?'.repeat(40)).test('a');").AsBool.Should().BeTrue();

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexpbuiltinexec", "22.2.7.2 RegExpBuiltinExec")]
    [SpecFact]
    public void Duplicate_named_groups_read_the_participating_group()
    {
        Run("var m = /(?<a>x)|(?<a>y)/d.exec('y'); m.groups.a + ':' + m.indices.groups.a;").AsString.Should().Be("y:0,1");
        Run("Object.keys(/(?:(?<x>a)|(?<y>a)(?<x>b))/.exec('ab').groups).join();").AsString.Should().Be("x,y");
        Run("'xy'.replace(/(?<a>x)|(?<a>y)/g, '[$<a>]');").AsString.Should().Be("[x][y]");
        Run("/(?:(?<a>x)|(?<a>y))\\k<a>/.exec('yy')[0];").AsString.Should().Be("yy");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-compileatom", "22.2.2.7 CompileAtom")]
    [SpecFact]
    public void Modifier_groups_change_flags_for_their_body_only()
    {
        Run("[/(?i:a)b/.test('Ab'), /(?i:a)b/.test('AB'), /(?-i:a)b/i.test('aB'), /(?-i:a)b/i.test('Ab')].join();")
            .AsString.Should().Be("true,false,true,false");
        Run("[/(?m:^b)/.test('a\\nb'), /(?s:a.b)/.test('a\\nb'), /a(?-s:.)b/s.test('a\\nb')].join();")
            .AsString.Should().Be("true,true,false");
        Run("var r = /(?i:a)/; r.ignoreCase + ':' + r.flags;").AsString.Should().Be("false:");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-wordcharacters", "22.2.2.9.3 WordCharacters")]
    [SpecFact]
    public void Unicode_ignore_case_word_characters_and_complements()
    {
        Run("[/\\w/ui.test('\\u017f'), /\\W/ui.test('\\u017f'), /\\W/ui.test('S'), /\\b/ui.test('\\u212a'), /\\b/i.test('\\u212a')].join();")
            .AsString.Should().Be("true,false,false,true,false");
        Run("[/\\P{Lu}/ui.test('A'), /\\P{Lowercase}/vi.test('a'), /\\P{Lowercase}/vi.test('A')].join();")
            .AsString.Should().Be("true,false,false");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regular-expressions-patterns", "B.1.2 Regular Expressions Patterns")]
    [SpecFact]
    public void Annex_b_legacy_escapes_match_their_literal_characters()
    {
        Run("[/\\1/.test('\\x01'), /\\0111/.exec('\\x091')[0] === '\\t1', /\\400/.exec('\\x200')[0] === ' 0', /(.)\\1/.exec('a\\x01 aa')[0]].join();")
            .AsString.Should().Be("true,true,true,aa");
        Run("[/7\\89/.exec('67890')[0], /[\\12-\\14]+/.exec('a\\n\\v\\fb')[0].length, /(?<a>\\a)/.test('a'), /O\\PQ/.exec('NOPQR')[0]].join();")
            .AsString.Should().Be("789,3,true,OPQ");
        Run("[/\\c0/.test('\\\\c0'), /[\\c0]/.exec('\\x10')[0] === '\\x10', /[\\c*]+/.exec('\\\\c*')[0], /\\u12/.test('u12'), /[\\u1]+/.exec('u1')[0]].join();")
            .AsString.Should().Be("true,true,\\c*,true,u1");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regular-expressions-patterns", "B.1.2 Regular Expressions Patterns")]
    [SpecFact]
    public void Annex_b_decimal_octal_and_control_escapes()
    {
        Run("JSON.stringify([/\\1(a)/.exec('aa'), /(a)\\2/.exec('a\\x02'), /\\08/.exec('\\x008')]);")
            .AsString.Should().Be("[[\"a\",\"a\"],[\"a\\u0002\",\"a\"],[\"\\u00008\"]]");
        Run("[/\\377/.test('\\xff'), /[\\1]/.test('\\x01'), /[\\8]/.test('8'), /[\\c_]/.test('\\x1f')].join();")
            .AsString.Should().Be("true,true,true,true");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regular-expressions-patterns", "B.1.2 Regular Expressions Patterns")]
    [SpecFact]
    public void Annex_b_literal_k_braces_and_property_escapes()
    {
        Run("JSON.stringify([/\\k/.exec('k'), /\\k<a>/.exec('k<a>'), /a{1,/.exec('a{1,'), /a{,2}/.exec('a{,2}'), /\\p{Letter}/.exec('ap{Letter}')]);")
            .AsString.Should().Be("[[\"k\"],[\"k<a>\"],[\"a{1,\"],[\"a{,2}\"],[\"p{Letter}\"]]");
        Run(@"['\\k<a(?<b>x)', '\\k(?<a>x)'].map(function (p) {
                  try { new RegExp(p); return 'no error'; } catch (e) { return e.name; } }).join();")
            .AsString.Should().Be("SyntaxError,SyntaxError");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regular-expressions-patterns", "B.1.2 Regular Expressions Patterns")]
    [SpecFact]
    public void Annex_b_class_ranges_with_a_class_escape_are_unions()
    {
        Run("[/[a-\\d]/.test('-'), /[a-\\d]/.test('5'), /[a-\\d]/.test('b'), /[\\d-\\w]/.test('-'), /[\\d-\\w]/.test('x'), /[\\d-\\w]/.test(' ')].join();")
            .AsString.Should().Be("true,true,false,true,true,false");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp.prototype.compile", "B.2.4.1 RegExp.prototype.compile")]
    [SpecFact]
    public void Compile_requires_legacy_features_and_a_writable_last_index()
    {
        Run(@"class R extends RegExp {}
              var r = new R('a');
              try { r.compile('b'); 'no error'; } catch (e) { e.constructor.name + ':' + r.source; }")
            .AsString.Should().Be("TypeError:a");
        Run(@"var r = /a/g;
              Object.defineProperty(r, 'lastIndex', { value: 3, writable: false });
              try { r.compile('b'); } catch (e) { e.constructor.name + ':' + r.test('b') + ':' + r.lastIndex; }")
            .AsString.Should().Be("TypeError:true:3");
        Run("var r = /a/; r.compile({ toString() { return 'x+'; } }, { toString() { return 'g'; } }); r.source + '/' + r.flags;")
            .AsString.Should().Be("x+/g");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp.prototype-%symbol.split%", "22.2.6.14 RegExp.prototype [ %Symbol.split% ]")]
    [SpecFact]
    public void Split_reads_match_through_the_species_constructor()
    {
        Run(@"var r = /a/;
              Object.defineProperty(r, Symbol.match, { get() { r.compile('b'); } });
              r[Symbol.split]('abba').join(',');")
            .AsString.Should().Be("a,,a");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-%regexpstringiteratorprototype%-object", "22.2.9.2 The %RegExpStringIteratorPrototype% Object")]
    [SpecFact]
    public void Match_all_iterators_share_the_regexp_string_iterator_prototype()
    {
        Run(@"var it = /a/g[Symbol.matchAll]('aa'), p = Object.getPrototypeOf(it);
              var iterProto = Object.getPrototypeOf(Object.getPrototypeOf([][Symbol.iterator]()));
              [Object.prototype.toString.call(it), Object.getPrototypeOf(p) === iterProto, p === Object.getPrototypeOf('b'.matchAll(/b/g)),
               Object.hasOwn(it, 'next'), p.next.length].join();")
            .AsString.Should().Be("[object RegExp String Iterator],true,true,false,0");
        Run(@"var it = /./g[Symbol.matchAll]('x'), matcher;
              RegExp.prototype.exec = function () {
                  matcher = this;
                  this.lastIndex = { valueOf() { return 2 ** 54; } };
                  return { 0: { toString() { return ''; } } };
              };
              it.next(); String(matcher.lastIndex);")
            .AsString.Should().Be("9007199254740992");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp.prototype-%symbol.replace%", "22.2.6.11 RegExp.prototype [ %Symbol.replace% ]")]
    [SpecFact]
    public void Match_and_replace_coerce_and_write_last_index_by_the_spec()
    {
        Run(@"var r = /./g; Object.defineProperty(r, 'lastIndex', { writable: false });
              var out = [];
              try { r[Symbol.match]('x'); } catch (e) { out.push(e.constructor.name); }
              try { r[Symbol.replace]('x', 'y'); } catch (e) { out.push(e.constructor.name); }
              out.join();")
            .AsString.Should().Be("TypeError,TypeError");
        Run(@"var r = /./g, called = false;
              r.exec = function () { if (called) { return null; } called = true; r.lastIndex = { valueOf() { return 2 ** 54; } }; return { length: 1, 0: '', index: 0 }; };
              r[Symbol.replace]('', '') + ':' + r.lastIndex;")
            .AsString.Should().Be(":9007199254740992");
        Run("'abc'.replace(/b/, function () { return { toString() { return '[t]'; } }; });")
            .AsString.Should().Be("a[t]c");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-getsubstitution", "22.1.3.19.1 GetSubstitution")]
    [SpecFact]
    public void Dollar_quote_is_empty_when_the_match_ends_past_the_string()
    {
        Run(@"var r = new RegExp(), out = [];
              r.exec = function () { return { 0: '1234567', length: 1, index: 0 }; };
              out.push('abc'.replace(r, ""[$']""));
              r.exec = function () { return { 0: 'x', length: 1, index: 2 }; };
              out.push('abcd'.replace(r, ""$'""));
              out.join();")
            .AsString.Should().Be("[],abdd");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp.prototype-%symbol.split%", "22.2.6.14 RegExp.prototype [ %Symbol.split% ]")]
    [SpecFact]
    public void Split_constructs_the_species_and_stops_before_the_end()
    {
        Run(@"var re = /x/iy, seen;
              re.constructor = function () {};
              re.constructor[Symbol.species] = function (rx, flags) { seen = flags; return /[db]/y; };
              re[Symbol.split]('abcde').join() + ':' + seen;")
            .AsString.Should().Be("a,c,e:iy");
        Run("JSON.stringify(['x'.split(/$/), 'ab'.split(/(?:)/), ''.split(/$/)]);")
            .AsString.Should().Be("[[\"x\"],[\"a\",\"b\"],[]]");
    }

    [TestMethod]
    public void Backtracking_past_the_choice_limit_throws_range_error()
    {
        Run(@"var s = 'a';
              while (s.length < 3000000) { s += s; }
              try { /(?:a?){100000000}/u.exec(s); 'no error'; } catch (e) { e instanceof RangeError ? e.message : String(e); }")
            .AsString.Should().Be("Maximum call stack size exceeded");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp.prototype-%symbol.match%", "22.2.6.8 RegExp.prototype [ %Symbol.match% ] ( string )")]
    [SpecFact]
    public void Global_match_that_throws_leaves_last_index_after_the_last_match()
    {
        Run(@"var s = 'a';
              while (s.length < 3000000) { s += s; }
              var plain = /b|(?:a?){100000000}/g, empty = /(?=b)|(?:a?){100000000}/g;
              var out = [];
              for (var re of [plain, empty]) {
                  try { ('bb' + s).match(re); out.push('no error'); } catch (e) { out.push(e.name, re.lastIndex); }
              }
              out.join();")
            .AsString.Should().Be("RangeError,2,RangeError,2");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp-pattern-flags", "22.2.4.1 RegExp ( pattern, flags )")]
    [SpecFact]
    public void Call_with_a_constructor_receiver_returns_the_pattern()
        => Run("var r = /a/; RegExp.call(Array, r) === r;").AsBool.Should().BeTrue();

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp.prototype.test", "22.2.6.16 RegExp.prototype.test")]
    [SpecFact]
    public void Test_accepts_any_object_and_an_exec_result_that_is_a_function()
        => Run("RegExp.prototype.test.call({ exec() { return function () {}; } }, '')").AsBool.Should().BeTrue();

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp-pattern-flags", "22.2.4.1 RegExp ( pattern, flags )")]
    [SpecFact]
    public void New_target_prototype_is_read_before_flags_are_coerced()
        => Run("""
            var log = [];
            var nt = Object.defineProperty(function () {}.bind(null), "prototype",
                { get() { log.push("proto"); return RegExp.prototype; } });
            Reflect.construct(RegExp, [/a/, { toString() { log.push("flags"); return "g"; } }], nt);
            log.join();
            """).AsString.Should().Be("proto,flags");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-escaperegexppattern", "22.2.6.13.1 EscapeRegExpPattern")]
    [SpecFact]
    public void Source_escapes_a_line_terminator_after_a_backslash()
        => Run("""[RegExp("\\\n").source, RegExp("\\\u2028").source, String(eval("/" + RegExp("\\\r").source + "/").test("\r"))].join();""")
            .AsString.Should().Be("\\n,\\u2028,true");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp.prototype-@@split", "22.2.6.14 RegExp.prototype [ @@split ]")]
    [SpecFact]
    public void Split_reads_the_flags_property()
        => Run("""
            var r = [];
            Object.defineProperty(RegExp.prototype, "flags", { configurable: true, get() { return "i"; } });
            r.push("1a2A3".split(/a/).join("|"));
            delete RegExp.prototype.flags;
            try { "aaa".split(/a/); r.push("no error"); } catch (e) { r.push(e.name); }
            r.join();
            """).AsString.Should().Be("1|2|3,SyntaxError");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp.prototype-@@split", "22.2.6.14 RegExp.prototype [ @@split ]")]
    [SpecFact]
    public void Split_with_an_own_match_key_uses_the_sticky_species_splitter()
        => Run("""
            var r = /,/y;
            r[Symbol.match] = true;
            r[Symbol.split]("a,b").join("|");
            """).AsString.Should().Be("a|b");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-isregexp", "7.2.6 IsRegExp")]
    [SpecFact]
    public void Split_reads_match_through_a_proxy_prototype_with_get_only()
        => Run("""
            delete RegExp.prototype[Symbol.match];
            var p = new Proxy({}, { getOwnPropertyDescriptor() { throw new Error("gOPD"); } });
            Object.setPrototypeOf(RegExp.prototype, p);
            /,/[Symbol.split]("a,b").join("|");
            """).AsString.Should().Be("a|b");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexpbuiltinexec", "22.2.7.2 RegExpBuiltinExec")]
    [SpecFact]
    public void Exec_reads_flags_after_lastIndex_coercion_recompiles()
        => Run("""
            var r = [];
            var re = new RegExp("a", "");
            re.lastIndex = { valueOf() { re.compile("a", "g"); return 0; } };
            re[Symbol.match]("a");
            r.push(re.lastIndex);
            re = new RegExp("a", "");
            re.lastIndex = { valueOf() { re.compile("b"); return 0; } };
            r.push(re[Symbol.replace]("b", "pass"));
            r.join();
            """).AsString.Should().Be("1,pass");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp.prototype-@@replace", "22.2.6.11 RegExp.prototype [ @@replace ]")]
    [SpecFact]
    public void Replace_collects_matches_before_calling_the_replacer()
        => Run("""
            var rx = RegExp("a", "g");
            rx[Symbol.replace]("abba", function () { rx.compile("b", "g"); return "?"; });
            """).AsString.Should().Be("?bb?");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp.prototype-@@search", "22.2.6.12 RegExp.prototype [ @@search ]")]
    [SpecFact]
    public void Search_restores_a_non_number_lastIndex_unchanged()
        => Run("""
            var re = /a/;
            var bad = { valueOf() { throw new Error("coerced"); } };
            re.lastIndex = bad;
            re[Symbol.search]("a");
            re.lastIndex === bad;
            """).AsBool.Should().BeTrue();

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp.prototype-@@replace", "22.2.6.11 RegExp.prototype [ @@replace ]")]
    [SpecFact]
    public void Replace_with_a_string_lastIndex_coerces_the_replacement_once()
        => Run("""
            let n = 0, r = /a/;
            r.lastIndex = '0';
            let result = r[Symbol.replace]('a', { toString() { return String(++n); } });
            [result, n].join(':');
            """).AsString.Should().Be("1:1");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp.prototype-@@split", "22.2.6.14 RegExp.prototype [ @@split ]")]
    [SpecFact]
    public void Split_with_a_sticky_receiver_tries_every_position()
        => Run("""
            JSON.stringify(["a,b".split(/,/y), "ab".split(/(?:)/y), /,/y[Symbol.split]("a,b,c", 2)]);
            """).AsString.Should().Be("""[["a","b"],["a","b"],["a","b"]]""");

    [Spec("tc39-regexp-legacy-features", "https://github.com/tc39/proposal-regexp-legacy-features", "Additional properties of the RegExp constructor")]
    [SpecFact]
    public void Legacy_statics_keep_the_matched_captures()
        => Run("""
            /(\d{4})-(\d{2})-(\d{2})/.exec('on 2026-12-11!');
            RegExp.input = 'zzzzzzzzzzzzzzzz';
            const afterInput = [RegExp.$1, RegExp.$3, RegExp.lastParen, RegExp.input].join();
            /(a)(b)(c)(d)(e)(f)(g)(h)(i)/.exec('abcdefghi');
            /(x)(y)?/.exec('-x-');
            [afterInput, RegExp.$1, RegExp.$2, RegExp.$9, RegExp.lastParen].join('|');
            """).AsString.Should().Be("2026,11,11,zzzzzzzzzzzzzzzz|x|||x");

    private static JsValue Run(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
