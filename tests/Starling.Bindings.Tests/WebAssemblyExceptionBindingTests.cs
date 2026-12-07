// SPDX-License-Identifier: Apache-2.0

using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Bindings.Tests;

/// <summary><c>WebAssembly.Tag</c>, <c>WebAssembly.Exception</c> and <c>WebAssembly.JSTag</c>.</summary>
[TestClass]
public sealed class WebAssemblyExceptionBindingTests
{
    private const string WasmJsApi = "wasm-js-api";
    private const string TagsUrl = "https://webassembly.github.io/spec/js-api/#tags";
    private const string ExceptionsUrl = "https://webassembly.github.io/spec/js-api/#exceptions";
    private const string JsTagUrl = "https://webassembly.github.io/spec/js-api/#dom-webassembly-jstag";
    private const string ReadImportsUrl = "https://webassembly.github.io/spec/js-api/#read-the-imports";
    private const string InstantiateCoreUrl = "https://webassembly.github.io/spec/js-api/#instantiate-the-core-of-a-webassembly-module";
    private const string ExportsObjectUrl = "https://webassembly.github.io/spec/js-api/#create-an-exports-object";
    private const string CallExportedFunctionUrl = "https://webassembly.github.io/spec/js-api/#call-an-exported-function";
    private const string CreateHostFunctionUrl = "https://webassembly.github.io/spec/js-api/#create-a-host-function";
    private const string ToWebAssemblyValueUrl = "https://webassembly.github.io/spec/js-api/#towebassemblyvalue";
    private const string TryTableUrl = "https://webassembly.github.io/spec/core/exec/instructions.html#control-instructions";

    [SpecFact]
    [Spec(WasmJsApi, TagsUrl, "Tags")]
    [Spec(WasmJsApi, ExceptionsUrl, "Exceptions")]
    public void Interfaces_have_web_idl_shape()
    {
        Eval("""
            const d = (o, k) => Object.getOwnPropertyDescriptor(o, k);
            const data = (o, k) => { const p = d(o, k); return [p.writable, p.enumerable, p.configurable].join('/'); };
            const accessor = (o, k) => { const p = d(o, k); return [typeof p.get, p.set, p.enumerable, p.configurable].join('/'); };
            const tag = new WebAssembly.Tag({ parameters: [] });
            const exn = new WebAssembly.Exception(tag, []);
            result = [
                data(WebAssembly, 'Tag'), data(WebAssembly, 'Exception'),
                WebAssembly.Tag.length, WebAssembly.Exception.length, WebAssembly.Tag.name, WebAssembly.Exception.name,
                data(WebAssembly.Exception.prototype, 'getArg'), WebAssembly.Exception.prototype.getArg.length,
                data(WebAssembly.Exception.prototype, 'is'), WebAssembly.Exception.prototype.is.length,
                accessor(WebAssembly.Exception.prototype, 'stack'),
                tag instanceof WebAssembly.Tag, exn instanceof WebAssembly.Exception,
                exn instanceof Error, Object.getPrototypeOf(WebAssembly.Exception.prototype) === Object.prototype,
                Object.getPrototypeOf(WebAssembly.Tag.prototype) === Object.prototype
            ].join();
            """).Should().Be(
                "true/false/true,true/false/true,1,2,Tag,Exception," +
                "true/true/true,2,true/true/true,1,function//true/true," +
                "true,true,false,true,true");
    }

    [SpecFact]
    [Spec(WasmJsApi, JsTagUrl, "JSTag")]
    public void JSTag_is_one_tag_that_script_cannot_throw_with()
    {
        Eval("""
            const p = Object.getOwnPropertyDescriptor(WebAssembly, 'JSTag');
            let construct;
            try { new WebAssembly.Exception(WebAssembly.JSTag, [{}]); } catch (e) { construct = e.constructor.name; }
            result = [
                typeof p.get, p.set, p.enumerable, p.configurable,
                WebAssembly.JSTag === WebAssembly.JSTag,
                WebAssembly.JSTag instanceof WebAssembly.Tag,
                construct
            ].join();
            """).Should().Be("function,,true,true,true,true,TypeError");
    }

    [SpecFact]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#dom-tag-tag", "Tags")]
    public void Tag_constructor_validates_its_type()
    {
        Eval("""
            const error = f => { try { f(); return 'none'; } catch (e) { return e.constructor.name; } };
            result = [
                error(() => new WebAssembly.Tag()),
                error(() => new WebAssembly.Tag({})),
                error(() => new WebAssembly.Tag(5)),
                error(() => new WebAssembly.Tag({ parameters: 5 })),
                error(() => new WebAssembly.Tag({ parameters: ['i33'] })),
                error(() => new WebAssembly.Tag({ parameters: ['i32', 'i64', 'f32', 'f64', 'v128', 'externref', 'anyfunc'] })),
                error(() => new WebAssembly.Tag({ parameters: new Set(['i32']) }))
            ].join();
            """).Should().Be("TypeError,TypeError,TypeError,TypeError,TypeError,none,none");
    }

