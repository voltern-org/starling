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

    [PendingFact("A module cannot import a tag yet: Wasmtime.Dotnet has no tag object to define in a linker.")]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#read-the-imports", "read the imports")]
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
