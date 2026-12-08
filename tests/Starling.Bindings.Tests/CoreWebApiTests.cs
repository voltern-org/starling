using AwesomeAssertions;

namespace Starling.Bindings.Tests;

[TestClass]
public sealed class CoreWebApiTests
{
    [TestMethod]
    [Spec.Spec("url", "https://url.spec.whatwg.org/#interface-urlsearchparams")]
    public void Url_and_search_params_follow_browser_shape()
    {
        var env = FetchTests.NewEnv("https://example.test/base/index.html");
        FetchTests.Eval(env.Runtime, @"
            var u = new URL('../api?b=2', 'https://example.test/base/index.html');
            u.searchParams.append('a', 'hello world');
            u.searchParams.set('b', '3');
            globalThis.href = u.href;
            globalThis.param = u.searchParams.get('a');
            var params = u.searchParams;
            u.href = 'https://example.test/next?fresh=1&fresh=2';
            params.delete('fresh', '1');
            globalThis.changedParam = params.size + ':' + params.get('fresh') + ':' + u.search;
            globalThis.serialized = new URLSearchParams({ q: 'star ling', n: 1 }).toString();
        ");

        env.Runtime.GetGlobal("href").AsString.Should().Be("https://example.test/api?b=3&a=hello+world");
        env.Runtime.GetGlobal("param").AsString.Should().Be("hello world");
        env.Runtime.GetGlobal("changedParam").AsString.Should().Be("1:2:?fresh=2");
        env.Runtime.GetGlobal("serialized").AsString.Should().Be("q=star+ling&n=1");
    }

    [Spec.SpecFact]
    [Spec.Spec("url", "https://url.spec.whatwg.org/#dom-url-parse", "6.1")]
    public void Url_parse_returns_a_URL_or_null_and_canParse_reports_the_same_outcome()
    {
        var env = FetchTests.NewEnv("https://example.test/base/index.html");
        FetchTests.Eval(env.Runtime, """
            function thrown(call) { try { call(); return 'no-throw'; } catch (e) { return e.constructor.name; } }
            var relative = URL.parse('../api?b=2', 'https://example.test/base/index.html');
            var absolute = URL.parse('https://example.test/a#frag');
            relative.searchParams.set('b', '3');
            globalThis.parsed = [
                relative instanceof URL, relative.href, absolute.hash, absolute !== URL.parse('https://example.test/a#frag'),
                URL.parse('no scheme'), URL.parse('/path'), URL.parse('/path', 'not a base'), URL.parse('/path', undefined),
                URL.parse.length, thrown(function () { URL.parse(); }), thrown(function () { new URL('/path'); })
            ].join('|');
            globalThis.canParse = [
                URL.canParse('https://example.test/'), URL.canParse('../api', 'https://example.test/base/'),
                URL.canParse('no scheme'), URL.canParse('/path'), URL.canParse('/path', 'not a base'),
                URL.canParse('a', '/b'),
                URL.canParse.length, thrown(function () { URL.canParse(); }),
                Object.getOwnPropertyNames(URL.prototype).indexOf('canParse')
            ].join('|');
        """);

        env.Runtime.GetGlobal("parsed").AsString.Should().Be("true|https://example.test/api?b=3|#frag|true|||||1|TypeError|TypeError");
        env.Runtime.GetGlobal("canParse").AsString.Should().Be("true|true|false|false|false|false|1|TypeError|-1");
    }

    [TestMethod]
    [Spec.Spec("webidl", "https://webidl.spec.whatwg.org/#es-operations")]
    public async Task Buffered_readers_reject_errors_with_intrinsic_promises()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, """
            const Native = Promise;
            globalThis.Promise = null;
            JSON.parse = () => 'not the intrinsic';
            const response = new Response('42');
            const read = response.json();
            globalThis.native = read instanceof Native && response.bodyUsed;
            const blob = new Blob(['AB']);
            const files = Native.all([blob.arrayBuffer(), blob.arrayBuffer()]).then(([left, right]) => {
                new Uint8Array(left)[0] = 0;
                return new Uint8Array(right).join(',');
            });
            Native.all([read, response.text().catch(e => e.name),
                Blob.prototype.arrayBuffer.call({}).catch(e => e.name),
                new Response('bad').json().catch(e => e.name), files]).then(v => globalThis.reads = v.join(':'));
            """);
        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("reads").IsString);
        env.Runtime.GetGlobal("native").AsBool.Should().BeTrue();
        env.Runtime.GetGlobal("reads").AsString.Should().Be("42:TypeError:TypeError:SyntaxError:65,66");
    }

    [TestMethod]
    [Spec.Spec("webidl", "https://webidl.spec.whatwg.org/#es-overloads")]
    public void Form_overloads_convert_left_to_right_and_select_by_arity_and_brand()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, """
            const fd = new FormData(), log = [];
            const name = {toString() {log.push('name'); return 'name';}};
            const value = {toString() {log.push('value'); return '\uD800';}};
            fd.append(name, value);
            try { fd.set(name, value, undefined); } catch (e) { log.push(e.name); }
            globalThis.result = log.join(',') + ':' + fd.get('name').charCodeAt(0);
            """);
        env.Runtime.GetGlobal("result").AsString.Should().Be("name,value,name,TypeError:65533");
    }

    [TestMethod]
    [Spec.Spec("encoding", "https://encoding.spec.whatwg.org/#dom-textdecoder-decode")]
    public void Decoder_reads_view_after_options_and_preserves_stream_state()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, """
            const d = new TextDecoder(), bytes = new Uint8Array([11, 0, 0x82, 0xac, 22]);
            const first = d.decode(new DataView(bytes.buffer, 1, 2), {get stream() {bytes[1] = 0xe2; return true;}});
            const next = d.decode(bytes.subarray(3, 4));
            const proto = Uint8Array.prototype;
            globalThis.Uint8Array = null;
            globalThis.result = first + ':' + next + ':' + (Object.getPrototypeOf(new TextEncoder().encode('x')) === proto);
            """);
        env.Runtime.GetGlobal("result").AsString.Should().Be(":€:true");
    }

    [TestMethod]
    [Spec.Spec("encoding", "https://encoding.spec.whatwg.org/#names-and-labels")]
    public void Decoder_accepts_legacy_labels_and_decodes_with_their_encoding()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, """
            const ascii = new TextDecoder(' ASCII ');
            const cyrillic = new TextDecoder('koi8-r');
            let replacement = '';
            try { new TextDecoder('iso-2022-kr'); } catch (err) { replacement = err.name; }
            globalThis.result = [ascii.encoding, ascii.decode(new Uint8Array([0x41, 0x80, 0xe9])),
                cyrillic.encoding, cyrillic.decode(new Uint8Array([0xc4, 0xc1])), replacement].join(':');
            """);
        env.Runtime.GetGlobal("result").AsString.Should().Be("windows-1252:A€é:koi8-r:да:RangeError");
    }

    [TestMethod]
    [Spec.Spec("webidl", "https://webidl.spec.whatwg.org/#es-buffer-source-types")]
    public void Codec_views_distinguish_fixed_shared_detached_and_growable_storage()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, """
            const e = new TextEncoder(), d = new TextDecoder(), shared = new SharedArrayBuffer(4);
            const dest = new Uint8Array(shared, 1, 2);
            e.encodeInto('é', dest);
            const backing = new ArrayBuffer(4), detached = new Uint8Array(backing, 2);
            const text = d.decode(detached, {get stream() {backing.transfer(); return false;}});
            const empty = e.encodeInto('x', detached);
            const errors = [];
            for (const act of [() => d.decode(new SharedArrayBuffer(2, {maxByteLength: 4})),
                () => e.encodeInto('x', new Uint8ClampedArray(2)),
                () => new TextDecoder('utf-8', {fatal: true}).decode(new Uint8Array([255]))]) {
                try { act(); } catch (err) { errors.push(err.name); }
            }
            globalThis.result = [d.decode(dest), new Uint8Array(shared).join(','), text, empty.read,
                empty.written, errors.join(',')].join(':');
            """);
        env.Runtime.GetGlobal("result").AsString.Should().Be("é:0,195,169,0::0:0:TypeError,TypeError,TypeError");
    }

    [TestMethod]
    [Spec.Spec("webidl", "https://webidl.spec.whatwg.org/#interface-object")]
    public async Task Data_constructors_convert_before_prototype_but_read_buffer_bytes_after_it()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, """
            const log = [], bytes = new Uint8Array([65]), sentinel = {};
            const target = new Proxy(function(){}, {get(t, k) {
                if (k === 'prototype') {log.push(k); bytes[0] = 66; return Blob.prototype;}
                return t[k];
            }});
            const blob = Reflect.construct(Blob, [[{toString() {log.push('part'); return 'x';}}, bytes]], target);
            const throwing = new Proxy(function(){}, {get(t, k) {throw sentinel;}});
            for (const [C, args] of [[Headers, [[['bad:name', 'v']]]], [TextDecoder, ['bad-label']]]) {
                try { Reflect.construct(C, args, throwing); } catch (err) {log.push(err === sentinel);}
            }
            blob.text().then(value => globalThis.result = log.join(',') + ':' + value);
            """);
        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("result").IsString);
        env.Runtime.GetGlobal("result").AsString.Should().Be("part,prototype,true,true:xB");
    }

    [TestMethod]
    public async Task Blob_file_and_response_body_readers_work()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, @"
            globalThis.blobText = null;
            globalThis.fileName = null;
            globalThis.fileType = null;
            globalThis.responseBlobType = null;
            var blob = new Blob(['hello'], { type: 'text/plain' });
            var file = new File(['data'], 'note.txt', { type: 'text/plain', lastModified: 123 });
            var copy = structuredClone(file);
            var data = new FormData();
            data.append('upload', copy, 'renamed.txt');
            globalThis.copyOk = copy instanceof File && copy instanceof Blob && copy !== file &&
                data.get('upload') === copy && copy.name === 'note.txt' && copy.lastModified === 123;
            blob.text().then(function(t) {
                globalThis.blobText = t;
                globalThis.fileName = file.name + ':' + file.lastModified;
                globalThis.fileType = file.type;
                return new Response(blob).blob();
            }).then(function(b) {
                globalThis.responseBlobType = b.type + ':' + b.size;
            });
        ");

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("responseBlobType").IsString);
        env.Runtime.GetGlobal("blobText").AsString.Should().Be("hello");
        env.Runtime.GetGlobal("fileName").AsString.Should().Be("note.txt:123");
        env.Runtime.GetGlobal("fileType").AsString.Should().Be("text/plain");
        env.Runtime.GetGlobal("responseBlobType").AsString.Should().Be("text/plain:5");
        env.Runtime.GetGlobal("copyOk").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public async Task FormData_and_response_formData_use_url_encoded_entries()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, @"
            globalThis.first = null;
            globalThis.all = null;
            globalThis.parsed = null;
            var fd = new FormData();
            fd.append('a', '1');
            fd.append('a', '2');
            globalThis.first = fd.get('a');
            globalThis.all = fd.getAll('a').length;
            var r = new Response('x=one&y=two+words', {
                headers: { 'Content-Type': 'application/x-www-form-urlencoded' }
            });
            r.formData().then(function(form) {
                globalThis.parsed = form.get('x') + ':' + form.get('y');
            });
        ");

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("parsed").IsString);
        env.Runtime.GetGlobal("first").AsString.Should().Be("1");
        env.Runtime.GetGlobal("all").AsNumber.Should().Be(2);
        env.Runtime.GetGlobal("parsed").AsString.Should().Be("one:two words");
    }

    [TestMethod]
    [Starling.Spec.Spec("fetch", "https://fetch.spec.whatwg.org/#dom-body-formdata", "Body mixin: formData()")]
    public async Task FormData_reads_a_multipart_body_and_rejects_a_malformed_one()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, """
            globalThis.parsed = null;
            var fd = new FormData();
            fd.append('t', 'text');
            fd.append('f', new Blob(['bytes'], { type: 'text/csv' }), 'a.csv');
            var bad = new Response('--B\r\nno headers', { headers: { 'Content-Type': 'multipart/form-data; boundary=B' } });
            Promise.all([
              new Request('https://example.test/', { method: 'POST', body: fd }).formData(),
              bad.formData().then(function () { return 'resolved'; }, function (e) { return e.name; }),
            ]).then(function (results) {
              var form = results[0];
              var file = form.get('f');
              return file.text().then(function (text) {
                globalThis.parsed = [form.get('t'), file instanceof File, file.name, file.type, text, results[1]].join(',');
              });
            });
            """);

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("parsed").IsString);
        env.Runtime.GetGlobal("parsed").AsString.Should().Be("text,true,a.csv,text/csv,bytes,TypeError");
    }

    [TestMethod]
    [Starling.Spec.Spec("html", "https://html.spec.whatwg.org/multipage/structured-data.html#structureddeserialize", "2.7.7")]
    public void Structured_clone_keeps_each_typed_array_kind_and_backing_buffer()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, """
            var types = [Int8Array, Uint8Array, Uint8ClampedArray, Int16Array, Uint16Array, Int32Array,
                Uint32Array, Float16Array, Float32Array, Float64Array, BigInt64Array, BigUint64Array];
            var buffer = new ArrayBuffer(32);
            var copy = structuredClone({ buffer, views: types.map(T => new T(buffer, 8, 2)) });
            globalThis.match = copy.buffer !== buffer && copy.views.every((v, i) => v.buffer === copy.buffer
                && v.byteOffset === 8 && v.length === 2 && Object.getPrototypeOf(v) === types[i].prototype
                && Object.prototype.toString.call(v) === '[object ' + types[i].name + ']');
            """);
        env.Runtime.GetGlobal("match").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Text_encoding_base64_structuredClone_and_dom_exception_are_available()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, @"
            var bytes = new TextEncoder().encode('hi');
            globalThis.decoded = new TextDecoder().decode(bytes);
            var dest = new Uint8Array([11, 22, 33, 44, 55, 66, 77]);
            var part = new TextEncoder().encodeInto('A😀é', dest.subarray(1, 6));
            globalThis.partial = part.read + ':' + part.written + ':' + dest.join(',');
            var resized = new ArrayBuffer(4, { maxByteLength: 4 });
            var tail = new Uint8Array(resized, 2);
            resized.resize(1);
            try { new TextEncoder().encodeInto('x', tail); } catch (e) { globalThis.resizeError = e.name; }
            var bomBytes = new Uint8Array([239, 187, 191, 65]);
            globalThis.bom = new TextDecoder().decode(bomBytes) + ':' + new TextDecoder('utf-8', { ignoreBOM: true }).decode(bomBytes).length;
            globalThis.byteInfo = bytes.length + ':' + bytes[0] + ':' + bytes[1];
            globalThis.b64 = btoa('Starling');
            globalThis.unpadded = atob('YQ');
            globalThis.plain = atob(globalThis.b64);
            var source = { a: 1 };
            source.self = source;
            var copy = structuredClone(source);
            globalThis.cloneOk = copy !== source && copy.self === copy && copy.a === 1;
            var ex = new DOMException('nope', 'DataCloneError');
            globalThis.dom = ex.name + ':' + ex.message + ':' + ex.code + ':' + DOMException.DATA_CLONE_ERR;
        ");

        env.Runtime.GetGlobal("decoded").AsString.Should().Be("hi");
        env.Runtime.GetGlobal("partial").AsString.Should().Be("3:5:11,65,240,159,152,128,77");
        env.Runtime.GetGlobal("resizeError").AsString.Should().Be("TypeError");
        env.Runtime.GetGlobal("bom").AsString.Should().Be("A:2");
        env.Runtime.GetGlobal("byteInfo").AsString.Should().Be("2:104:105");
        env.Runtime.GetGlobal("b64").AsString.Should().Be("U3Rhcmxpbmc=");
        env.Runtime.GetGlobal("unpadded").AsString.Should().Be("a");
        env.Runtime.GetGlobal("plain").AsString.Should().Be("Starling");
        env.Runtime.GetGlobal("cloneOk").AsBool.Should().BeTrue();
        env.Runtime.GetGlobal("dom").AsString.Should().Be("DataCloneError:nope:25:25");
    }
}