    [SpecFact]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#dom-exception-exception", "Exceptions")]
    public void Exception_constructor_validates_tag_payload_and_options()
    {
        Eval("""
            const error = f => { try { f(); return 'none'; } catch (e) { return e.constructor.name; } };
            const i32 = new WebAssembly.Tag({ parameters: ['i32'] });
            const v128 = new WebAssembly.Tag({ parameters: ['v128'] });
            result = [
                error(() => new WebAssembly.Exception(i32)),
                error(() => new WebAssembly.Exception({}, [1])),
                error(() => new WebAssembly.Exception(i32, 1)),
                error(() => new WebAssembly.Exception(i32, [])),
                error(() => new WebAssembly.Exception(i32, [1, 2])),
                error(() => new WebAssembly.Exception(v128, [0])),
                error(() => new WebAssembly.Exception(i32, [1], 5)),
                error(() => new WebAssembly.Exception(i32, [1], null)),
                error(() => new WebAssembly.Exception(i32, new Set([1])))
            ].join();
            """).Should().Be("TypeError,TypeError,TypeError,TypeError,TypeError,TypeError,TypeError,none,none");
    }

    [SpecFact]
    [Spec("webidl", "https://webidl.spec.whatwg.org/#create-sequence-from-iterable", "3.2.20")]
    public void Tag_constructor_rejects_a_bad_parameter_before_reading_the_next()
    {
        Eval("""
            const log = [];
            const parameters = (function* () { yield 'bogus'; log.push('resumed'); yield 'i32'; })();
            let error;
            try { new WebAssembly.Tag({ parameters }); } catch (e) { error = e.constructor.name; }
            result = [error, log.length].join();
            """).Should().Be("TypeError,0");
    }

    [SpecFact]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#dom-exception-exception", "Exceptions")]
    public void Exception_constructor_reads_new_target_prototype_after_arguments_and_before_payload_coercion()
    {
        Eval("""
            const log = [];
            const target = new Proxy(function () {}, {
                get(t, key) { if (key === 'prototype') { log.push('prototype'); } return t[key]; }
            });
            const payload = (function* () { log.push('payload'); yield { valueOf() { log.push('v'); return 1; } }; })();
            const options = { get traceStack() { log.push('traceStack'); return false; } };
            const tag = new WebAssembly.Tag({ parameters: ['i32'] });
            Reflect.construct(WebAssembly.Exception, [tag, payload, options], target);
            const valid = log.join(' ');
            log.length = 0;
            let error;
            try { Reflect.construct(WebAssembly.Exception, [WebAssembly.JSTag, [1]], target); } catch (e) { error = e.constructor.name; }
            result = valid + '|' + log.join(' ') + ' ' + error;
            """).Should().Be("payload traceStack prototype v|prototype TypeError");
    }

    [SpecFact]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#towebassemblyvalue", "ToWebAssemblyValue")]
    public void Payload_is_coerced_once_to_each_parameter_type()
    {
        Eval("""
            let reads = 0;
            const counted = { valueOf() { reads++; return 7; } };
            const host = {};
            const tag = new WebAssembly.Tag({ parameters: ['i32', 'i32', 'i64', 'i64', 'f32', 'f64', 'externref', 'externref', 'i32'] });
            const exn = new WebAssembly.Exception(tag, [2 ** 32 + 5, '-1.9', 2n ** 64n + 3n, 2n ** 63n, 0.1, NaN, host, undefined, counted]);
            const arg = i => exn.getArg(tag, i);
            let i64FromNumber;
            try { new WebAssembly.Exception(new WebAssembly.Tag({ parameters: ['i64'] }), [5]); } catch (e) { i64FromNumber = e.constructor.name; }
            result = [
                arg(0), arg(1), arg(2), arg(3) === -(2n ** 63n), arg(4) === Math.fround(0.1), Number.isNaN(arg(5)),
                arg(6) === host, arg(7) === undefined, arg(8), arg(8), reads, i64FromNumber
            ].join();
            """).Should().Be("5,-1,3,true,true,true,true,true,7,7,1,TypeError");
    }

