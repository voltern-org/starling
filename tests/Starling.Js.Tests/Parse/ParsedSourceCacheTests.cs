// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Modules;
using Starling.Js.Parse;
using Starling.Js.Runtime;

namespace Starling.Js.Tests.Parse;

/// <summary>
/// What script can observe when the same source text is loaded more than
/// once through a <see cref="ParsedSourceCache"/>.
/// </summary>
[TestClass]
public class ParsedSourceCacheTests
{
    // Long enough that a cache keeps the source.
    private static readonly string Padding = "/* " + new string('p', 2000) + " */\n";

    private static string Load(ParsedSourceCache cache, JsRuntime runtime, string source, string name)
    {
        var chunk = JsCompiler.CompileForEval(cache.ParseScript(Padding + source), name);
        return JsValue.ToStringValue(new JsVm(runtime).Run(chunk));
    }

    [TestMethod]
    public void Same_source_loaded_into_two_realms_gives_each_its_own_state()
    {
        var cache = new ParsedSourceCache(1 << 20);
        const string Source = """
            var hits = (globalThis.hits || 0) + 1;
            globalThis.hits = hits;
            function count() { return ++count.calls; }
            count.calls = 0;
            count();
            [hits, count(), Object.getPrototypeOf(count) === Function.prototype].join();
            """;

        var first = new JsRuntime();
        var second = new JsRuntime();

        Load(cache, first, Source, "a.js").Should().Be("1,2,true");
        Load(cache, second, Source, "a.js").Should().Be("1,2,true");
        Load(cache, first, Source, "a.js").Should().Be("2,2,true");
    }

    [TestMethod]
    public void Same_source_loaded_twice_into_one_realm_gets_new_functions_and_template_objects()
    {
        var cache = new ParsedSourceCache(1 << 20);
        const string Source = """
            function site(strings) { return strings; }
            function made() { return function inner() {}; }
            globalThis.loads = globalThis.loads || [];
            globalThis.loads.push({ strings: site`a${1}b`, made: made, inner: made() });
            var l = globalThis.loads;
            l.length === 1 ? 'first'
                : [l[0].strings !== l[1].strings, l[0].made !== l[1].made, l[0].inner !== l[1].inner,
                   l[1].strings.join('|'), typeof l[1].inner].join();
            """;

        var runtime = new JsRuntime();

        Load(cache, runtime, Source, "a.js").Should().Be("first");
        Load(cache, runtime, Source, "a.js").Should().Be("true,true,true,a|b,function");
    }

    [TestMethod]
    public void Same_source_loaded_under_two_names_reports_each_name()
    {
        var cache = new ParsedSourceCache(1 << 20);
        const string Source = """
            function inner() { var o = {}; Error.captureStackTrace(o); return o.stack; }
            function outer() { return inner(); }
            outer();
            """;

        var runtime = new JsRuntime();
        var first = Load(cache, runtime, Source, "first-name.js");
        var second = Load(cache, runtime, Source, "second-name.js");

        first.Should().Contain("first-name.js").And.NotContain("second-name.js");
        second.Should().Contain("second-name.js").And.NotContain("first-name.js");
    }

    private sealed class MapHost(Dictionary<string, string> modules) : IModuleHost
    {
        public string? Resolve(string specifier, string? referrer) => modules.ContainsKey(specifier) ? specifier : null;

        public Task<string?> FetchSourceAsync(string resolvedUrl, ModuleType type, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(modules.TryGetValue(resolvedUrl, out var source) ? source : null);
    }

    [TestMethod]
    public void Same_module_source_under_two_urls_gives_each_module_its_own_bindings()
    {
        var shared = Padding + "export let count = 0; export function bump() { return ++count; }";
        var modules = new Dictionary<string, string>
        {
            ["one"] = shared,
            ["two"] = shared,
            ["main"] = "import * as a from 'one'; import * as b from 'two'; a.bump(); a.bump(); b.bump();"
                + " globalThis.out = [a.count, b.count, a.bump !== b.bump].join();",
        };

        // The second runtime loads module text that the first has already loaded.
        for (var load = 0; load < 2; load++)
        {
            var runtime = new JsRuntime();
            var loader = new ModuleLoader(runtime, new MapHost(modules));
            runtime.WithActiveVm(() => loader.LoadAndEvaluate("main"));

            JsValue.ToStringValue(runtime.GetGlobal("out")).Should().Be("2,1,true");
        }
    }

    [TestMethod]
    public void Sources_that_differ_by_one_character_run_as_written()
    {
        var cache = new ParsedSourceCache(1 << 20);
        var runtime = new JsRuntime();

        Load(cache, runtime, "var v = 'a1'; v;", "a.js").Should().Be("a1");
        Load(cache, runtime, "var v = 'a2'; v;", "a.js").Should().Be("a2");
        Load(cache, runtime, "var v = 'a1'; v;", "a.js").Should().Be("a1");
        Load(cache, runtime, "var v = 'a1'; v; ", "a.js").Should().Be("a1");
    }

