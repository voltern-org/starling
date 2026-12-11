// SPDX-License-Identifier: Apache-2.0

using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Jit;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Jit;

/// <summary>
/// Differential tests for property reads and writes in compiled code. Each
/// script runs with the interpreter only and with <see cref="JitMode.Eager"/>,
/// and both runs must leave the same string in the global <c>result</c>.
/// </summary>
[TestClass]
public class InlinePropertyJitTests
{
    private static string Run(string source, JitMode mode)
    {
        var chunk = JsCompiler.Compile(new JsParser(source).ParseProgram());
        var vm = new JsVm(new JsRuntime()) { JitMode = mode };
        vm.Run(chunk);
        return JsValue.ToStringValue(vm.Realm.GlobalObject.Get("result"));
    }

    private static string AssertSameUnderJit(string source)
    {
        var interpreted = Run(source, JitMode.Off);
        var compiled = Run(source, JitMode.Eager);
        compiled.Should().Be(interpreted);
        return compiled;
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ordinaryget", "10.1.8.1 OrdinaryGet")]
    public void Reads_follow_the_receiver_through_shape_prototype_and_accessor_changes()
    {
        var result = AssertSameUnderJit("""
            function read(o) { return o.x; }
            var proto = { x: 'proto' };
            var plain = { x: 1, y: 2 };
            var other = { y: 2, x: 3 };
            var inherits = Object.create(proto);
            var accessor = { get x() { return 'getter'; } };
            var out = [];
            function pass() {
              var sum = 0;
              for (var i = 0; i < 3000; i++) { sum += read(plain) + read(other); }
              out.push(sum, read(inherits), read(accessor), read('text'), read(7));
            }
            pass();
            plain.x = 10;
            delete other.x;
            proto.x = 'changed';
            pass();
            Object.defineProperty(plain, 'x', { get() { return 100; } });
            other.x = 5;
            pass();
            var result = out.join(',');
            """);
        result.Should().Be("12000,proto,getter,,,NaN,changed,getter,,,315000,changed,getter,,");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ordinaryset", "10.1.9.1 OrdinarySet")]
    public void Writes_follow_the_receiver_through_setter_frozen_and_new_property_cases()
    {
        var result = AssertSameUnderJit("""
            'use strict';
            function write(o, v) { o.x = v; }
            var plain = { x: 0, y: 0 };
            var seen = [];
            var withSetter = { set x(v) { if (v % 1000 === 0) { seen.push(v); } } };
            var frozen = Object.freeze({ x: 'kept' });
            var empty = {};
            var errors = 0;
            for (var i = 0; i < 3000; i++) {
              write(plain, i);
              write(withSetter, i);
              try { write(frozen, i); } catch (e) { errors += e instanceof TypeError ? 1 : 1000000; }
            }
            write(empty, 'added');
            Object.defineProperty(plain, 'x', { value: 'fixed', writable: false });
            try { write(plain, 1); } catch (e) { errors += e instanceof TypeError ? 1 : 1000000; }
            var result = [plain.x, seen.join('/'), frozen.x, empty.x, errors].join(',');
            """);
        result.Should().Be("fixed,0/1000/2000,kept,added,3001");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ordinaryset", "10.1.9.1 OrdinarySet")]
    public void Adds_in_a_constructor_stop_when_the_prototype_gains_a_setter()
    {
        var result = AssertSameUnderJit("""
            function Point(x, y) { this.x = x; this.y = y; }
            var sum = 0, hits = 0;
            for (var i = 0; i < 3000; i++) {
              if (i === 2000) { Object.defineProperty(Point.prototype, 'y', { set(v) { hits++; } }); }
              var p = new Point(i, 1);
              sum += p.x + (p.y === undefined ? 0 : p.y);
            }
            var result = sum + ' ' + hits + ' ' + Object.keys(p).join('');
            """);
        result.Should().Be("4500500 1000 x");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaluatecall", "13.3.6.2 EvaluateCall")]
    public void A_failed_call_names_the_property_that_compiled_code_read_last()
    {
        var result = AssertSameUnderJit("""
            function callCount(o) { var first = o.label; var f = o.count; return f(first); }
            var o = { label: 'a', count: function (x) { return x; } };
            var calls = 0, message = '';
            for (var i = 0; i < 3000; i++) {
              if (i === 2500) { o.count = 42; }
              try { callCount(o); calls++; } catch (e) { message = e.message; }
            }
            var result = calls + ' ' + message;
            """);
        result.Should().StartWith("2500 not a function: 42 (callee hint: 'count')");
    }
}
