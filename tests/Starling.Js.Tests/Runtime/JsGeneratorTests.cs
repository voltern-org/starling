using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Jit;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;
namespace Starling.Js.Tests.Runtime;

/// <summary>
/// B1b-2c — Generator tests. Generators park a heap-backed frame; the
/// dispatcher loop consults the SuspendedFrame on each .next() to read the
/// yielded value and resume.
/// </summary>
[TestClass]
public class JsGeneratorTests
{
    [TestMethod]
    public void Basic_generator_yields_two_values_then_done()
    {
        var r = Eval(@"
            function* g() { yield 1; yield 2; }
            var it = g();
            var a = it.next();
            var b = it.next();
            var c = it.next();
            '' + a.value + '|' + a.done + ',' + b.value + '|' + b.done + ',' + c.value + '|' + c.done
        ");
        r.AsString.Should().Be("1|false,2|false,undefined|true");
    }

    [TestMethod]
    public void Generator_next_with_value_is_yielded_back()
    {
        var r = Eval(@"
            function* g() {
                var x = yield 'first';
                yield 'got: ' + x;
            }
            var it = g();
            it.next();              // primer — yields 'first'
            it.next('hello').value  // resumed with 'hello'; yields 'got: hello'
        ");
        r.AsString.Should().Be("got: hello");
    }

    [TestMethod]
    public void Generator_return_value_appears_as_final_done_result()
    {
        var r = Eval(@"
            function* g() { return 42; }
            var v = g().next();
            '' + v.value + '|' + v.done
        ");
        r.AsString.Should().Be("42|true");
    }

    [TestMethod]
    public void Generator_for_of_iterates_yielded_values()
    {
        var r = Eval(@"
            function* range(n) {
                var i = 0;
                while (i < n) { yield i; i = i + 1; }
            }
            var sum = 0;
            for (var x of range(4)) sum = sum + x;
            sum
        ");
        r.AsNumber.Should().Be(6); // 0+1+2+3
    }

    [TestMethod]
    public void Generator_yield_in_for_update_expression_runs_each_iteration()
    {
        var r = Eval(@"
            function* foo() {
                for (var i = 0; i < 5; yield i++) {}
            }
            var str = '';
            for (var val of foo()) str += val;
            str;
        ");

        r.AsString.Should().Be("01234");
    }

    [TestMethod]
    public void For_of_ignores_generator_return_value()
    {
        Eval(@"
            function* foo() {
                yield 'a';
                return 'b';
            }
            var str = '';
            for (var val of foo()) str += val;
            str;
        ").AsString.Should().Be("a");

        Eval(@"
            function* foo() {
                return 'a';
            }
            var str = '';
            for (var val of foo()) str += val;
            str;
        ").AsString.Should().Be("");
    }

    [TestMethod]
    public void Generator_yields_undefined_as_visible_value()
    {
        var r = Eval(@"
            function* foo() {
                yield undefined;
            }
            var str = '';
            for (var val of foo()) str += val;
            str;
        ");

        r.AsString.Should().Be("undefined");
    }

    [TestMethod]
    public void Generator_is_its_own_iterator_via_symbol_iterator()
    {
        var r = Eval(@"
            function* g() { yield 1 }
            var it = g();
            it[Symbol.iterator]() === it
        ");
        r.AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Generator_throw_is_catchable_in_body()
    {
        var r = Eval(@"
            function* g() {
                try { yield 1 } catch (e) { yield 'caught: ' + e }
            }
            var it = g();
            it.next();
            it.throw('boom').value
        ");
        r.AsString.Should().Be("caught: boom");
    }

    [TestMethod]
    public void Generator_done_after_explicit_return()
    {
        var r = Eval(@"
            function* g() { yield 1; return 'fin'; yield 2; }
            var it = g();
            var a = it.next();
            var b = it.next();
            var c = it.next();
            '' + a.value + ',' + b.value + '/' + b.done + ',' + c.value + '/' + c.done
        ");
        r.AsString.Should().Be("1,fin/true,undefined/true");
    }

    [TestMethod]
    public void Generator_resumes_with_values_sent_after_each_yield()
    {
        var r = Eval(@"
            function* counter(value) {
                while (true) {
                    const step = yield value++;
                    if (step) value += step;
                }
            }
            var it = counter(0);
            it.next().value + ',' +
                it.next().value + ',' +
                it.next().value + ',' +
                it.next().value + ',' +
                it.next(10).value + ',' +
                it.next().value + ',' +
                it.next(10).value;
        ");

        r.AsString.Should().Be("0,1,2,3,14,15,26");
    }

    [TestMethod]
    public void Generator_fibonacci_can_destructure_and_reset_from_next_value()
    {
        var r = Eval(@"
            function* fibonacci() {
                let current = 0;
                let next = 1;
                while (true) {
                    const reset = yield current;
                    [current, next] = [next, next + current];
                    if (reset) {
                        current = 0;
                        next = 1;
                    }
                }
            }
            var sequence = fibonacci();
            sequence.next().value + ',' +
                sequence.next().value + ',' +
                sequence.next().value + ',' +
                sequence.next().value + ',' +
                sequence.next().value + ',' +
                sequence.next().value + ',' +
                sequence.next().value + ',' +
                sequence.next(true).value + ',' +
                sequence.next().value + ',' +
                sequence.next().value;
        ");

        r.AsString.Should().Be("0,1,1,2,3,5,8,0,1,1");
    }

    [TestMethod]
    public void Generator_resume_does_not_reevaluate_binary_left_operand()
    {
        var r = Eval(@"
            function* gen() {
                let d = 0;
                const sum = (++d) + (yield 10);
                return [d, sum];
            }
            var g = gen();
            g.next();
            JSON.stringify(g.next(5).value);
        ");

        r.AsString.Should().Be("[1,6]");
    }

    [TestMethod]
    public void Generator_resume_does_not_reevaluate_call_arguments_before_yield()
    {
        var r = Eval(@"
            function* gen() {
                let i = 0;
                const foo = (a, b, c) => [a, b, c];
                const result = foo(++i, ++i, yield ++i);
                return [result, i];
            }
            var g = gen();
            g.next();
            JSON.stringify(g.next('done').value);
        ");

        r.AsString.Should().Be("[[1,2,\"done\"],3]");
    }

    [TestMethod]
    public void Generator_resume_preserves_switch_lexical_binding_after_yield()
    {
        var r = Eval(@"
            function* gen() {
                switch (1) {
                    case 1:
                        let x = 1;
                        yield;
                        return x;
                    default:
                        return 0;
                }
            }
            var g = gen();
            g.next();
            g.next().value;
        ");

        r.AsNumber.Should().Be(1);
    }

    [TestMethod]
    public void Generator_resume_does_not_reiterate_one_shot_spread_iterator()
    {
        var r = Eval(@"
            function* inner() { yield 'a'; yield 'b'; yield 'c'; }
            function* outer() {
                const g = inner();
                const result = [...g, yield 'wait'];
                return result;
            }
            var o = outer();
            o.next();
            JSON.stringify(o.next('d').value);
        ");

        r.AsString.Should().Be("[\"a\",\"b\",\"c\",\"d\"]");
    }

    [TestMethod]
    public void Generator_resume_preserves_nested_try_finally_stack()
    {
        var r = Eval(@"
            var log = '';
            function* g() {
                try {
                    try {
                        yield 'pause';
                    } finally {
                        log += 'inner';
                    }
                } finally {
                    log += '>outer';
                }
            }
            var it = g();
            var first = it.next();
            var ret = it.return('x');
            var done = it.next();
            first.value + ':' + first.done + '|' +
                log + '|' +
                ret.value + ':' + ret.done + '|' +
                done.value + ':' + done.done;
        ");

        r.AsString.Should().Be("pause:false|inner>outer|x:true|undefined:true");
    }

    [TestMethod]
    public void Generator_resume_preserves_operand_stack_across_nested_expression()
    {
        var r = Eval(@"
            function* g() {
                let i = 0;
                const result = ((++i) * (yield 'pause')) + (++i);
                return result + ':' + i;
            }
            var it = g();
            var first = it.next();
            var second = it.next(10);
            first.value + ':' + first.done + '|' +
                second.value + ':' + second.done;
        ");

        r.AsString.Should().Be("pause:false|12:2:true");
    }

    [TestMethod]
    public void Generator_throw_after_suspend_preserves_catch_scope()
    {
        var r = Eval(@"
            function* g() {
                let after = 'later';
                try {
                    yield 'pause';
                } catch (e) {
                    let local = 'caught:' + e;
                    yield local + ':' + after;
                }
                return 'done';
            }
            var it = g();
            var first = it.next();
            var second = it.throw('boom');
            var third = it.next();
            first.value + ':' + first.done + '|' +
                second.value + ':' + second.done + '|' +
                third.value + ':' + third.done;
        ");

        r.AsString.Should().Be("pause:false|caught:boom:later:false|done:true");
    }

    [TestMethod]
    public void Yield_star_delegates_to_inner_generator()
    {
        var r = Eval(@"
            function* a() { yield 1; yield 2 }
            function* b() { yield* a(); yield 3 }
            var out = '';
            for (var x of b()) out = out + x;
            out
        ");
        r.AsString.Should().Be("123");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Generators_stepped_by_loops_close_throw_and_resume_like_native_resumes(bool compiled)
    {
        // Loops step a parked generator in place after its first resume, so
        // each case resumes it several times. Expected values come from Node.js.
        var program = new JsParser("""
            var log = [];
            function* counted(n, tag) { try { for (let i = 0; i < n; i++) yield i; } finally { log.push(tag + ':finally'); } }
            var s = 0; for (const v of counted(10, 'a')) { if (v === 3) break; s += v; } log.push('a:' + s);
            function* thrower() { yield 1; throw new TypeError('boom'); }
            var t = thrower(); try { for (const v of t) log.push('b:' + v); } catch (e) { log.push('b:' + e.name + ':' + e.message); }
            log.push('b:done=' + t.next().done);
            var it; function* reenter() { try { it.next(); } catch (e) { yield e.name; } }
            it = reenter(); for (var k = 0; k < 2; k++) { var r = it.next(); log.push('c:' + r.value + '/' + r.done); }
            try { for (const v of counted(5, 'd')) { if (v === 2) throw new RangeError('stop'); } } catch (e) { log.push('d:' + e.name); }
            function* inner() { yield 1; yield 2; return 'r'; }
            function* outer() { for (const v of inner()) yield v * 10; const r = yield* inner(); yield r; }
            var o = []; for (const v of outer()) o.push(v); log.push('e:' + o.join(','));
            var g = outer(); var o2 = []; for (;;) { var x = g.next(); if (x.done) break; o2.push(x.value); } log.push('e2:' + o2.join(','));
            var h = counted(10, 'f'); for (const v of h) { if (v === 1) break; }
            log.push('f:' + JSON.stringify(h.next()));
            var h2 = counted(10, 'g'); h2.next(); h2.next(); try { h2.throw(new Error('x')); } catch (e) { log.push('g:' + e.message); } log.push('g:' + h2.next().done);
            function* echo() { let v = 0; for (;;) { v = yield v; if (v === undefined) return 'end'; } }
            var ec = echo(); ec.next(); var sum = 0; for (let i = 1; i <= 5; i++) sum += ec.next(i).value; log.push('h:' + sum + ':' + JSON.stringify(ec.next()));
            log.join('|');
            """).ParseProgram();
        var result = new JsVm(new JsRuntime()) { JitMode = compiled ? JitMode.Eager : JitMode.Off }.Run(JsCompiler.CompileForEval(program));

        result.AsString.Should().Be(
            "a:finally|a:3|b:1|b:TypeError:boom|b:done=true|c:TypeError/false|c:undefined/true|d:finally|d:RangeError"
            + "|e:10,20,1,2,r|e2:10,20,1,2,r|f:finally|f:{\"done\":true}|g:finally|g:x|g:true|h:15:{\"value\":\"end\",\"done\":true}");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Generator_bodies_resumed_by_compiled_code_match_native_resumes(bool compiled)
    {
        // Eager compiles a generator body at its first resume after a yield,
        // so each case runs compiled steps that yield, throw, leave for the
        // interpreter at a try or yield*, and change a value's type. Expected
        // values come from Node.js.
        var program = new JsParser("""
            var log = [];
            function* count(n) { for (let i = 0; i < n; i++) yield i; }
            var s = 0; for (const v of count(50)) s += v; log.push('a:' + s);
            function* bad(n) { for (let i = 0; i < n; i++) { if (i === 3) null.x; yield i; } }
            var seen = [], b = bad(9);
            try { for (const v of b) seen.push(v); } catch (e) { log.push('b:' + seen.join() + ':' + e.name + ':' + / at bad /.test(e.stack) + ':' + JSON.stringify(b.next())); }
            function* mixed() { let x = 1; yield x; x = 'two'; yield x; x = { v: 3 }; yield x.v; x = 2.5; yield x; }
            log.push('c:' + [...mixed()].join());
            function* deep() { let a = 0; for (let i = 0; i < 4; i++) a = a + (yield i) * 2 + 1; return a; }
            var d = deep(), dl = [], st = d.next(); while (!st.done) { dl.push(st.value); st = d.next(st.value + 10); } log.push('d:' + dl.join() + '=' + st.value);
            var e = 0; for (const v of deep()) e += v; log.push('e:' + e);
            function* tail() { yield 1; yield 2; try { yield 3; } finally { log.push('f:finally'); } yield 4; }
            for (const v of tail()) { if (v === 3) break; }
            var t = tail(); t.next(); t.next(); log.push('g:' + JSON.stringify(t.return(7)) + JSON.stringify(t.next()));
            var u = count(10); u.next(); u.next(); try { u.throw(new RangeError('r')); } catch (err) { log.push('h:' + err.name + JSON.stringify(u.next())); }
            var it2; function* re() { for (let i = 0; i < 3; i++) { if (i === 2) { try { it2.next(); } catch (err) { yield err.name; } } yield i; } }
            it2 = re(); log.push('i:' + [...it2].join());
            function* inner() { yield 'x'; yield 'y'; return 'z'; }
            function* outer() { for (let i = 0; i < 2; i++) yield i; const r = yield* inner(); yield r; for (const v of count(2)) yield v * 10; }
            log.push('j:' + [...outer()].join());
            var [p, q, ...rest] = count(6); log.push('k:' + p + q + rest.join(''));
            var G = 5, cell = 0; function* glob() { for (let i = 0; i < 4; i++) { G = G + i; cell++; yield G; } }
            var gl = []; for (const v of glob()) gl.push(v); log.push('l:' + gl.join() + '/' + G + '/' + cell);
            function boom(v) { if (v === 2) throw new TypeError('in ' + v); return v; }
            function* calls(n) { for (let i = 0; i < n; i++) yield boom(i); }
            try { for (const v of calls(5)) {} } catch (err) { log.push('m:' + err.message + ':' + / at calls /.test(err.stack)); }
            var mi = count(5), ml = []; mi.next(); for (const v of mi) { ml.push(v); if (v === 2) ml.push('n' + mi.next().value); } log.push('o:' + ml.join());
            var big = 0; for (const v of count(5000)) big = (big + v) | 0; log.push('p:' + big);
            function* thisy() { for (let i = 0; i < 2; i++) yield this.k + i; }
            log.push('q:' + [...thisy.call({ k: 'k' })].join());
            log.join('|');
            """).ParseProgram();
        var result = new JsVm(new JsRuntime()) { JitMode = compiled ? JitMode.Eager : JitMode.Off }.Run(JsCompiler.CompileForEval(program));

        result.AsString.Should().Be(
            "a:1225|b:0,1,2:TypeError:true:{\"done\":true}|c:1,two,3,2.5|d:0,1,2,3=96|e:6|f:finally|g:{\"value\":7,\"done\":true}{\"done\":true}|h:RangeError{\"done\":true}|i:0,1,TypeError,2|j:0,1,x,y,z,0,10|k:012345|l:5,6,8,11/11/4|m:in 2:true|o:1,2,n3,4|p:12497500|q:k0,k1");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void Abort_token_stops_an_endless_generator_and_leaves_it_done()
    {
        // Each source aborts inside the body of the generator in `it`: at its
        // first resume, at a step a loop runs in place or compiled, and at a
        // next() call in a compiled loop.
        string[] sources =
        [
            "var it = (function* () { for (;;) { } })(); it.next();",
            "var it = (function* () { for (;;) { } })(); for (const v of it) { }",
            "var it = (function* () { yield 0; let i = 0; for (;;) { i++; if (i < 0) yield i; } })(); for (const v of it) { }",
            "var it = (function* () { yield 0; yield 1; for (;;) { } })(); for (;;) { it.next(); }",
            "function f(v) { return v; } var it = (function* () { for (let i = 0; ; i++) { if (i < 2) { yield f(i); } else { f(i); } } })(); for (;;) { it.next(); }",
        ];
        foreach (var source in sources)
        {
            foreach (var mode in new[] { JitMode.Off, JitMode.Eager })
            {
                using var abort = new CancellationTokenSource();
                var runtime = new JsRuntime { AbortToken = abort.Token };
                var vm = new JsVm(runtime) { JitMode = mode };
                abort.CancelAfter(TimeSpan.FromMilliseconds(100));

                var run = () => vm.Run(JsCompiler.Compile(new JsParser(source).ParseProgram()));

                run.Should().Throw<OperationCanceledException>($"{mode} must stop {source}");
                runtime.AbortToken = CancellationToken.None;
                vm.Run(JsCompiler.CompileForEval(new JsParser("JSON.stringify(it.next())").ParseProgram())).AsString
                    .Should().Be("{\"done\":true}", $"{mode} must end the generator in {source}");
            }
        }
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-generator.prototype.next", "27.5.1.2 %GeneratorPrototype%.next ( value )")]
    public void Generators_stepped_by_next_calls_in_compiled_loops_match_the_interpreter()
    {
        // Compiled loops run the generator's compiled body and keep plain
        // results unallocated. The part before the first '#' comes from
        // Node.js; the stacks after it must match between the two modes.
        const string Source = """
            var log = [], stacks = [];
            function* count(n) { for (let i = 0; i < n; i++) yield i; return 'end'; }
            function sum(it) { let s = 0; for (;;) { const r = it.next(); if (r.done) { log.push('ret:' + r.value); break; } s = (s + r.value) | 0; } return s; }
            log.push('a:' + sum(count(3000)));
            var it = count(5), last; for (var k = 0; k < 9; k++) { last = it.next(); } log.push('a2:' + JSON.stringify(last));
            let held; { const g = count(4); for (;;) { held = g.next(); if (held.done) break; } } log.push('a3:' + JSON.stringify(held) + ':' + (typeof held));
            var kept = []; { const g = count(3); for (;;) { const r = g.next(); kept.push(r); if (r.done) break; } } log.push('a4:' + kept.map(function (r) { return r.value + '/' + r.done; }).join(',') + ':' + (kept[0] !== kept[1]));
            function* bad() { for (let i = 0; i < 10; i++) { if (i === 4) null.x; yield i; } }
            try { sum(bad()); } catch (e) { log.push('b:' + e.name); stacks.push(e.stack); }
            function* fin(out) { try { for (let i = 0; ; i++) yield i; } finally { out.push('fin'); } }
            var fo = []; var f = fin(fo); var fs = 0; for (var k = 0; k < 6; k++) { fs += f.next().value; }
            log.push('c:' + fs + ':' + JSON.stringify(f.return(7)) + ':' + fo.join() + ':' + JSON.stringify(f.next()));
            function* catcher() { for (let i = 0; ; i++) { try { yield i; } catch (e) { yield 'caught:' + e.message; } } }
            var ct = catcher(), cs = []; for (var k = 0; k < 5; k++) { cs.push(ct.next().value); } cs.push(ct.throw(new Error('x')).value); for (var k = 0; k < 3; k++) { cs.push(ct.next().value); }
            log.push('d:' + cs.join());
            var self; function* reenter() { for (let i = 0; i < 6; i++) { if (i === 3) { try { self.next(); } catch (e) { yield e.name; } } yield i; } }
            self = reenter(); var rs = []; for (;;) { const r = self.next(); if (r.done) break; rs.push(r.value); } log.push('e:' + rs.join());
            function* inner() { for (let i = 0; i < 3; i++) yield 'in' + i; return 'ir'; }
            function* outer() { for (let i = 0; i < 2; i++) yield i; const v = yield* inner(); yield v; }
            var os = []; { const o = outer(); for (;;) { const r = o.next(); if (r.done) break; os.push(r.value); } } log.push('f:' + os.join());
            var GP = Object.getPrototypeOf(count(0)); var orig = GP.next, ps = [];
            { const p = count(100); for (let k = 0; k < 8; k++) { if (k === 4) { GP.next = function () { return { value: 'patched', done: false }; }; } const r = p.next(); ps.push(r.value); } GP.next = orig; ps.push(p.next().value); }
            log.push('g:' + ps.join());
            function* two(n) { for (let i = 0; i < n; i++) { yield i; yield -i; } }
            log.push('h:' + sum(two(500)));
            function* sent() { let t = 0; for (;;) { const v = yield t; if (v === undefined) return t; t += v; } }
            var sg = sent(); sg.next(); var sv; for (var k = 1; k <= 100; k++) { sv = sg.next(k); } log.push('i:' + sv.value + ':' + JSON.stringify(sg.next()));
            function* getter(o) { for (let i = 0; i < 3; i++) yield o.v; }
            var go = { get v() { const c = {}; Error.captureStackTrace(c); return c.stack.split('\n').length; } };
            { const gg = getter(go); let lines = []; for (;;) { const r = gg.next(); if (r.done) break; lines.push(r.value); } stacks.push(lines.join()); }
            function* thrower() { yield 1; throw new RangeError('late'); }
            try { sum(thrower()); } catch (e) { log.push('j:' + e.name + ':' + e.message); stacks.push(e.stack); }
            function* caught() { for (let i = 0; i < 6; i++) { try { yield i; if (i === 3) null.x; } catch (e) { yield 'c:' + e.name; } } }
            var ks = []; { const kg = caught(); for (;;) { const r = kg.next(); if (r.done) break; ks.push(r.value); } } log.push('k:' + ks.join());
            log.join('|') + '#' + stacks.join('#');
            """;
        var vms = new[] { JitMode.Off, JitMode.Eager }.Select(mode => new JsVm(new JsRuntime()) { JitMode = mode }).ToArray();
        var results = vms.Select(vm => vm.Run(JsCompiler.CompileForEval(new JsParser(Source).ParseProgram())).AsString).ToArray();

        results[0].Split('#')[0].Should().Be(
            "ret:end|a:4498500|a2:{\"done\":true}|a3:{\"value\":\"end\",\"done\":true}:object"
            + "|a4:0/false,1/false,2/false,end/true:true|b:TypeError|c:15:{\"value\":7,\"done\":true}:fin:{\"done\":true}"
            + "|d:0,1,2,3,4,caught:x,5,6,7|e:0,1,2,TypeError,3,4,5|f:0,1,in0,in1,in2,ir"
            + "|g:0,1,2,3,patched,patched,patched,patched,4|ret:undefined|h:0|i:5050:{\"value\":5050,\"done\":true}|j:RangeError:late"
            + "|k:0,1,2,3,c:TypeError,4,5");
        results[0].Should().Contain("at bad").And.Contain("at sum").And.Contain("#4,4,4#");
        results[1].Should().Be(results[0]);
        var steps = ((JsFunction)vms[1].Realm.GlobalObject.Get("count").AsObject).Body.JitState?.Generator;
        steps.Should().NotBeNull("compiled loops step count through its compiled body");
        steps!.Compilations.Should().BePositive();
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