    [TestMethod]
    public void Same_text_is_parsed_under_the_goal_it_is_loaded_with()
    {
        // A sloppy script may use `with`; a module may not.
        var scriptOnly = Padding + "with ({}) { }";
        // A module may export; a script may not.
        var moduleOnly = Padding + "export var x = 1;";

        var scriptFirst = new ParsedSourceCache(1 << 20);
        scriptFirst.ParseScript(scriptOnly).Strict.Should().BeFalse();
        FluentActions.Invoking(() => scriptFirst.ParseModule(scriptOnly)).Should().Throw<JsParseException>();
        scriptFirst.ParseScript(scriptOnly).Strict.Should().BeFalse();

        var moduleFirst = new ParsedSourceCache(1 << 20);
        moduleFirst.ParseModule(moduleOnly).Body.Should().HaveCount(1);
        FluentActions.Invoking(() => moduleFirst.ParseScript(moduleOnly)).Should().Throw<JsParseException>();
        moduleFirst.ParseModule(moduleOnly).Body.Should().HaveCount(1);
    }

    [TestMethod]
    public void Source_that_fails_to_parse_fails_on_every_load()
    {
        var cache = new ParsedSourceCache(1 << 20);
        var source = Padding + "var = ;";

        FluentActions.Invoking(() => cache.ParseScript(source)).Should().Throw<JsParseException>();
        FluentActions.Invoking(() => cache.ParseScript(source)).Should().Throw<JsParseException>();
    }

    [TestMethod]
    public void More_sources_than_the_cache_holds_all_run_as_written()
    {
        var cache = new ParsedSourceCache(BudgetForAbout(2));
        var runtime = new JsRuntime();

        for (var round = 0; round < 3; round++)
        {
            for (var i = 0; i < 6; i++)
            {
                Load(cache, runtime, $"function f() {{ return 'value {i}'; }} f();", "a.js").Should().Be($"value {i}");
                cache.HeldBytes.Should().BeLessThanOrEqualTo(cache.BudgetBytes);
            }
        }
    }

    [TestMethod]
    public void A_bundle_of_more_than_a_million_characters_parses_once()
    {
        var bundle = "var big = [" + string.Join(",", Enumerable.Range(0, 260_000)) + "];";
        bundle.Length.Should().BeGreaterThan(1 << 20);

        var first = ParsedSourceCache.Shared.ParseScript(bundle);

        ParsedSourceCache.Shared.ParseScript(new string(bundle.AsSpan())).Should().BeSameAs(first);
    }

    [TestMethod]
    public void Identical_source_text_gives_the_same_tree()
    {
        var cache = new ParsedSourceCache(1 << 20);
        var source = Padding + "var same = 1;";

        var first = cache.ParseScript(source);
        var copy = cache.ParseScript(new string(source.AsSpan()));

        copy.Should().BeSameAs(first);
        cache.ParseModule(source).Should().NotBeSameAs(first);
    }

    [TestMethod]
    public void A_partition_finds_only_the_trees_parsed_under_its_key_and_shares_the_budget()
    {
        var cache = new ParsedSourceCache(1 << 20);
        var source = Padding + "var partitioned = 1;";
        var siteA = cache.Partition("https://a.example");

        var first = siteA.ParseScript(source);

        cache.Partition("https://a.example").ParseScript(source).Should().BeSameAs(first);
        siteA.Partition("https://a.example").ParseScript(source).Should().BeSameAs(first, "a key names the same partition from any view");
        cache.Partition("https://b.example").ParseScript(source).Should().NotBeSameAs(first);
        cache.ParseScript(source).Should().NotBeSameAs(first);
        var unshared = cache.NewPartition();
        unshared.ParseScript(source).Should().NotBeSameAs(first);
        cache.NewPartition().ParseScript(source).Should().NotBeSameAs(unshared.ParseScript(source));
    }

    [TestMethod]
    public void Partitions_share_one_budget()
    {
        var cache = new ParsedSourceCache(BudgetForAbout(2));
        var siteA = cache.Partition("https://a.example");
        var siteB = cache.Partition("https://b.example");
        string Source(int i) => Padding + $"var v{i} = {i};";
        var oldest = siteA.ParseScript(Source(0));
        siteA.ParseScript(Source(1));

        siteB.ParseScript(Source(2));
        siteB.ParseScript(Source(3));

        siteA.ParseScript(Source(0)).Should().NotBeSameAs(oldest, "trees of another partition took its room");
        cache.HeldBytes.Should().BeLessThanOrEqualTo(cache.BudgetBytes);
    }

    [TestMethod]
    public void A_runtime_does_not_share_trees_with_another_by_default()
    {
        var source = Padding + "var own = 1;";

        new JsRuntime().SourceCache.ParseScript(source).Should().NotBeSameAs(new JsRuntime().SourceCache.ParseScript(source));
    }

    [TestMethod]
    public void The_trees_unused_for_longest_leave_when_the_budget_is_full()
    {
        var cache = new ParsedSourceCache(BudgetForAbout(3));
        string Source(int i) => Padding + $"var v{i} = {i};";
        var first = cache.ParseScript(Source(0));
        var kept = cache.ParseScript(Source(1));

        for (var i = 2; i < 12; i++)
        {
            cache.ParseScript(Source(1)).Should().BeSameAs(kept);
            cache.ParseScript(Source(i));
            cache.HeldBytes.Should().BeLessThanOrEqualTo(cache.BudgetBytes);
        }

        cache.HeldBytes.Should().BePositive();
        cache.ParseScript(Source(0)).Should().NotBeSameAs(first);
        cache.ParseScript(Source(1)).Should().BeSameAs(kept);
    }

