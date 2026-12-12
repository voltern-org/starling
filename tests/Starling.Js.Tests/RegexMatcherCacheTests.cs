// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Js.Runtime.Regex;
using Starling.RegExp;

namespace Starling.Js.Tests;

[TestClass]
public class RegexMatcherCacheTests
{
    [TestMethod]
    public void Repeated_source_and_flags_share_one_matcher()
    {
        var cache = new RegexMatcherCache(capacity: 4);

        var first = cache.GetOrCompile("a+", RegexFlags.None);

        cache.GetOrCompile("a+", RegexFlags.None).Should().BeSameAs(first);
        cache.GetOrCompile("a+", RegexFlags.IgnoreCase).Should().NotBeSameAs(first);
        cache.GetOrCompile("a+", RegexFlags.IgnoreCase).Flags.Should().Be(RegexFlags.IgnoreCase);
    }

    [TestMethod]
    public void Full_cache_evicts_the_least_recently_used_entry()
    {
        var cache = new RegexMatcherCache(capacity: 2);
        var a = cache.GetOrCompile("a", RegexFlags.None);
        var b = cache.GetOrCompile("b", RegexFlags.None);
        cache.GetOrCompile("a", RegexFlags.None);

        cache.GetOrCompile("c", RegexFlags.None);

        cache.GetOrCompile("a", RegexFlags.None).Should().BeSameAs(a);
        cache.GetOrCompile("b", RegexFlags.None).Should().NotBeSameAs(b);
    }

    [TestMethod]
    public void Source_over_the_limit_compiles_without_an_entry()
    {
        var cache = new RegexMatcherCache(capacity: 2);
        var atLimit = new string('a', 1024);
        var overLimit = atLimit + "b";
        var small = cache.GetOrCompile(atLimit, RegexFlags.None);

        var large = cache.GetOrCompile(overLimit, RegexFlags.None);

        cache.GetOrCompile(overLimit, RegexFlags.None).Should().NotBeSameAs(large);
        cache.GetOrCompile(atLimit, RegexFlags.None).Should().BeSameAs(small);
    }

    [TestMethod]
    public void Invalid_pattern_throws_on_every_call()
    {
        var cache = new RegexMatcherCache(capacity: 2);

        for (var i = 0; i < 2; i++)
        {
            var act = () => cache.GetOrCompile("[a-", RegexFlags.None);
            act.Should().Throw<RegexSyntaxException>();
        }
    }

    [TestMethod]
    public void Each_runtime_reuses_only_its_own_matchers()
    {
        var first = new JsRuntime();
        var second = new JsRuntime();

        var literal = Evaluate(first, "/a+/");
        var constructed = Evaluate(first, "new RegExp('a+')");
        var otherRuntime = Evaluate(second, "/a+/");

        constructed.Compiled.Should().BeSameAs(literal.Compiled);
        otherRuntime.Compiled.Should().NotBeSameAs(literal.Compiled);
    }

    [TestMethod]
    public void Runtimes_given_one_cache_share_matchers()
    {
        var first = new JsRuntime();
        var hostShared = new JsRuntime { RegexCache = first.RegexCache };
        var sameAgent = first.CreateRuntimeInSameAgent();

        var literal = Evaluate(first, "/a+/");

        Evaluate(hostShared, "/a+/").Compiled.Should().BeSameAs(literal.Compiled);
        Evaluate(sameAgent, "new RegExp('a+')").Compiled.Should().BeSameAs(literal.Compiled);
    }

    private static JsRegExp Evaluate(JsRuntime runtime, string expression)
    {
        var program = new JsParser(expression).ParseProgram();
        return (JsRegExp)new JsVm(runtime).Run(JsCompiler.CompileForEval(program)).AsObject;
    }

    [TestMethod]
    public void Cached_matcher_does_not_keep_its_last_input_alive()
    {
        var cache = new RegexMatcherCache(capacity: 2);
        var matcher = cache.GetOrCompile("a.b", RegexFlags.None);

        var input = MatchLongInput(matcher);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        input.IsAlive.Should().BeFalse();
        GC.KeepAlive(matcher);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference MatchLongInput(CompiledRegex matcher)
    {
        var input = new string('x', 4096) + "a-b";
        matcher.Exec(input, 0)!.Start.Should().Be(4096);
        return new WeakReference(input);
    }
}
