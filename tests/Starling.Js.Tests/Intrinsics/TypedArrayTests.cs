using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;
namespace Starling.Js.Tests.Intrinsics;

[TestClass]
public class TypedArrayTests
{
    [TestMethod]
    public void ArrayBuffer_allocates_reports_length_slices_and_detects_views()
    {
        Eval("var b = new ArrayBuffer(8); b.byteLength;").AsNumber.Should().Be(8);
        Eval("var b = new ArrayBuffer(8); var s = b.slice(2, 6); s.byteLength;").AsNumber.Should().Be(4);
        Eval("var b = new ArrayBuffer(4); var a = new Uint8Array(b); a[1] = 99; var s = b.slice(1, 3); var v = new Uint8Array(s); v[0];").AsNumber.Should().Be(99);
        Eval("ArrayBuffer.isView(new Uint8Array(2));").AsBool.Should().BeTrue();
        Eval("ArrayBuffer.isView(new DataView(new ArrayBuffer(2)));").AsBool.Should().BeTrue();
        Eval("ArrayBuffer.isView(new ArrayBuffer(2));").AsBool.Should().BeFalse();
        Action tooLarge = () => Eval("new ArrayBuffer(2147483648);");
        tooLarge.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void DataView_round_trips_numeric_types_endianness_and_bounds()
    {
        Eval("var d = new DataView(new ArrayBuffer(32)); d.setInt8(0, -1); d.getInt8(0);").AsNumber.Should().Be(-1);
        Eval("var d = new DataView(new ArrayBuffer(32)); d.setUint8(0, 255); d.getUint8(0);").AsNumber.Should().Be(255);
        Eval("var d = new DataView(new ArrayBuffer(32)); d.setInt16(0, 0x1234, false); d.getUint8(0) + d.getUint8(1);").AsNumber.Should().Be(0x12 + 0x34);
        Eval("var d = new DataView(new ArrayBuffer(32)); d.setInt16(0, 0x1234, true); d.getUint8(0);").AsNumber.Should().Be(0x34);
        Eval("var d = new DataView(new ArrayBuffer(32)); d.setUint16(0, 65535, true); d.getUint16(0, true);").AsNumber.Should().Be(65535);
        Eval("var d = new DataView(new ArrayBuffer(32)); d.setInt32(0, -123456, true); d.getInt32(0, true);").AsNumber.Should().Be(-123456);
        Eval("var d = new DataView(new ArrayBuffer(32)); d.setUint32(0, 4000000000, false); d.getUint32(0, false);").AsNumber.Should().Be(4000000000);
        Eval("var d = new DataView(new ArrayBuffer(32)); d.setFloat32(0, 1.5, true); d.getFloat32(0, true);").AsNumber.Should().BeApproximately(1.5, 0.0001);
        Eval("var d = new DataView(new ArrayBuffer(32)); d.setFloat64(0, -3.25, false); d.getFloat64(0, false);").AsNumber.Should().Be(-3.25);
        Eval("var d = new DataView(new ArrayBuffer(32)); d.setBigInt64(0, 12345n, true); d.getBigInt64(0, true) === 12345n;").AsBool.Should().BeTrue();
        Eval("var d = new DataView(new ArrayBuffer(32)); d.setBigUint64(0, 12345n, false); d.getBigUint64(0, false) === 12345n;").AsBool.Should().BeTrue();
        Eval("var b = new ArrayBuffer(8); var d = new DataView(b, 2, 4); d.byteOffset + d.byteLength + d.buffer.byteLength;").AsNumber.Should().Be(14);
        Action badCtor = () => Eval("new DataView(new ArrayBuffer(4), 5);");
        Action badRead = () => Eval("var d = new DataView(new ArrayBuffer(4)); d.getFloat64(0);");
        badCtor.Should().Throw<JsThrow>();
        badRead.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void TypedArray_constructors_cover_length_buffer_array_like_and_copy()
    {
        Eval("var a = new Uint8Array(3); a.length + a.byteLength + a.byteOffset;").AsNumber.Should().Be(6);
        Eval("var b = new ArrayBuffer(4); var a = new Uint8Array(b); var c = new Uint8Array(b); a[0] = 7; c[0];").AsNumber.Should().Be(7);
        Eval("var b = new ArrayBuffer(8); var a = new Uint16Array(b, 2, 2); a.length + a.byteOffset + a.byteLength;").AsNumber.Should().Be(8);
        Eval("var a = new Uint8Array({0: 5, 1: 6, length: 2}); a[0] + a[1] + a.length;").AsNumber.Should().Be(13);
        Eval("var a = new Uint8Array({0: 5, 1: 6, length: 2}); var b = new Uint8Array(a); a[0] = 9; b[0];").AsNumber.Should().Be(5);
        Eval("Uint8Array.of(1, 2, 3).length;").AsNumber.Should().Be(3);
        Eval("Uint8Array.from({0: 2, 1: 3, length: 2}, function(v) { return v * 2; })[1];").AsNumber.Should().Be(6);
    }

    [TestMethod]
    public void TypedArray_indexed_access_converts_per_element_type()
    {
        Eval("var a = new Uint8Array(1); a[0] = 300; a[0];").AsNumber.Should().Be(44);
        Eval("var a = new Int8Array(1); a[0] = 255; a[0];").AsNumber.Should().Be(-1);
        Eval("var a = new Uint16Array(1); a[0] = 65537; a[0];").AsNumber.Should().Be(1);
        Eval("var a = new Int16Array(1); a[0] = 65535; a[0];").AsNumber.Should().Be(-1);
        Eval("var a = new Uint32Array(1); a[0] = -1; a[0];").AsNumber.Should().Be(4294967295);
        Eval("var a = new Int32Array(1); a[0] = 4294967295; a[0];").AsNumber.Should().Be(-1);
        Eval("var a = new Float32Array(1); a[0] = 1.25; a[0];").AsNumber.Should().BeApproximately(1.25, 0.0001);
        Eval("var a = new Float64Array(1); a[0] = -9.5; a[0];").AsNumber.Should().Be(-9.5);
        Eval("var a = new BigInt64Array(1); a[0] = -99n; a[0] === -99n;").AsBool.Should().BeTrue();
        Eval("var a = new BigUint64Array(1); a[0] = 99n; a[0] === 99n;").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Constructors_reject_negative_indexes_and_misaligned_buffer_lengths()
    {
        ((Action)(() => Eval("new ArrayBuffer(-1);"))).Should().Throw<JsThrow>();
        ((Action)(() => Eval("new Uint8Array(-1);"))).Should().Throw<JsThrow>();
        ((Action)(() => Eval("new DataView(new ArrayBuffer(4), -1);"))).Should().Throw<JsThrow>();
        ((Action)(() => Eval("new Uint8Array(new ArrayBuffer(4), -1);"))).Should().Throw<JsThrow>();
        ((Action)(() => Eval("new Uint16Array(new ArrayBuffer(3));"))).Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void BigInt_typed_arrays_use_bigint_values_and_reject_numbers()
    {
        Eval("var a = new BigInt64Array(1); a[0] = -99n; a[0] === -99n;").AsBool.Should().BeTrue();
        Eval("var a = new BigUint64Array(1); a[0] = -1n; a[0] === 18446744073709551615n;").AsBool.Should().BeTrue();
        Eval("BigInt64Array.of(1n, 2n)[1] === 2n;").AsBool.Should().BeTrue();
        Eval("var a = new BigInt64Array({0: 2n, length: 1}); a[0] === 2n;").AsBool.Should().BeTrue();
        Eval("var a = new BigInt64Array([1n, -2n]); var b = new BigInt64Array(a); b[1] === -2n;").AsBool.Should().BeTrue();
        ((Action)(() => Eval("BigInt64Array.of(1);"))).Should().Throw<JsThrow>();
        ((Action)(() => Eval("Uint8Array.of(1n);"))).Should().Throw<JsThrow>();
        ((Action)(() => Eval("new BigInt64Array(new Uint8Array([1]));"))).Should().Throw<JsThrow>();
        ((Action)(() => Eval("new Uint8Array(new BigInt64Array([1n]));"))).Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void DataView_BigInt_methods_use_bigints_wrap_and_reject_numbers()
    {
        Eval("var d = new DataView(new ArrayBuffer(8)); d.setBigInt64(0, 9223372036854775808n, true); d.getBigInt64(0, true) === -9223372036854775808n;").AsBool.Should().BeTrue();
        Eval("var d = new DataView(new ArrayBuffer(8)); d.setBigUint64(0, -1n, true); d.getBigUint64(0, true) === 18446744073709551615n;").AsBool.Should().BeTrue();
        ((Action)(() => Eval("var d = new DataView(new ArrayBuffer(8)); d.setBigInt64(0, 1);"))).Should().Throw<JsThrow>();
        ((Action)(() => Eval("var d = new DataView(new ArrayBuffer(8)); d.setInt8(0, 1n);"))).Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void Species_getters_return_this_constructor()
    {
        Eval("ArrayBuffer[Symbol.species] === ArrayBuffer;").AsBool.Should().BeTrue();
        Eval("Uint8Array[Symbol.species] === Uint8Array;").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Uint8ClampedArray_clamps_and_rounds_values()
    {
        Eval("var a = new Uint8ClampedArray(4); a[0] = NaN; a[1] = 1000; a[2] = -1; a[3] = 2.5; a[0] + a[1] + a[2] + a[3];").AsNumber.Should().Be(257);
    }

    [TestMethod]
    public void Subarray_shares_buffer_and_slice_copies()
    {
        Eval("var a = new Uint8Array({0:1,1:2,2:3,length:3}); var s = a.subarray(1); s[0] = 9; a[1];").AsNumber.Should().Be(9);
        Eval("var a = new Uint8Array({0:1,1:2,2:3,length:3}); var s = a.slice(1); s[0] = 9; a[1];").AsNumber.Should().Be(2);
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-%typedarray%.prototype.fill", "23.2.3.9 %TypedArray%.prototype.fill")]
    public void Fill_converts_the_value_once_before_the_range_arguments()
    {
        // Steps 4-5 coerce value once; steps 6-11 then read start and end.
        Eval("var n = 1; var a = new Float64Array(2); a.fill({ valueOf() { return n++; } }); n * 100 + a[0] * 10 + a[1];").AsNumber.Should().Be(211);
        Eval("var n = 1n; var a = new BigInt64Array(2); a.fill({ valueOf() { return n++; } }); n === 2n && a[0] === 1n && a[1] === 1n;").AsBool.Should().BeTrue();
        Eval("var log = []; new Uint8Array(2).fill({ valueOf() { log.push('value'); return 1; } }, { valueOf() { log.push('start'); return 0; } }, { valueOf() { log.push('end'); return 2; } }); log.join();").AsString.Should().Be("value,start,end");
        Action bigIntIntoNumberArray = () => Eval("new Uint8Array(1).fill(1n);");
        bigIntIntoNumberArray.Should().Throw<JsThrow>();
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-%typedarray%.prototype.fill", "23.2.3.9 %TypedArray%.prototype.fill")]
    public void Fill_revalidates_the_view_after_coercing_its_arguments()
    {
        // Step 3 fixes len at entry: a grow during valueOf does not widen the fill.
        Eval("var rab = new ArrayBuffer(1, { maxByteLength: 4 }); var ta = new Int8Array(rab); ta.fill({ valueOf() { rab.resize(4); return 123; } }); ta.length * 1000 + ta[0] + ta[1] + ta[2] + ta[3];").AsNumber.Should().Be(4123);
        // Steps 13-14 clamp to the shrunken length instead of writing past it.
        Eval("var rab = new ArrayBuffer(4, { maxByteLength: 4 }); var ta = new Int8Array(rab); ta.fill(7, { valueOf() { rab.resize(2); return 0; } }); ta.length * 100 + ta[0] + ta[1];").AsNumber.Should().Be(214);
        // Step 12 re-validates: a detach or an out-of-bounds fixed-length view is a TypeError.
        Action detachedInStart = () => Eval("var b = new ArrayBuffer(4); var ta = new Uint8Array(b); ta.fill(1, { valueOf() { b.transfer(); return 0; } });");
        detachedInStart.Should().Throw<JsThrow>();
        Action shrunkUnderFixedView = () => Eval("var rab = new ArrayBuffer(4, { maxByteLength: 8 }); var ta = new Uint8Array(rab, 0, 4); ta.fill({ valueOf() { rab.resize(2); return 3; } }, 1, 2);");
        shrunkUnderFixedView.Should().Throw<JsThrow>();
        // An immutable buffer is rejected before any argument is coerced.
        Eval("var ta = new Uint8Array(new ArrayBuffer(4).transferToImmutable()); var calls = 0; try { ta.fill({ valueOf() { calls++; return 8; } }); } catch (e) { calls += e instanceof TypeError ? 10 : 100; } calls;").AsNumber.Should().Be(10);
    }

    [TestMethod]
    public void Prototype_methods_cover_mutation_search_callbacks_and_copying()
    {
        Eval("var a = new Uint8Array(3); a.fill(4); a[0] + a[1] + a[2];").AsNumber.Should().Be(12);
        Eval("var a = new Uint8Array(4); a.set({0:7,1:8,length:2}, 1); a[0] + a[1] + a[2];").AsNumber.Should().Be(15);
        Eval("var a = new Uint8Array({0:3,1:4,2:3,length:3}); a.indexOf(3);").AsNumber.Should().Be(0);
        Eval("var a = new Uint8Array({0:3,1:4,2:3,length:3}); a.lastIndexOf(3);").AsNumber.Should().Be(2);
        Eval("var a = new Uint8Array({0:3,1:4,length:2}); a.includes(4);").AsBool.Should().BeTrue();
        Eval("var a = new Uint8Array({0:1,1:2,2:3,length:3}); a.forEach(function(v, i, o) { o[i] = v + 1; }); a[2];").AsNumber.Should().Be(4);
        Eval("var a = new Uint8Array({0:1,1:2,2:3,length:3}); var b = a.map(function(v) { return v + 1; }); b[0] + b[2] + b.length;").AsNumber.Should().Be(9);
        Eval("var a = new Uint8Array({0:1,1:2,2:3,3:4,length:4}); var b = a.filter(function(v) { return v > 2; }); b[0] + b[1] + b.length;").AsNumber.Should().Be(9);
        Eval("var a = new Uint8Array({0:1,1:2,2:3,length:3}); a.reduce(function(acc, v) { return acc + v; }, 10);").AsNumber.Should().Be(16);
        Eval("var a = new Uint8Array({0:1,1:2,2:3,length:3}); a.every(function(v) { return v > 0; });").AsBool.Should().BeTrue();
        Eval("var a = new Uint8Array({0:1,1:2,2:3,length:3}); a.some(function(v) { return v == 2; });").AsBool.Should().BeTrue();
        Eval("var a = new Uint8Array({0:1,1:2,2:3,length:3}); a.find(function(v) { return v > 1; });").AsNumber.Should().Be(2);
        Eval("var a = new Uint8Array({0:1,1:2,2:3,length:3}); a.findIndex(function(v) { return v > 1; });").AsNumber.Should().Be(1);
    }

    [TestMethod]
    public void Prototype_methods_cover_iteration_join_order_and_bytes_per_element()
    {
        Eval("var a = new Uint8Array({0:3,1:1,2:2,length:3}); a.sort(); a.join('-');").AsString.Should().Be("1-2-3");
        Eval("var a = new Uint8Array({0:1,1:2,2:3,length:3}); a.reverse(); a.join();").AsString.Should().Be("3,2,1");
        Eval("var a = new Uint8Array({0:1,1:2,2:3,length:3}); var b = a.toReversed(); b[0] + a[0];").AsNumber.Should().Be(4);
        Eval("var a = new Uint8Array({0:3,1:1,2:2,length:3}); var b = a.toSorted(); b[0] + a[0];").AsNumber.Should().Be(4);
        // §23.2.3.{19,36,7} keys/values/entries return real Array Iterators
        // (not array-likes): they expose .next() and walk via the iterator
        // protocol. The second .next() of keys/values yields index/value 1.
        Eval("var a = new Uint8Array({0:1,1:2,length:2}); a.keys().next(); a.keys().next().value;").AsNumber.Should().Be(0);
        Eval("var a = new Uint8Array({0:1,1:2,length:2}); var k = a.keys(); k.next(); k.next().value;").AsNumber.Should().Be(1);
        Eval("var a = new Uint8Array({0:1,1:2,length:2}); var v = a.values(); v.next(); v.next().value;").AsNumber.Should().Be(2);
        Eval("var a = new Uint8Array({0:1,1:2,length:2}); var e = a.entries(); e.next(); var p = e.next().value; p[0] + p[1];").AsNumber.Should().Be(3);
        Eval("var a = new Uint8Array({0:1,1:2,length:2}); var b = a['with'](1, 9); b[1] + a[1];").AsNumber.Should().Be(11);
        Eval("Uint8Array.BYTES_PER_ELEMENT + Int16Array.BYTES_PER_ELEMENT + Uint32Array.BYTES_PER_ELEMENT + Float64Array.BYTES_PER_ELEMENT;").AsNumber.Should().Be(15);
        Eval("new BigUint64Array(1).BYTES_PER_ELEMENT;").AsNumber.Should().Be(8);
    }

    [TestMethod]
    public void DataView_BigInt_large_values_round_trip_as_bigints()
    {
        Eval("var d = new DataView(new ArrayBuffer(8)); d.setBigUint64(0, 9007199254740993n, true); d.getBigUint64(0, true) === 9007199254740993n;").AsBool.Should().BeTrue();
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-uint8array.prototype.tobase64", "Uint8Array.prototype.toBase64")]
    public void Uint8Array_base64_and_hex_round_trip_with_both_alphabets()
    {
        Eval("new Uint8Array([72, 105]).toBase64();").AsString.Should().Be("SGk=");
        Eval("new Uint8Array([251, 255]).toBase64({ alphabet: 'base64url', omitPadding: true });").AsString.Should().Be("-_8");
        Eval("Uint8Array.fromBase64(' SG\\nk= ').join();").AsString.Should().Be("72,105");
        Eval("Uint8Array.fromBase64('-_8', { alphabet: 'base64url' }).join();").AsString.Should().Be("251,255");
        Eval("Uint8Array.fromHex('00fF10').toHex();").AsString.Should().Be("00ff10");
        Eval("try { Uint8Array.fromBase64('SGk', { lastChunkHandling: 'strict' }); 'none'; } catch (e) { e.constructor.name; }")
            .AsString.Should().Be("SyntaxError");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-uint8array.prototype.setfrombase64", "Uint8Array.prototype.setFromBase64")]
    public void Uint8Array_setFrom_methods_report_progress_and_keep_bytes_written_before_an_error()
    {
        Eval("var r = new Uint8Array(2).setFromHex('abcdef'); r.read + ':' + r.written;").AsString.Should().Be("4:2");
        Eval("var r = new Uint8Array(8).setFromBase64('SGVsbG8='); r.read + ':' + r.written;").AsString.Should().Be("8:5");
        Eval("var t = new Uint8Array(6); var kind; try { t.setFromBase64('SGVsbG8!'); } catch (e) { kind = e.constructor.name; } kind + ':' + t.join();")
            .AsString.Should().Be("SyntaxError:72,101,108,0,0,0");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-uint8array.prototype.tobase64", "Uint8Array.prototype.toBase64")]
    [DataRow(0, "|||")]
    [DataRow(1, "+w==|+w|-w==|-w")]
    [DataRow(2, "+/8=|+/8|-_8=|-_8")]
    [DataRow(3, "+///|+///|-___|-___")]
    public void ToBase64_respects_alphabet_and_padding_on_a_view(int length, string expected)
    {
        var encoded = Eval($$"""
            var data = new Uint8Array([0, 251, 255, 255, 0]).subarray(1, 1 + {{length}});
            [data.toBase64(), data.toBase64({omitPadding: true}),
             data.toBase64({alphabet: 'base64url'}),
             data.toBase64({alphabet: 'base64url', omitPadding: true})].join('|');
            """);
        encoded.AsString.Should().Be(expected);
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-uint8array.prototype.setfromhex", "Uint8Array.prototype.setFromHex")]
    [DataRow("aBcg", 2, "SyntaxError:9,171,9,9")]
    [DataRow("aBｃ0", 2, "SyntaxError:9,171,9,9")]
    [DataRow("aBcd0", 1, "SyntaxError:9,9,9,9")]
    [DataRow("aBcd00", 2, "4/2:9,171,205,9")]
    [DataRow("aBgg", 1, "2/1:9,171,9,9")]
    [DataRow("gg", 0, "0/0:9,9,9,9")]
    [DataRow("a", 0, "SyntaxError:9,9,9,9")]
    public void SetFromHex_writes_only_complete_pairs_inside_the_view(string hex, int length, string expected)
    {
        var result = Eval($$"""
            var bytes = new Uint8Array([9, 9, 9, 9]);
            var view = bytes.subarray(1, 1 + {{length}});
            var outcome;
            try {
                var counts = view.setFromHex('{{hex}}');
                outcome = counts.read + '/' + counts.written;
            } catch (e) {
                outcome = e.name;
            }
            outcome + ':' + bytes.join();
            """);
        result.AsString.Should().Be(expected);
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-uint8array.fromhex", "Uint8Array.fromHex")]
    [DataRow("ab0")]
    [DataRow("ab０0")]
    public void FromHex_throws_SyntaxError_for_malformed_input(string hex)
    {
        Eval($"try {{ Uint8Array.fromHex('{hex}'); 'accepted'; }} catch (e) {{ e.name; }}")
            .AsString.Should().Be("SyntaxError");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-uint8array.prototype.setfromhex", "Uint8Array.prototype.setFromHex")]
    public void SetFromHex_preserves_the_suffix_after_a_long_valid_prefix()
    {
        var result = Eval("""
            var bytes = new Uint8Array(96).fill(85);
            var error;
            try {
                bytes.setFromHex('aB'.repeat(37) + 'cg' + 'de'.repeat(58));
            } catch (e) {
                error = e.name;
            }
            error + ':' + bytes.toHex();
            """);
        result.AsString.Should().Be("SyntaxError:" + string.Concat(Enumerable.Repeat("ab", 37)) + new string('5', 118));
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