    [TestMethod]
    public void Lowering_the_budget_drops_the_trees_unused_for_longest()
    {
        var cache = new ParsedSourceCache(BudgetForAbout(3));
        string Source(int i) => Padding + $"var w{i} = {i};";
        var oldest = cache.ParseScript(Source(0));
        var newest = cache.ParseScript(Source(1));

        cache.BudgetBytes = BudgetForAbout(1);

        cache.HeldBytes.Should().BeLessThanOrEqualTo(cache.BudgetBytes);
        cache.ParseScript(Source(1)).Should().BeSameAs(newest);
        cache.ParseScript(Source(0)).Should().NotBeSameAs(oldest);
    }

    // The bytes that hold about n entries of the padded sources: each entry
    // counts what its parse allocated and its text.
    private static long BudgetForAbout(int n)
    {
        var probe = new ParsedSourceCache(long.MaxValue);
        probe.ParseScript(Padding + "var probe = 0;");
        return (probe.HeldBytes * n) + (probe.HeldBytes / 2);
    }

    [TestMethod]
    public void Source_longer_than_the_cache_and_a_cache_with_no_room_still_load()
    {
        var runtime = new JsRuntime();

        Load(new ParsedSourceCache(100), runtime, "'long';", "a.js").Should().Be("long");
        Load(new ParsedSourceCache(0), runtime, "'none';", "a.js").Should().Be("none");
    }

    [TestMethod]
    public void Threads_that_load_one_source_together_each_get_the_right_result()
    {
        var cache = new ParsedSourceCache(1 << 20);
        var results = new string[8];

        Parallel.For(0, results.Length, i =>
        {
            var source = $"function f(n) {{ return n * 2 + {i % 2}; }} f(20);";
            results[i] = Load(cache, new JsRuntime(), source, "a.js");
        });

        results.Should().Equal("40", "41", "40", "41", "40", "41", "40", "41");
    }

    private const string CalledLater = """
        function later(n) { var parts = []; for (var i = 0; i < n; i++) { parts.push(i * 2); } return parts.join('-'); }
        function never() { return 'never'; }
        later(4);
        """;

    [TestMethod]
    public void A_body_parsed_at_a_first_call_is_kept_once_for_later_loads()
    {
        var cache = new ParsedSourceCache(1 << 24);
        cache.ParseScript(Padding + CalledLater);
        var parsedOnly = cache.HeldBytes;

        Load(cache, new JsRuntime(), CalledLater, "a.js").Should().Be("0-2-4-6");
        var afterFirstCall = cache.HeldBytes;
        Load(cache, new JsRuntime(), CalledLater, "a.js").Should().Be("0-2-4-6");

        afterFirstCall.Should().BeGreaterThan(parsedOnly);
        cache.HeldBytes.Should().Be(afterFirstCall);
    }

    [TestMethod]
    public void A_body_that_does_not_fit_the_budget_is_not_kept()
    {
        var cache = new ParsedSourceCache(long.MaxValue);
        var tree = cache.ParseScript(Padding + CalledLater);
        var parsedOnly = cache.HeldBytes;
        cache.BudgetBytes = parsedOnly;

        Load(cache, new JsRuntime(), CalledLater, "a.js").Should().Be("0-2-4-6");
        Load(cache, new JsRuntime(), CalledLater, "a.js").Should().Be("0-2-4-6");

        cache.HeldBytes.Should().Be(parsedOnly);
        cache.ParseScript(Padding + CalledLater).Should().BeSameAs(tree);
    }

    [TestMethod]
    public void Threads_that_make_one_first_call_together_each_get_the_right_result()
    {
        var cache = new ParsedSourceCache(1 << 24);
        cache.ParseScript(Padding + CalledLater);
        var results = new string[8];

        Parallel.For(0, results.Length, i => results[i] = Load(cache, new JsRuntime(), CalledLater, "a.js"));
        var afterRace = cache.HeldBytes;
        Load(cache, new JsRuntime(), CalledLater, "a.js").Should().Be("0-2-4-6");

        results.Should().OnlyContain(r => r == "0-2-4-6");
        cache.HeldBytes.Should().Be(afterRace).And.BeLessThanOrEqualTo(cache.BudgetBytes);
    }

    [TestMethod]
    public void Threads_that_ask_for_one_new_source_together_share_one_tree()
    {
        var cache = new ParsedSourceCache(64L << 20);
        var source = "var big = [" + string.Join(",", Enumerable.Range(0, 50_000)) + "];";
        var trees = new Starling.Js.Ast.Program[8];

        Parallel.For(0, trees.Length, i => trees[i] = cache.ParseScript(source));

        trees.Should().AllSatisfy(tree => tree.Should().BeSameAs(trees[0]));
    }
}