    [SpecFact]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#towebassemblyvalue", "ToWebAssemblyValue")]
    public void Funcref_payload_takes_null_or_an_exported_function()
    {
        Eval($$"""
            const bytes = new Uint8Array([{{ByteList(AddModuleBytes)}}]);
            const add = new WebAssembly.Instance(new WebAssembly.Module(bytes)).exports.add;
            const tag = new WebAssembly.Tag({ parameters: ['anyfunc', 'anyfunc'] });
            const exn = new WebAssembly.Exception(tag, [add, null]);
            let plain;
            try { new WebAssembly.Exception(tag, [function () {}, null]); } catch (e) { plain = e.constructor.name; }
            result = [exn.getArg(tag, 0) === add, exn.getArg(tag, 1), plain].join();
            """).Should().Be("true,,TypeError");
    }

    [SpecFact]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#dom-exception-getarg", "Exceptions")]
    public void GetArg_checks_receiver_tag_then_index()
    {
        Eval("""
            const error = f => { try { f(); return 'none'; } catch (e) { return e.constructor.name; } };
            const tag = new WebAssembly.Tag({ parameters: ['i32'] });
            const other = new WebAssembly.Tag({ parameters: ['i32'] });
            const exn = new WebAssembly.Exception(tag, [1]);
            result = [
                error(() => exn.getArg(tag)),
                error(() => exn.getArg({}, 0)),
                error(() => exn.getArg(other, 0)),
                error(() => exn.getArg(other, 99)),
                error(() => exn.getArg(tag, 1)),
                error(() => exn.getArg(tag, 2 ** 31)),
                error(() => exn.getArg(tag, -1)),
                error(() => exn.getArg(tag, 2 ** 32)),
                error(() => WebAssembly.Exception.prototype.getArg.call({}, tag, 0)),
                exn.getArg(tag, 0.9)
            ].join();
            """).Should().Be("TypeError,TypeError,TypeError,TypeError,RangeError,RangeError,TypeError,TypeError,TypeError,1");
    }

    [SpecFact]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#dom-exception-is", "Exceptions")]
    public void Is_matches_only_the_constructing_tag()
    {
        Eval("""
            const error = f => { try { f(); return 'none'; } catch (e) { return e.constructor.name; } };
            const tag = new WebAssembly.Tag({ parameters: [] });
            const same = new WebAssembly.Tag({ parameters: [] });
            const exn = new WebAssembly.Exception(tag, []);
            result = [
                exn.is(tag), exn.is(same), exn.is(WebAssembly.JSTag),
                error(() => exn.is({})), error(() => exn.is()),
                error(() => WebAssembly.Exception.prototype.is.call({}, tag))
            ].join();
            """).Should().Be("true,false,false,TypeError,TypeError,TypeError");
    }

    [SpecFact]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#dom-exception-stack", "Exceptions")]
    public void TraceStack_option_is_read_and_stack_is_undefined()
    {
        Eval("""
            const tag = new WebAssembly.Tag({ parameters: [] });
            let reads = 0;
            const traced = new WebAssembly.Exception(tag, [], { get traceStack() { reads++; return true; } });
            const plain = new WebAssembly.Exception(tag, []);
            let illegal;
            try { Object.getOwnPropertyDescriptor(WebAssembly.Exception.prototype, 'stack').get.call({}); }
            catch (e) { illegal = e.constructor.name; }
            result = [reads, traced.stack, plain.stack, illegal].join();
            """).Should().Be("1,,,TypeError");
    }

