// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

[TestClass]
public class DisposableStackTests
{
    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-%iteratorprototype%-@@dispose", "%IteratorPrototype% [ @@dispose ] ( )")]
    [SpecFact]
    public void Iterator_dispose_throws_for_nullish_and_boxes_a_primitive_receiver()
    {
        var r = Eval(
            "var dispose = Iterator.prototype[Symbol.dispose]; var out = [];" +
            "try { dispose.call(undefined); out.push('no throw'); } catch (e) { out.push(e.name); }" +
            "try { dispose.call(null); out.push('no throw'); } catch (e) { out.push(e.name); }" +
            "Object.defineProperty(Number.prototype, 'return', { value: function () { 'use strict'; out.push(typeof this); }, configurable: true });" +
            "dispose.call(5);" +
            "Object.defineProperty(Number.prototype, 'return', { get: function () { 'use strict'; out.push('get ' + typeof this); }, configurable: true });" +
            "dispose.call(5); delete Number.prototype.return; out.join();");
        r.AsString.Should().Be("TypeError,TypeError,number,get number");
    }

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-%asynciteratorprototype%-@@asyncdispose", "%AsyncIteratorPrototype% [ @@asyncDispose ] ( )")]
    [SpecFact]
    public void Async_iterator_dispose_rejects_for_nullish_and_boxes_a_primitive_receiver()
    {
        var rt = new JsRuntime();
        Eval(rt,
            "var proto = Object.getPrototypeOf(Object.getPrototypeOf((async function* () {}).prototype));" +
            "var dispose = proto[Symbol.asyncDispose]; var out = []; var done;" +
            "Object.defineProperty(Number.prototype, 'return', { value: function () { 'use strict'; out.push(typeof this); }, configurable: true });" +
            "dispose.call(undefined).then(() => out.push('fulfilled'), e => out.push(e.name))" +
            "  .then(() => dispose.call(null)).then(() => out.push('fulfilled'), e => out.push(e.name))" +
            "  .then(() => dispose.call(5)).then(() => Object.defineProperty(Number.prototype, 'return', { get: function () { 'use strict'; out.push('get ' + typeof this); }, configurable: true }))" +
            "  .then(() => dispose.call(5)).then(() => { delete Number.prototype.return; done = out.join(); });");
        rt.DrainMicrotasks();
        rt.GetGlobal("done").AsString.Should().Be("TypeError,TypeError,number,get number");
    }

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-disposeresources", "DisposeResources ( disposeCapability, completion )")]
    [SpecFact]
    public void Dispose_runs_use_defer_and_adopt_in_reverse_order()
    {
        var r = Eval(
            "var log = []; var s = new DisposableStack();" +
            "s.use({ [Symbol.dispose]() { log.push('use'); } });" +
            "s.defer(function () { log.push('defer:' + arguments.length); });" +
            "var v = s.adopt('x', function (value) { log.push('adopt:' + value); });" +
            "s.dispose(); s.dispose(); v + '|' + s.disposed + '|' + log.join();");
        r.AsString.Should().Be("x|true|adopt:x,defer:0,use");
    }

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-disposeresources", "DisposeResources ( disposeCapability, completion )")]
    [SpecFact]
    public void Dispose_wraps_a_later_error_in_a_SuppressedError_chain()
    {
        var r = Eval(
            "var s = new DisposableStack();" +
            "s.defer(() => { throw 'first'; }); s.defer(() => { throw 'second'; }); s.defer(() => { throw 'third'; });" +
            "try { s.dispose(); 'no throw'; } catch (e) {" +
            "  (e instanceof SuppressedError) + ',' + e.error + ',' + (e.suppressed instanceof SuppressedError) + ',' +" +
            "  e.suppressed.error + ',' + e.suppressed.suppressed; }");
        r.AsString.Should().Be("true,first,true,second,third");
    }

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-disposablestack.prototype.use", "DisposableStack.prototype.use ( value )")]
    [SpecFact]
    public void Use_skips_null_and_rejects_a_value_without_dispose()
    {
        var r = Eval(
            "var s = new DisposableStack(); var out = [s.use(null) === null, s.use(undefined) === undefined];" +
            "try { s.use({}); out.push('no throw'); } catch (e) { out.push(e.name); }" +
            "try { s.use(1); out.push('no throw'); } catch (e) { out.push(e.name); }" +
            "try { s.use({ [Symbol.dispose]: 1 }); out.push('no throw'); } catch (e) { out.push(e.name); }" +
            "s.dispose(); out.join();");
        r.AsString.Should().Be("true,true,TypeError,TypeError,TypeError");
    }

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-disposablestack.prototype.move", "DisposableStack.prototype.move ( )")]
    [SpecFact]
    public void Move_transfers_resources_and_disposes_the_source()
    {
        var r = Eval(
            "var log = []; var s = new DisposableStack(); s.defer(() => log.push('a'));" +
            "var m = s.move(); var before = log.length;" +
            "s.dispose(); var afterSource = log.length; m.dispose();" +
            "before + ',' + afterSource + ',' + s.disposed + ',' + m.disposed + ',' + log.join() + ',' +" +
            "(Object.getPrototypeOf(m) === DisposableStack.prototype);");
        r.AsString.Should().Be("0,0,true,true,a,true");
    }

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-disposablestack.prototype.defer", "DisposableStack.prototype.defer ( onDispose )")]
    [SpecFact]
    public void A_disposed_stack_throws_ReferenceError_and_a_bad_callback_TypeError()
    {
        var r = Eval(
            "var s = new DisposableStack(); var out = [];" +
            "try { s.defer(1); } catch (e) { out.push(e.name); }" +
            "try { s.adopt(1, 2); } catch (e) { out.push(e.name); }" +
            "s.dispose();" +
            "for (var f of [() => s.use(null), () => s.defer(() => {}), () => s.adopt(1, () => {}), () => s.move()]) {" +
            "  try { f(); out.push('no throw'); } catch (e) { out.push(e.name); } }" +
            "out.push(s.dispose()); out.join();");
        r.AsString.Should().Be("TypeError,TypeError,ReferenceError,ReferenceError,ReferenceError,ReferenceError,");
    }

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-suppressederror-constructor", "SuppressedError ( error, suppressed, message )")]
    [SpecFact]
    public void SuppressedError_defines_message_error_and_suppressed_as_hidden_writable_properties()
    {
        var r = Eval(
            "var e = new SuppressedError(1, 2, 'm'); var out = [];" +
            "for (var k of ['message', 'error', 'suppressed']) {" +
            "  var d = Object.getOwnPropertyDescriptor(e, k); out.push(k + ':' + d.value + d.writable + d.enumerable + d.configurable); }" +
            "out.push(Object.getOwnPropertyNames(e).join('/'), e.name, e instanceof Error, 'message' in SuppressedError(1, 2) && !SuppressedError(1, 2).hasOwnProperty('message'));" +
            "out.join();");
        r.AsString.Should().Be("message:mtruefalsetrue,error:1truefalsetrue,suppressed:2truefalsetrue,message/error/suppressed,SuppressedError,true,true");
    }

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-asyncdisposablestack.prototype.disposeAsync", "AsyncDisposableStack.prototype.disposeAsync ( )")]
    [SpecFact]
    public void DisposeAsync_awaits_resources_in_reverse_order()
    {
        var r = EvalAsync(
            "var log = []; var s = new AsyncDisposableStack();" +
            "s.defer(async () => { await null; log.push('async'); });" +
            "s.use({ [Symbol.dispose]() { log.push('sync'); } });" +
            "s.use({ [Symbol.asyncDispose]() { log.push('asyncDispose'); } });" +
            "s.adopt('x', v => log.push('adopt:' + v));" +
            "var p = s.disposeAsync(); log.push('returned');" +
            "p.then(v => { done = v + '|' + s.disposed + '|' + log.join(); });");
        r.Should().Be("undefined|true|adopt:x,returned,asyncDispose,sync,async");
    }

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-disposeresources", "DisposeResources ( disposeCapability, completion )")]
    [SpecFact]
    public void DisposeAsync_rejects_with_a_SuppressedError_chain()
    {
        var r = EvalAsync(
            "var s = new AsyncDisposableStack();" +
            "s.defer(() => Promise.reject('first')); s.defer(() => { throw 'second'; });" +
            "s.disposeAsync().then(() => { done = 'fulfilled'; }," +
            "  e => { done = (e instanceof SuppressedError) + ',' + e.error + ',' + e.suppressed; });");
        r.Should().Be("true,first,second");
    }

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-asyncdisposablestack.prototype.use", "AsyncDisposableStack.prototype.use ( value )")]
    [SpecFact]
    public void Async_stack_use_move_and_disposed_state()
    {
        var r = EvalAsync(
            "var s = new AsyncDisposableStack(); var out = [s.use(null) === null];" +
            "try { s.use({}); out.push('no throw'); } catch (e) { out.push(e.name); }" +
            "try { s.defer(1); out.push('no throw'); } catch (e) { out.push(e.name); }" +
            "var log = []; s.defer(() => log.push('a')); var m = s.move(); out.push(s.disposed, m.disposed);" +
            "try { s.use(null); out.push('no throw'); } catch (e) { out.push(e.name); }" +
            "AsyncDisposableStack.prototype.disposeAsync.call({}).then(null, e => out.push(e.name))" +
            "  .then(() => m.disposeAsync()).then(() => { out.push(log.join(), m.disposed); done = out.join(); });");
        r.Should().Be("true,TypeError,TypeError,true,false,ReferenceError,TypeError,a,true");
    }

    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-disposeresources", "DisposeResources ( disposeCapability, completion )")]
    [SpecFact]
    public void DisposeAsync_suppresses_many_abrupt_awaits_without_overflowing_the_stack()
    {
        var r = EvalAsync(
            "var p = Promise.resolve(); Object.defineProperty(p, 'constructor', { get() { throw 0; } });" +
            "var s = new AsyncDisposableStack(); for (var i = 0; i < 1000; i++) { s.adopt(p, Object); }" +
            "s.disposeAsync().then(() => { done = 'fulfilled'; }, e => {" +
            "  var depth = 0; while (e instanceof SuppressedError) { depth++; e = e.suppressed; } done = depth + ',' + e; });");
        r.Should().Be("999,0");
    }

    /// <summary>Runs <paramref name="src"/>, drains the job queue and returns the global <c>done</c>.</summary>
    private static string EvalAsync(string src)
    {
        var rt = new JsRuntime();
        Eval(rt, "var done;" + src);
        rt.DrainMicrotasks();
        return rt.GetGlobal("done").AsString;
    }

    private static JsValue Eval(string src) => Eval(new JsRuntime(), src);

    private static JsValue Eval(JsRuntime rt, string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(rt).Run(chunk);
    }
}