    [SpecFact]
    [Spec(WasmJsApi, ReadImportsUrl, "read the imports")]
    public void Module_can_import_a_tag()
    {
        Eval($$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(TagImportModuleBytes)}}]));
            const tag = new WebAssembly.Tag({ parameters: ['i32'] });
            let outcome = 'instantiated';
            try { new WebAssembly.Instance(module, { env: { t: tag } }); } catch (e) { outcome = e.constructor.name; }
            result = outcome;
            """).Should().Be("instantiated");
    }

    [SpecFact]
    [Spec(WasmJsApi, ReadImportsUrl, "read the imports")]
    [Spec(WasmJsApi, InstantiateCoreUrl, "instantiate the core of a WebAssembly module")]
    public void Tag_import_of_the_wrong_kind_or_type_is_a_LinkError()
    {
        Eval($$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(TagImportModuleBytes)}}]));
            const outcome = t => { try { new WebAssembly.Instance(module, { env: { t } }); return 'instantiated'; } catch (e) { return e.constructor.name; } };
            result = [
                outcome(new WebAssembly.Tag({ parameters: ['f64'] })),
                outcome(new WebAssembly.Tag({ parameters: ['i32', 'i32'] })),
                outcome(WebAssembly.JSTag),
                outcome(function () {}),
                outcome({})
            ].join();
            """).Should().Be("LinkError,LinkError,LinkError,LinkError,LinkError");
    }

    [SpecFact]
    [Spec(WasmJsApi, ExportsObjectUrl, "create an exports object")]
    [Spec(WasmJsApi, TagsUrl, "Tags")]
    public void Exports_hold_the_imported_tag_object_and_one_object_per_local_tag()
    {
        Eval($$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(TagsModuleBytes)}}]));
            const t = new WebAssembly.Tag({ parameters: ['i32'] });
            const a = new WebAssembly.Instance(module, { env: { t, f() {} } }).exports;
            const b = new WebAssembly.Instance(module, { env: { t, f() {} } }).exports;
            result = [
                a.t === t, b.t === t, a.local instanceof WebAssembly.Tag,
                a.local !== t, a.local !== b.local, a.local === a.local
            ].join();
            """).Should().Be("true,true,true,true,true,true");
    }

    [SpecFact]
    [Spec(WasmJsApi, CallExportedFunctionUrl, "call an Exported Function")]
    public void Uncaught_wasm_exception_reaches_script_as_an_Exception_with_its_tag_and_payload()
    {
        Eval($$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(TagsModuleBytes)}}]));
            const t = new WebAssembly.Tag({ parameters: ['i32'] });
            const e = new WebAssembly.Instance(module, { env: { t, f() {} } }).exports;
            const caught = f => { try { f(); return undefined; } catch (x) { return x; } };
            const imported = caught(() => e.throw(7));
            const local = caught(() => e.throwLocal(8));
            result = [
                imported instanceof WebAssembly.Exception, imported instanceof WebAssembly.RuntimeError,
                imported.is(t), imported.getArg(t, 0), imported.is(e.local),
                local instanceof WebAssembly.Exception, local.is(e.local), local.getArg(e.local, 0), local.is(t),
                imported.stack, caught(() => e.throw(7)) === imported
            ].join();
            """).Should().Be("true,false,true,7,false,true,true,8,false,,false");
    }

    [SpecFact]
    [Spec(WasmJsApi, CreateHostFunctionUrl, "create a host function")]
    [Spec("wasm-core", TryTableUrl, "try_table")]
    public void Wasm_catch_all_catches_any_value_an_import_throws()
    {
        Eval($$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(TagsModuleBytes)}}]));
            const t = new WebAssembly.Tag({ parameters: ['i32'] });
            let next;
            const e = new WebAssembly.Instance(module, { env: { t, f() { if (next !== undefined) { throw next; } } } }).exports;
            const catchAll = value => { next = value; return e.catchAll(); };
            result = [
                catchAll(undefined), catchAll(new Error('boom')), catchAll(42), catchAll(null),
                catchAll(new WebAssembly.Exception(t, [1])), catchAll(new WebAssembly.RuntimeError('x'))
            ].join();
            """).Should().Be("0,1,1,1,1,1");
    }

    [SpecFact]
    [Spec(WasmJsApi, CreateHostFunctionUrl, "create a host function")]
    public void Exception_thrown_by_an_import_is_caught_only_by_its_own_tag()
    {
        Eval($$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(TagsModuleBytes)}}]));
            const t = new WebAssembly.Tag({ parameters: ['i32'] });
            const other = new WebAssembly.Tag({ parameters: ['i32'] });
            let next;
            const e = new WebAssembly.Instance(module, { env: { t, f() { throw next; } } }).exports;
            const catchT = value => { next = value; try { return e.catchT(); } catch (x) { return x === value ? 'same' : 'different'; } };
            result = [
                catchT(new WebAssembly.Exception(t, [42])),
                catchT(new WebAssembly.Exception(t, [{ valueOf() { return -3; } }])),
                catchT(new WebAssembly.Exception(other, [1])),
                catchT({ plain: true })
            ].join();
            """).Should().Be("42,-3,same,same");
    }

    [SpecFact]
    [Spec(WasmJsApi, JsTagUrl, "JSTag")]
    [Spec(WasmJsApi, CreateHostFunctionUrl, "create a host function")]
    public void Imported_JSTag_catches_a_thrown_value_and_rethrows_it_to_script_unchanged()
    {
        Eval($$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(JsTagModuleBytes)}}]));
            const t = new WebAssembly.Tag({ parameters: ['i32'] });
            let next;
            const e = new WebAssembly.Instance(module, { env: { jstag: WebAssembly.JSTag, f() { throw next; } } }).exports;
            const caught = f => { try { f(); return 'none'; } catch (x) { return x; } };
            const plain = { reason: 'plain' };
            next = plain;
            const caughtPlain = e.catchJs();
            const payload = caught(() => e.catchJsAndThrowPayload());
            next = undefined;
            const payloadUndefined = caught(() => e.catchJsAndThrowPayload());
            next = new WebAssembly.Exception(t, [1]);
            const exception = caught(() => e.catchJs());
            result = [
                caughtPlain, payload === plain, payloadUndefined, exception === next
            ].join();
            """).Should().Be("1,true,,true");
    }

    [SpecFact]
    [Spec(WasmJsApi, ExceptionsUrl, "Exceptions")]
    [Spec(WasmJsApi, CreateHostFunctionUrl, "create a host function")]
    public void Exception_object_keeps_its_identity_through_wasm()
    {
        Eval($$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(TagsModuleBytes)}}]));
            const t = new WebAssembly.Tag({ parameters: ['i32'] });
            let next;
            const e = new WebAssembly.Instance(module, { env: { t, f() { throw next; } } }).exports;
            const caught = f => { try { f(); return undefined; } catch (x) { return x; } };
            const scripted = new WebAssembly.Exception(t, [7]);
            next = scripted;
            const passedThrough = caught(() => e.call());
            const rethrown = caught(() => e.rethrow());
            const fromWasm = caught(() => e.throw(3));
            next = fromWasm;
            const fromWasmRethrown = caught(() => e.rethrow());
            const fromWasmCaught = e.catchT();
            result = [
                passedThrough === scripted, rethrown === scripted,
                fromWasmRethrown === fromWasm, fromWasmCaught
            ].join();
            """).Should().Be("true,true,true,3");
    }

    [SpecFact]
    [Spec(WasmJsApi, ToWebAssemblyValueUrl, "ToWebAssemblyValue")]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#tojsvalue", "ToJSValue")]
    public void Payload_of_each_value_type_crosses_into_wasm_and_back()
    {
        Eval($$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(PayloadModuleBytes)}}]));
            const t = new WebAssembly.Tag({ parameters: ['i32', 'i64', 'f32', 'f64', 'externref'] });
            let next;
            const e = new WebAssembly.Instance(module, { env: { t, f() { throw next; } } }).exports;
            const roundTrip = payload => {
                next = new WebAssembly.Exception(t, payload);
                try { e.catchAndThrowPayload(); return 'none'; } catch (x) {
                    return x === next || !x.is(t) ? 'wrong' : [0, 1, 2, 3, 4].map(i => x.getArg(t, i));
                }
            };
            const host = { name: 'host' };
            const [a, b] = [roundTrip([-1, 2n ** 40n, 1.5, 2.25, host]), roundTrip([2147483647, -5n, NaN, -0, null])];
            result = [
                a[0], a[1], a[2], a[3], a[4] === host,
                b[0], b[1], Number.isNaN(b[2]), Object.is(b[3], -0), b[4]
            ].join();
            """).Should().Be("-1,1099511627776,1.5,2.25,true,2147483647,-5,true,true,");
    }

    [SpecFact]
    [Spec(WasmJsApi, CreateHostFunctionUrl, "create a host function")]
    public void Exception_with_a_function_payload_enters_wasm_only_when_the_function_is_null()
    {
        Eval($$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(TagsModuleBytes)}}]));
            const ft = new WebAssembly.Tag({ parameters: ['anyfunc'] });
            let next;
            const e = new WebAssembly.Instance(
                module, { env: { t: new WebAssembly.Tag({ parameters: ['i32'] }), f() { throw next; } } }).exports;
            next = new WebAssembly.Exception(ft, [null]);
            const caughtNull = e.catchAll();
            next = new WebAssembly.Exception(ft, [e.throw]);
            let thrown;
            try { e.catchAll(); thrown = 'none'; } catch (x) { thrown = x.constructor.name; }
            result = [caughtNull, thrown].join();
            """).Should().Be("1,TypeError");
    }

    [SpecFact]
    [Spec(WasmJsApi, ReadImportsUrl, "read the imports")]
    [Spec(WasmJsApi, CallExportedFunctionUrl, "call an Exported Function")]
    public void One_tag_imported_by_two_instances_links_a_throw_in_one_to_a_catch_in_the_other()
    {
        Eval($$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(TagsModuleBytes)}}]));
            const t = new WebAssembly.Tag({ parameters: ['i32'] });
            const a = new WebAssembly.Instance(module, { env: { t, f() {} } }).exports;
            const b = new WebAssembly.Instance(module, { env: { t, f() { a.throw(5); } } }).exports;
            let nested;
            try { b.call(); } catch (x) { nested = x; }
            result = [
                b.catchT(), b.catchAll(),
                nested instanceof WebAssembly.Exception, nested.is(t), nested.getArg(t, 0)
            ].join();
            """).Should().Be("5,1,true,true,5");
    }

    [SpecFact]
    [Spec(WasmJsApi, InstantiateCoreUrl, "instantiate the core of a WebAssembly module")]
    [Spec(WasmJsApi, CallExportedFunctionUrl, "call an Exported Function")]
    public async Task Uncaught_exception_from_a_start_function_or_a_table_function_reaches_script()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const t = new WebAssembly.Tag({ parameters: ['i32'] });
            const caught = f => { try { f(); return undefined; } catch (x) { return x; } };
            const start = caught(() => new WebAssembly.Instance(new WebAssembly.Module(new Uint8Array([{{ByteList(StartThrowsModuleBytes)}}])), { env: { t } }));
            const table = new WebAssembly.Instance(new WebAssembly.Module(new Uint8Array([{{ByteList(TableThrowsModuleBytes)}}])), { env: { t } }).exports.table;
            const viaTable = caught(() => table.get(0)());
            const describe = x => [x instanceof WebAssembly.Exception, x.is(t), x.getArg(t, 0)].join();
            globalThis.result = null;
            WebAssembly.instantiate(new Uint8Array([{{ByteList(StartThrowsModuleBytes)}}]), { env: { t } }).then(
                () => { globalThis.result = 'resolved'; },
                reason => { globalThis.result = [describe(start), describe(viaTable), describe(reason)].join('|'); });
            """);

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("result").IsString);

        env.Runtime.GetGlobal("result").AsString.Should().Be("true,true,9|true,true,4|true,true,9");
    }

    [SpecFact]
    [Spec(WasmJsApi, CallExportedFunctionUrl, "call an Exported Function")]
    public void Trap_stays_a_RuntimeError_after_a_caught_or_uncaught_exception()
    {
        Eval($$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(TagsModuleBytes)}}]));
            const t = new WebAssembly.Tag({ parameters: ['i32'] });
            const e = new WebAssembly.Instance(module, { env: { t, f() {} } }).exports;
            const c = new WebAssembly.Instance(module, { env: { t, f() { throw new Error('x'); } } }).exports;
            const kind = f => { try { f(); return 'none'; } catch (x) { return x instanceof WebAssembly.Exception ? 'Exception' : x.constructor.name; } };
            result = [
                kind(() => e.trap()), kind(() => e.throw(1)), kind(() => e.trap()), kind(() => e.call()),
                c.catchAll(), kind(() => c.trap()), kind(() => e.call())
            ].join();
            """).Should().Be("RuntimeError,Exception,RuntimeError,none,1,RuntimeError,none");
    }

    [SpecFact]
    [Spec(WasmJsApi, ReadImportsUrl, "read the imports")]
    public void Tag_from_another_realm_is_a_LinkError_as_an_import()
    {
        Eval($$"""
            const frame = document.documentElement.appendChild(document.createElement('iframe')).contentWindow;
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(TagImportModuleBytes)}}]));
            const foreign = new frame.WebAssembly.Tag({ parameters: ['i32'] });
            let error;
            try { new WebAssembly.Instance(module, { env: { t: foreign } }); error = 'none'; } catch (x) { error = x.constructor.name; }
            result = error;
            """).Should().Be("LinkError");
    }

    [SpecFact]
    [Spec(WasmJsApi, CreateHostFunctionUrl, "create a host function")]
    [Spec(WasmJsApi, CallExportedFunctionUrl, "call an Exported Function")]
    public void Exception_from_another_realm_enters_wasm_under_JSTag_and_leaves_as_the_same_object()
    {
        Eval($$"""
            const frame = document.documentElement.appendChild(document.createElement('iframe')).contentWindow;
            const foreignTag = new frame.WebAssembly.Tag({ parameters: ['i32'] });
            const foreign = new frame.WebAssembly.Exception(foreignTag, [3]);
            const tags = new WebAssembly.Module(new Uint8Array([{{ByteList(TagsModuleBytes)}}]));
            const t = new WebAssembly.Tag({ parameters: ['i32'] });
            const e = new WebAssembly.Instance(tags, { env: { t, f() { throw foreign; } } }).exports;
            const js = new WebAssembly.Module(new Uint8Array([{{ByteList(JsTagModuleBytes)}}]));
            const j = new WebAssembly.Instance(js, { env: { jstag: WebAssembly.JSTag, f() { throw foreign; } } }).exports;
            const same = f => { try { f(); return 'none'; } catch (x) { return x === foreign; } };
            result = [
                e.catchAll(), j.catchJs(), same(() => e.catchT()), same(() => e.call()), foreign.getArg(foreignTag, 0)
            ].join();
            """).Should().Be("1,1,true,true,3");
    }

    private static string Eval(string source)
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, source);
        return env.Runtime.GetGlobal("result").AsString;
    }

    private static string ByteList(byte[] bytes) =>
        string.Join(",", bytes.Select(b => "0x" + b.ToString("x2")));

    // (module (import "env" "t" (tag (param i32))))
    private static readonly byte[] TagImportModuleBytes =
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x05,0x01,0x60,0x01,0x7f,0x00,0x02,
        0x0a,0x01,0x03,0x65,0x6e,0x76,0x01,0x74,0x04,0x00,0x00,
    ];

    // (module
    //   (import "env" "t" (tag $t (param i32)))
    //   (import "env" "f" (func $f))
    //   (tag $local (param i32))
    //   (export "t" (tag $t))
    //   (export "local" (tag $local))
    //   (func (export "throw") (param i32) (throw $t (local.get 0)))
    //   (func (export "throwLocal") (param i32) (throw $local (local.get 0)))
    //   (func (export "call") (call $f))
    //   (func (export "catchT") (result i32)
    //     (block $h (result i32)
    //       (try_table (catch $t $h) (call $f))
    //       (i32.const -1)))
    //   (func (export "catchAll") (result i32)
    //     (block $h
    //       (try_table (catch_all $h) (call $f))
    //       (return (i32.const 0)))
    //     (i32.const 1))
    //   (func (export "rethrow")
    //     (block $h (result exnref)
    //       (try_table (catch_all_ref $h) (call $f))
    //       (return))
    //     (throw_ref))
    //   (func (export "trap") (unreachable)))
    private static readonly byte[] TagsModuleBytes =
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x0c,0x03,0x60,0x01,0x7f,0x00,0x60,
        0x00,0x00,0x60,0x00,0x01,0x7f,0x02,0x12,0x02,0x03,0x65,0x6e,0x76,0x01,0x74,0x04,
        0x00,0x00,0x03,0x65,0x6e,0x76,0x01,0x66,0x00,0x01,0x03,0x08,0x07,0x00,0x00,0x01,
        0x02,0x02,0x01,0x01,0x0d,0x03,0x01,0x00,0x00,0x07,0x4e,0x09,0x01,0x74,0x04,0x00,
        0x05,0x6c,0x6f,0x63,0x61,0x6c,0x04,0x01,0x05,0x74,0x68,0x72,0x6f,0x77,0x00,0x01,
        0x0a,0x74,0x68,0x72,0x6f,0x77,0x4c,0x6f,0x63,0x61,0x6c,0x00,0x02,0x04,0x63,0x61,
        0x6c,0x6c,0x00,0x03,0x06,0x63,0x61,0x74,0x63,0x68,0x54,0x00,0x04,0x08,0x63,0x61,
        0x74,0x63,0x68,0x41,0x6c,0x6c,0x00,0x05,0x07,0x72,0x65,0x74,0x68,0x72,0x6f,0x77,
        0x00,0x06,0x04,0x74,0x72,0x61,0x70,0x00,0x07,0x0a,0x4c,0x07,0x06,0x00,0x20,0x00,
        0x08,0x00,0x0b,0x06,0x00,0x20,0x00,0x08,0x01,0x0b,0x04,0x00,0x10,0x00,0x0b,0x10,
        0x00,0x02,0x7f,0x1f,0x40,0x01,0x00,0x00,0x00,0x10,0x00,0x0b,0x41,0x7f,0x0b,0x0b,
        0x12,0x00,0x02,0x40,0x1f,0x40,0x01,0x02,0x00,0x10,0x00,0x0b,0x41,0x00,0x0f,0x0b,
        0x41,0x01,0x0b,0x0f,0x00,0x02,0x69,0x1f,0x40,0x01,0x03,0x00,0x10,0x00,0x0b,0x0f,
        0x0b,0x0a,0x0b,0x03,0x00,0x00,0x0b,
    ];

    // (module
    //   (import "env" "jstag" (tag $js (param externref)))
    //   (import "env" "f" (func $f))
    //   (func (export "catchJs") (result i32)
    //     (block $h (result externref)
    //       (try_table (catch $js $h) (call $f))
    //       (return (i32.const 0)))
    //     (drop)
    //     (i32.const 1))
    //   (func (export "catchJsAndThrowPayload")
    //     (block $h (result externref)
    //       (try_table (catch $js $h) (call $f))
    //       (return))
    //     (throw $js)))
    private static readonly byte[] JsTagModuleBytes =
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x0c,0x03,0x60,0x01,0x6f,0x00,0x60,
        0x00,0x00,0x60,0x00,0x01,0x7f,0x02,0x16,0x02,0x03,0x65,0x6e,0x76,0x05,0x6a,0x73,
        0x74,0x61,0x67,0x04,0x00,0x00,0x03,0x65,0x6e,0x76,0x01,0x66,0x00,0x01,0x03,0x03,
        0x02,0x02,0x01,0x07,0x24,0x02,0x07,0x63,0x61,0x74,0x63,0x68,0x4a,0x73,0x00,0x01,
        0x16,0x63,0x61,0x74,0x63,0x68,0x4a,0x73,0x41,0x6e,0x64,0x54,0x68,0x72,0x6f,0x77,
        0x50,0x61,0x79,0x6c,0x6f,0x61,0x64,0x00,0x02,0x0a,0x28,0x02,0x14,0x00,0x02,0x6f,
        0x1f,0x40,0x01,0x00,0x00,0x00,0x10,0x00,0x0b,0x41,0x00,0x0f,0x0b,0x1a,0x41,0x01,
        0x0b,0x11,0x00,0x02,0x6f,0x1f,0x40,0x01,0x00,0x00,0x00,0x10,0x00,0x0b,0x0f,0x0b,
        0x08,0x00,0x0b,
    ];

    // (module
    //   (import "env" "t" (tag $t (param i32 i64 f32 f64 externref)))
    //   (import "env" "f" (func $f))
    //   (func (export "catchAndThrowPayload")
    //     (block $h (result i32 i64 f32 f64 externref)
    //       (try_table (catch $t $h) (call $f))
    //       (return))
    //     (throw $t)))
    private static readonly byte[] PayloadModuleBytes =
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x14,0x03,0x60,0x05,0x7f,0x7e,0x7d,
        0x7c,0x6f,0x00,0x60,0x00,0x00,0x60,0x00,0x05,0x7f,0x7e,0x7d,0x7c,0x6f,0x02,0x12,
        0x02,0x03,0x65,0x6e,0x76,0x01,0x74,0x04,0x00,0x00,0x03,0x65,0x6e,0x76,0x01,0x66,
        0x00,0x01,0x03,0x02,0x01,0x01,0x07,0x18,0x01,0x14,0x63,0x61,0x74,0x63,0x68,0x41,
        0x6e,0x64,0x54,0x68,0x72,0x6f,0x77,0x50,0x61,0x79,0x6c,0x6f,0x61,0x64,0x00,0x01,
        0x0a,0x13,0x01,0x11,0x00,0x02,0x02,0x1f,0x40,0x01,0x00,0x00,0x00,0x10,0x00,0x0b,
        0x0f,0x0b,0x08,0x00,0x0b,
    ];

    // (module
    //   (import "env" "t" (tag $t (param i32)))
    //   (func $start (throw $t (i32.const 9)))
    //   (start $start))
    private static readonly byte[] StartThrowsModuleBytes =
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x08,0x02,0x60,0x01,0x7f,0x00,0x60,
        0x00,0x00,0x02,0x0a,0x01,0x03,0x65,0x6e,0x76,0x01,0x74,0x04,0x00,0x00,0x03,0x02,
        0x01,0x01,0x08,0x01,0x00,0x0a,0x08,0x01,0x06,0x00,0x41,0x09,0x08,0x00,0x0b,
    ];

    // (module
    //   (import "env" "t" (tag $t (param i32)))
    //   (table (export "table") 1 funcref)
    //   (func $thrower (throw $t (i32.const 4)))
    //   (elem (i32.const 0) $thrower))
    private static readonly byte[] TableThrowsModuleBytes =
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x08,0x02,0x60,0x01,0x7f,0x00,0x60,
        0x00,0x00,0x02,0x0a,0x01,0x03,0x65,0x6e,0x76,0x01,0x74,0x04,0x00,0x00,0x03,0x02,
        0x01,0x01,0x04,0x04,0x01,0x70,0x00,0x01,0x07,0x09,0x01,0x05,0x74,0x61,0x62,0x6c,
        0x65,0x01,0x00,0x09,0x07,0x01,0x00,0x41,0x00,0x0b,0x01,0x00,0x0a,0x08,0x01,0x06,
        0x00,0x41,0x04,0x08,0x00,0x0b,
    ];

    // (module (func (export "add") (param i32 i32) (result i32) local.get 0 local.get 1 i32.add))
    private static readonly byte[] AddModuleBytes =
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,
        0x01,0x07,0x01,0x60,0x02,0x7f,0x7f,0x01,0x7f,
        0x03,0x02,0x01,0x00,
        0x07,0x07,0x01,0x03,0x61,0x64,0x64,0x00,0x00,
        0x0a,0x09,0x01,0x07,0x00,0x20,0x00,0x20,0x01,0x6a,0x0b,
    ];
}
