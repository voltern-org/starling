using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;
namespace Starling.Js.Tests.Intrinsics;

/// <summary>
/// End-to-end coverage for the <c>Array</c> intrinsic + dense
/// <see cref="JsArray"/> exotic (B2-4). Iterator-protocol returns
/// (<c>entries</c>/<c>keys</c>/<c>values</c>) are array snapshots until
/// B3-2 wires the real protocol; tests probe via index access.
/// </summary>
[TestClass]
public class ArrayTests
{
    [TestMethod]
    public void Array_is_registered_on_global_and_isArray_works()
    {
        var rt = new JsRuntime();
        var Array_ = rt.GetGlobal("Array");
        Array_.IsObject.Should().BeTrue();
        rt.Realm.ArrayConstructor.Should().BeSameAs(Array_.AsObject);

        Eval("Array.isArray([]);").AsBool.Should().BeTrue();
        Eval("Array.isArray({});").AsBool.Should().BeFalse();
        Eval("Array.isArray('');").AsBool.Should().BeFalse();
        Eval("Array.isArray(null);").AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void New_Array_with_no_args_is_empty_array()
    {
        var r = Eval("var a = new Array(); Array.isArray(a) + ',' + a.length;");
        r.AsString.Should().Be("true,0");
    }

    [TestMethod]
    public void New_Array_with_single_number_creates_length_holes()
    {
        var r = Eval("var a = new Array(3); Array.isArray(a) + ',' + a.length + ',' + (typeof a[0]);");
        r.AsString.Should().Be("true,3,undefined");
    }

    [TestMethod]
    public void New_Array_with_multiple_args_creates_dense_array()
    {
        var r = Eval("var a = new Array(1, 2, 3); a.length + ':' + a[0] + ',' + a[1] + ',' + a[2];");
        r.AsString.Should().Be("3:1,2,3");
    }

    [TestMethod]
    public void Array_of_treats_single_number_as_element_not_length()
    {
        var r = Eval("var a = Array.of(7); Array.isArray(a) + ',' + a.length + ',' + a[0];");
        r.AsString.Should().Be("true,1,7");
    }

    [TestMethod]
    public void Array_from_array_like_with_length_and_indices()
    {
        var r = Eval("var a = Array.from({length: 3, 0: 'a', 1: 'b', 2: 'c'}); a.length + ':' + a[0] + ',' + a[1] + ',' + a[2];");
        r.AsString.Should().Be("3:a,b,c");
    }

    [TestMethod]
    public void Array_from_with_map_fn_transforms_elements()
    {
        var r = Eval("var a = Array.from([1,2,3], function(x){return x*2;}); a[0] + ',' + a[1] + ',' + a[2];");
        r.AsString.Should().Be("2,4,6");
    }

    [TestMethod]
    public void Array_from_observes_proxy_gets_in_spec_order()
    {
        var r = Eval(@"
            var get = [];
            var p = new Proxy({ length: 2, 0: '', 1: '' }, {
                get: function(o, k) {
                    get.push(k);
                    return o[k];
                }
            });
            Array.from(p);
            (get[0] === Symbol.iterator) + ';' + get.slice(1).join(',');");

        r.AsString.Should().Be("true;length,0,1");
    }

    [TestMethod]
    public void Array_from_string_yields_per_char_array()
    {
        var r = Eval("var a = Array.from('abc'); a.length + ':' + a[0] + a[1] + a[2];");
        r.AsString.Should().Be("3:abc");
    }

    [TestMethod]
    public void Array_from_string_with_mapping_function()
    {
        var r = Eval("var a = Array.from('fff', function(s) { return parseInt(s, 16); }); a.length + ':' + a[0] + ',' + a[1] + ',' + a[2];");
        r.AsString.Should().Be("3:15,15,15");
    }

    [TestMethod]
    public void Array_from_iterator_does_not_flatten_entries()
    {
        Eval("Array.from(['hello', 'again'].values()).join(';');").AsString.Should().Be("hello;again");
        Eval("Array.from(new Map([['hello', 'world'], ['another', 'value']]).keys()).join(';');").AsString.Should().Be("hello;another");
        Eval("Array.from(['hello', 'world'].entries()).join(';');").AsString.Should().Be("0,hello;1,world");
        Eval("Array.from([, 1, 5].entries()).join(';');").AsString.Should().Be("0,;1,1;2,5");
    }

    [TestMethod]
    public void Array_iterator_has_proper_iterator_prototype_chain()
    {
        var r = Eval(@"
            var iterator = [][Symbol.iterator]();
            var proto1 = Object.getPrototypeOf(iterator);
            var proto2 = Object.getPrototypeOf(proto1);
            proto2.hasOwnProperty(Symbol.iterator) + ','
                + proto1.hasOwnProperty(Symbol.iterator) + ','
                + iterator.hasOwnProperty(Symbol.iterator) + ','
                + (iterator[Symbol.iterator]() === iterator);");

        r.AsString.Should().Be("true,false,false,true");
    }

    [TestMethod]
    public void Length_grows_when_index_assigned_past_end()
    {
        var r = Eval("var a = []; a[5] = 'x'; a.length + ',' + a[5];");
        r.AsString.Should().Be("6,x");
    }

    [TestMethod]
    public void Empty_string_array_key_is_ordinary_property()
    {
        Eval("var x = []; x[''] = 8; x[''];").AsNumber.Should().Be(8);
    }

    [TestMethod]
    public void Setting_length_smaller_truncates_indexed_slots()
    {
        var r = Eval("var a = [1,2,3,4,5,6]; a.length = 2; a.length + ',' + a[0] + ',' + (typeof a[5]);");
        r.AsString.Should().Be("2,1,undefined");
    }

    [TestMethod]
    public void Push_returns_new_length_and_appends()
    {
        var r = Eval("var a = [1,2,3]; var n = a.push(4, 5); n + ':' + a.length + ':' + a[3] + ',' + a[4];");
        r.AsString.Should().Be("5:5:4,5");
    }

    [TestMethod]
    public void Pop_returns_last_and_shrinks()
    {
        var r = Eval("var a = [1,2,3]; var v = a.pop(); v + '|' + a.length + ':' + a[0] + ',' + a[1];");
        r.AsString.Should().Be("3|2:1,2");
    }

    [TestMethod]
    public void Pop_on_empty_returns_undefined()
    {
        var r = Eval("var a = []; var v = a.pop(); (typeof v) + ':' + a.length;");
        r.AsString.Should().Be("undefined:0");
    }

    [TestMethod]
    public void Shift_removes_first_element()
    {
        var r = Eval("var a = [1,2,3]; var v = a.shift(); v + '|' + a.length + ':' + a[0] + ',' + a[1];");
        r.AsString.Should().Be("1|2:2,3");
    }

    [TestMethod]
    public void Shift_observes_proxy_gets_in_spec_order()
    {
        var r = Eval(@"
            var get = [];
            var p = new Proxy([0, 1, 2, 3], {
                get: function(o, k) {
                    get.push(k);
                    return o[k];
                }
            });
            Array.prototype.shift.call(p);
            get.join(',');");

        r.AsString.Should().Be("length,0,1,2,3");
    }

    [TestMethod]
    public void Unshift_inserts_at_front()
    {
        var r = Eval("var a = [2,3]; var n = a.unshift(0, 1); n + ':' + a[0] + ',' + a[1] + ',' + a[2] + ',' + a[3];");
        r.AsString.Should().Be("4:0,1,2,3");
    }

    [TestMethod]
    public void Splice_returns_removed_and_inserts_replacements()
    {
        var r = Eval(@"
            var a = [1,2,3,4,5];
            var removed = a.splice(1, 2, 'a', 'b');
            removed.length + ':' + removed[0] + ',' + removed[1] + ';' + a.length + ':' + a[0] + ',' + a[1] + ',' + a[2] + ',' + a[3] + ',' + a[4];
        ");
        r.AsString.Should().Be("2:2,3;5:1,a,b,4,5");
    }

    [TestMethod]
    public void Sort_default_uses_string_compare()
    {
        var r = Eval("var a = [10, 9, 1]; a.sort(); a[0] + ',' + a[1] + ',' + a[2];");
        r.AsString.Should().Be("1,10,9");
    }

    [TestMethod]
    public void Sort_with_comparator_works()
    {
        var r = Eval("var a = [3,1,2]; a.sort(function(a,b){return a-b;}); a[0] + ',' + a[1] + ',' + a[2];");
        r.AsString.Should().Be("1,2,3");
    }

    [TestMethod]
    public void Sort_is_stable_for_equal_compare_results()
    {
        var r = Eval(@"
            var items = [
                { name: 'Edward', value: 0 },
                { name: 'Sharpe', value: 0 },
                { name: 'And', value: 0 },
                { name: 'The', value: 1 },
                { name: 'Magnetic', value: 0 },
                { name: 'Zeros', value: 0 }
            ];
            items.sort(function(a, b) { return a.value - b.value; });
            items.map(function(item) { return item.name; }).join(',');");

        r.AsString.Should().Be("Edward,Sharpe,And,Magnetic,Zeros,The");
    }

    [TestMethod]
    public void ToSorted_is_stable_for_equal_compare_results()
    {
        var r = Eval(@"
            var items = [
                { name: 'Edward', value: 0 },
                { name: 'Sharpe', value: 0 },
                { name: 'And', value: 0 },
                { name: 'The', value: 1 },
                { name: 'Magnetic', value: 0 },
                { name: 'Zeros', value: 0 }
            ];
            var sorted = items.toSorted(function(a, b) { return a.value - b.value; });
            sorted.map(function(item) { return item.name; }).join(',') + ';' +
                items.map(function(item) { return item.name; }).join(',');");

        r.AsString.Should().Be("Edward,Sharpe,And,Magnetic,Zeros,The;Edward,Sharpe,And,The,Magnetic,Zeros");
    }

    [TestMethod]
    public void Reverse_mutates_in_place()
    {
        var r = Eval("var a = [1,2,3]; var b = a.reverse(); (a === b) + ':' + a[0] + ',' + a[1] + ',' + a[2];");
        r.AsString.Should().Be("true:3,2,1");
    }

    [TestMethod]
    public void ToReversed_returns_new_array_without_mutating()
    {
        var r = Eval("var a = [1,2,3]; var b = a.toReversed(); (a === b) + ':' + a[0] + a[1] + a[2] + ':' + b[0] + b[1] + b[2];");
        r.AsString.Should().Be("false:123:321");
    }

    [TestMethod]
    public void ToSorted_returns_new_sorted_array()
    {
        var r = Eval("var a = [3,1,2]; var b = a.toSorted(function(a,b){return a-b;}); a[0] + ',' + a[1] + ',' + a[2] + ';' + b[0] + ',' + b[1] + ',' + b[2];");
        r.AsString.Should().Be("3,1,2;1,2,3");
    }

    [TestMethod]
    public void With_replaces_one_index_in_a_copy()
    {
        // `with` is a reserved word but is a valid IdentifierName after `.`
        // per ES §13.3.2; B3-4-followup-a wired this in the parser.
        var r = Eval("var a = [1,2,3]; var b = a.with(1, 'x'); a[1] + ':' + b[0] + ',' + b[1] + ',' + b[2];");
        r.AsString.Should().Be("2:1,x,3");
    }

    [TestMethod]
    public void ToSpliced_returns_new_array_with_replacement()
    {
        var r = Eval("var a = [1,2,3,4]; var b = a.toSpliced(1, 2, 'a'); a.length + ':' + b.length + ':' + b[0] + ',' + b[1] + ',' + b[2];");
        r.AsString.Should().Be("4:3:1,a,4");
    }

    [TestMethod]
    public void Concat_flattens_array_args_one_level()
    {
        var r = Eval("var a = [1,2,3].concat([4,5]); var b = [1].concat(2, [3]); a.length + ',' + a[3] + ';' + b.length + ',' + b[2];");
        r.AsString.Should().Be("5,4;3,3");
    }

    [TestMethod]
    public void Concat_observes_proxy_spread_gets_in_spec_order()
    {
        var r = Eval(@"
            var get = [];
            var arr = [1];
            arr.constructor = undefined;
            var p = new Proxy(arr, {
                get: function(o, k) {
                    get.push(k);
                    return o[k];
                }
            });
            var result = Array.prototype.concat.call(p, p);
            var firstSpread = get[1] === Symbol.isConcatSpreadable;
            var secondSpread = get[4] === get[1];
            get[0] + ';' + firstSpread + ';' + get[2] + ';' + get[3] + ';' +
                secondSpread + ';' + get[5] + ';' + get[6] + ';' +
                get.length + ';' + result.join(',');");

        r.AsString.Should().Be("constructor;true;length;0;true;length;0;7;1,1");
    }

    [TestMethod]
    public void Slice_negative_start_resolves_from_end()
    {
        var r = Eval("var a = [1,2,3,4,5]; var x = a.slice(1, 4); var y = a.slice(-2); x[0] + ',' + x[1] + ',' + x[2] + ';' + y[0] + ',' + y[1];");
        r.AsString.Should().Be("2,3,4;4,5");
    }

    [TestMethod]
    public void Join_default_separator_is_comma()
    {
        var r = Eval("[1,2,3].join('-') + ';' + [null, undefined, 1].join(',');");
        r.AsString.Should().Be("1-2-3;,,1");
    }

    [TestMethod]
    public void Join_handles_nested_and_circular_arrays()
    {
        var r = Eval(@"
            var c = [1, 2, 3, 4];
            var b = [1, 2, 3, 4];
            b[1] = c;
            c[1] = b;
            Array.prototype.join.call(c);");

        r.AsString.Should().Be("1,1,,3,4,3,4");
    }

    [TestMethod]
    public void ToLocaleString_handles_nested_and_circular_arrays()
    {
        var r = Eval(@"
            var c = [1, 2, 3, 4];
            var b = [1, 2, 3, 4];
            b[1] = c;
            c[1] = b;
            Array.prototype.toLocaleString.call(c);");

        r.AsString.Should().Be("1,1,,3,4,3,4");
    }

    [TestMethod]
    public void ToString_uses_default_join()
    {
        var r = Eval("[1,2,3].toString();");
        r.AsString.Should().Be("1,2,3");
    }

    [TestMethod]
    public void ToString_falls_back_to_Object_toString_when_join_is_not_callable()
    {
        Eval("Array.prototype.toString.call(1);").AsString.Should().Be("[object Number]");
        Eval("Array.prototype.toString.call({});").AsString.Should().Be("[object Object]");
        Eval("var a = [1,2,3]; a.join = null; a.toString();").AsString.Should().Be("[object Array]");
    }

    [TestMethod]
    public void IndexOf_uses_strict_equality_NaN_returns_minus_one()
    {
        var r = Eval("[1,2,3].indexOf(2) + ',' + [NaN].indexOf(NaN);");
        r.AsString.Should().Be("1,-1");
    }

    [TestMethod]
    public void Includes_uses_SameValueZero_so_NaN_matches()
    {
        var r = Eval("[NaN].includes(NaN) + ',' + [1,2,3].includes(2) + ',' + [1,2,3].includes(99);");
        r.AsString.Should().Be("true,true,false");
    }

    [TestMethod]
    public void Map_returns_new_transformed_array()
    {
        var r = Eval("var b = [1,2,3].map(function(x){return x*2;}); b[0] + ',' + b[1] + ',' + b[2];");
        r.AsString.Should().Be("2,4,6");
    }

    [TestMethod]
    public void Filter_keeps_truthy_callback_results()
    {
        var r = Eval("var b = [1,2,3,4].filter(function(x){return x%2 === 0;}); b.length + ':' + b[0] + ',' + b[1];");
        r.AsString.Should().Be("2:2,4");
    }

    [TestMethod]
    public void Reduce_with_and_without_initial_value()
    {
        var r = Eval("[1,2,3].reduce(function(a,b){return a+b;}) + ',' + [1,2,3].reduce(function(a,b){return a+b;}, 10);");
        r.AsString.Should().Be("6,16");
    }

    [TestMethod]
    public void Every_and_some_short_circuit()
    {
        var r = Eval(@"
            [1,2,3].every(function(x){return x>0;}) + ',' +
            [1,-1,3].every(function(x){return x>0;}) + ',' +
            [1,2,3].some(function(x){return x>2;}) + ',' +
            [1,2,3].some(function(x){return x>99;});
        ");
        r.AsString.Should().Be("true,false,true,false");
    }

    [TestMethod]
    public void Find_and_findIndex_return_first_match()
    {
        var r = Eval("[1,2,3].find(function(x){return x>1;}) + ',' + [1,2,3].findIndex(function(x){return x>1;});");
        r.AsString.Should().Be("2,1");
    }

    [TestMethod]
    public void FindLast_and_findLastIndex_walk_from_end()
    {
        var r = Eval("[1,2,3,4].findLast(function(x){return x<4;}) + ',' + [1,2,3,4].findLastIndex(function(x){return x<4;});");
        r.AsString.Should().Be("3,2");
    }

    [TestMethod]
    public void Flat_default_depth_one_flattens_one_level()
    {
        var r = Eval("var b = [[1,2],[3,[4,5]]].flat(); b.length + ':' + b[0] + ',' + b[1] + ',' + b[2] + ',' + Array.isArray(b[3]);");
        r.AsString.Should().Be("4:1,2,3,true");
    }

    [TestMethod]
    public void Flat_Infinity_flattens_fully()
    {
        var r = Eval("var b = [[1,2],[3,[4,5]]].flat(Infinity); b.length + ':' + b[0] + ',' + b[1] + ',' + b[2] + ',' + b[3] + ',' + b[4];");
        r.AsString.Should().Be("5:1,2,3,4,5");
    }

    [TestMethod]
    public void FlatMap_maps_then_flattens_one_level()
    {
        var r = Eval("var b = [1,2,3].flatMap(function(x){return [x, x*10];}); b.length + ':' + b[0] + ',' + b[1] + ',' + b[2] + ',' + b[3] + ',' + b[4] + ',' + b[5];");
        r.AsString.Should().Be("6:1,10,2,20,3,30");
    }

    [TestMethod]
    public void Fill_with_default_range_fills_all()
    {
        var r = Eval("var a = [1,2,3,4]; a.fill('x'); a[0] + a[1] + a[2] + a[3];");
        r.AsString.Should().Be("xxxx");
    }

    [TestMethod]
    public void Fill_with_explicit_range_fills_only_slice()
    {
        var r = Eval("var a = [1,2,3,4,5]; a.fill('x', 1, 3); a[0] + ',' + a[1] + ',' + a[2] + ',' + a[3] + ',' + a[4];");
        r.AsString.Should().Be("1,x,x,4,5");
    }

    [TestMethod]
    public void CopyWithin_copies_in_place()
    {
        var r = Eval("var a = [1,2,3,4,5]; a.copyWithin(0, 3); a[0] + ',' + a[1] + ',' + a[2] + ',' + a[3] + ',' + a[4];");
        r.AsString.Should().Be("4,5,3,4,5");
    }

    [TestMethod]
    public void New_Array_RangeError_for_invalid_length()
    {
        // try/catch isn't compiled yet; assert via the host JsThrow surface.
        var rt = new JsRuntime();
        var program = new JsParser("new Array(-1);").ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        var act = () => new JsVm(rt).Run(chunk);
        act.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void Object_keys_returns_real_array_after_B2_4()
    {
        // The footgun fix: Object.keys etc. now return a real JsArray.
        var r = Eval("Array.isArray(Object.keys({a:1, b:2}));");
        r.AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Object_values_and_entries_return_real_arrays()
    {
        var r = Eval("Array.isArray(Object.values({a:1})) + ',' + Array.isArray(Object.entries({a:1}));");
        r.AsString.Should().Be("true,true");
    }

    [TestMethod]
    public void Array_length_property_descriptor_is_non_configurable()
    {
        // Probing through getOwnPropertyDescriptor.
        var r = Eval(@"
            var a = [1,2,3];
            var d = Object.getOwnPropertyDescriptor(a, 'length');
            d.writable + ',' + d.enumerable + ',' + d.configurable + ',' + d.value;
        ");
        r.AsString.Should().Be("true,false,false,3");
    }

    [TestMethod]
    public void Array_literal_defines_own_element_over_inherited_readonly_index()
    {
        var r = Eval(@"
            Object.defineProperty(Array.prototype, '0', {
                value: 100,
                writable: false,
                configurable: true
            });
            var a = [101];
            a.hasOwnProperty('0') + ',' + a[0];");

        r.AsString.Should().Be("true,101");
    }

    [TestMethod]
    public void Array_literal_keeps_elided_index_when_inherited_index_is_readonly()
    {
        var r = Eval(@"
            Object.defineProperty(Array.prototype, '1', {
                value: 100,
                writable: false,
                configurable: true
            });
            var a = [, 12];
            a.hasOwnProperty('1') + ',' + a[1] + ',' + a.length;");

        r.AsString.Should().Be("true,12,2");
    }

    [TestMethod]
    public void Array_literal_after_spread_appends_over_inherited_readonly_index()
    {
        var r = Eval(@"
            Object.defineProperty(Array.prototype, '0', {
                value: 100,
                writable: false,
                configurable: true
            });
            var a = [...[], 12];
            a.hasOwnProperty('0') + ',' + a[0] + ',' + a.length;");

        r.AsString.Should().Be("true,12,1");
    }

    [TestMethod]
    public void JsArray_host_side_construction_is_an_array()
    {
        var rt = new JsRuntime();
        var arr = new JsArray(rt.Realm);
        arr.Push(JsValue.Number(1));
        arr.Push(JsValue.Number(2));
        arr.Length.Should().Be(2);
        arr[0].AsNumber.Should().Be(1);
        arr[1].AsNumber.Should().Be(2);
        // The instance must round-trip through Array.isArray.
        rt.SetGlobal("h", JsValue.Object(arr));
        var program = new JsParser("Array.isArray(h);").ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        new JsVm(rt).Run(chunk).AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void JsArray_IsArrayIndex_canonical_uint32_validation()
    {
        JsArray.IsArrayIndex("0", out var i0).Should().BeTrue();
        i0.Should().Be(0u);
        JsArray.IsArrayIndex("42", out var i1).Should().BeTrue();
        i1.Should().Be(42u);
        JsArray.IsArrayIndex("00", out _).Should().BeFalse();
        JsArray.IsArrayIndex("01", out _).Should().BeFalse();
        JsArray.IsArrayIndex("-1", out _).Should().BeFalse();
        JsArray.IsArrayIndex("1.5", out _).Should().BeFalse();
        JsArray.IsArrayIndex("foo", out _).Should().BeFalse();
        JsArray.IsArrayIndex("", out _).Should().BeFalse();
        JsArray.IsArrayIndex("4294967295", out _).Should().BeFalse(); // 2^32-1 reserved
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-array.prototype.push", "23.1.3.23 Array.prototype.push")]
    [SpecFact]
    public void Push_unshift_and_splice_call_an_index_setter_added_after_earlier_pushes()
    {
        // The first pushes find no indexed prototype properties; the setters
        // added later must still run on the following appends.
        var r = Eval(
            "var log = []; var a = []; a.push(0); a.push(1);" +
            "Object.defineProperty(Object.prototype, '2', { set: function (v) { log.push('o' + v); }, configurable: true });" +
            "a.push(2); delete Object.prototype[2];" +
            "Object.defineProperty(Array.prototype, '3', { set: function (v) { log.push('a' + v); }, configurable: true });" +
            "var b = [0, 1, 2]; b.unshift(9); var c = [0, 1, 2]; c.splice(1, 0, 8); delete Array.prototype[3];" +
            "log.join() + '|' + a.length + (2 in a) + '|' + b.length + (3 in b) + '|' + c.length + (3 in c);");
        r.AsString.Should().Be("o2,a2,a2|3false|4false|4false");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ordinarysetwithowndescriptor", "10.1.9.2 OrdinarySetWithOwnDescriptor")]
    [SpecFact]
    public void Index_assignment_to_a_hole_or_append_meets_prototype_indices_added_after_earlier_writes()
    {
        // The first writes find no indexed prototype properties; the setter
        // and read-only element added later must still intercept later writes.
        var r = Eval(
            "var log = []; var a = [0, , 2, , 4]; a[1] = 1; var b = [0]; b[1] = 1;" +
            "Object.defineProperty(Array.prototype, '3', { set: function (v) { log.push('a' + v); }, configurable: true });" +
            "a[3] = 3; delete Array.prototype[3];" +
            "Object.defineProperty(Object.prototype, '2', { value: 7, writable: false, configurable: true });" +
            "b[2] = 2; delete Object.prototype[2];" +
            "log.join() + '|' + a.hasOwnProperty(1) + a.hasOwnProperty(3) + '|' + b.length + b.hasOwnProperty(2);");
        r.AsString.Should().Be("a3|truefalse|2false");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ordinaryownpropertykeys", "10.1.11.1 OrdinaryOwnPropertyKeys")]
    [SpecFact]
    public void Own_keys_keep_a_far_sparse_index_after_a_later_write_grows_the_array_past_it()
    {
        // a[100] lands far beyond the elements; a[101] then grows the array
        // over index 100 while a[100] still exists.
        var r = Eval(
            "var a = []; a[100] = 1; a[40] = 1; a[101] = 2;" +
            "var s = Object.keys(a).join() + '|' + Object.getOwnPropertyNames(a).join() + '|' + a[100];" +
            "delete a[100]; s + '|' + Object.keys(a).join() + '|' + (100 in a);");
        r.AsString.Should().Be("40,100,101|40,100,101,length|1|40,101|false");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-arrayaccumulation", "13.2.4.1 ArrayAccumulation")]
    [SpecFact]
    public void Spread_uses_a_replaced_array_iterator_next_after_earlier_spreads()
    {
        var r = Eval(
            "var a = [1, 2, 3]; var first = [...a].join();" +
            "var proto = Object.getPrototypeOf([][Symbol.iterator]()); var next = proto.next;" +
            "proto.next = function () { var r = next.call(this); if (!r.done) { r.value *= 10; } return r; };" +
            "first + '|' + [...a].join();");
        r.AsString.Should().Be("1,2,3|10,20,30");
    }

    [TestMethod]
    public void Mixed_shift_unshift_push_and_splice_keep_element_order()
    {
        // Expected value from Node.js for the same script.
        var r = Eval(
            "var a = []; for (var i = 0; i < 100; i++) a.unshift(i);" +
            "for (var i = 0; i < 50; i++) a.shift();" +
            "for (var i = 0; i < 30; i++) a.push(-i);" +
            "a.splice(10, 5, 'a', 'b'); a.splice(60, 0, 1, 2, 3, 4, 5, 6, 7); a.splice(2, 3);" +
            "a.length + ':' + a.join();");
        r.AsString.Should().Be("81:49,48,44,43,42,41,40,a,b,34,33,32,31,30,29,28,27,26,25,24,23,22,21,20,19,18,17,16,15,14,13,12,11,10,9,8,7,6,5,4,3,2,1,0,0,-1,-2,-3,-4,-5,-6,-7,-8,-9,-10,-11,-12,1,2,3,4,5,6,7,-13,-14,-15,-16,-17,-18,-19,-20,-21,-22,-23,-24,-25,-26,-27,-28,-29");
    }

    [TestMethod]
    public void Front_inserts_after_the_array_empties_reuse_the_element_buffer()
    {
        // Two front inserts followed by removals back to empty, repeated: the
        // element store must reuse its buffer. Doubling it on every cycle
        // reaches gigabytes in under 30 cycles.
        var program = new JsParser(
            "var a = []; for (var i = 0; i < 16; i++) { a.unshift(1); a.unshift(2); a.pop(); a.pop(); } a.length;").ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        var vm = new JsVm(new JsRuntime());
        var before = GC.GetAllocatedBytesForCurrentThread();
        var r = vm.Run(chunk);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        r.AsNumber.Should().Be(0);
        allocated.Should().BeLessThan(2 * 1024 * 1024);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-array", "23.1.1.1 Array ( ...values )")]
    [SpecFact]
    public void Call_with_a_constructor_receiver_is_not_a_construct()
    {
        Eval(@"
            class K { static A = Array; }
            (Object.getPrototypeOf(Array.call(Map)) === Array.prototype) + ',' + K.A(3).fill(0).join();
        ").AsString.Should().Be("true,0,0,0");
    }

    // ------------------------------------------------------- Array.fromAsync

    [Spec("ecma262", "https://tc39.es/proposal-array-from-async/#sec-array.fromAsync", "2.1.1.1 Array.fromAsync")]
    [SpecFact]
    public void FromAsync_reads_async_iterables_sync_iterables_and_array_likes()
    {
        EvalAsync(
            "async function* ag() { yield 1; yield Promise.resolve(2); }" +
            "Promise.all([Array.fromAsync(ag()), Array.fromAsync([Promise.resolve(3), 4]), Array.fromAsync({ length: 2, 0: Promise.resolve(5), 1: 6 })])" +
            "  .then(r => { done = r.map(a => a.join('+')).join(); });")
            .Should().Be("1+2,3+4,5+6");
    }

    [Spec("ecma262", "https://tc39.es/proposal-array-from-async/#sec-array.fromAsync", "2.1.1.1 Array.fromAsync")]
    [SpecFact]
    public void FromAsync_calls_mapfn_with_thisArg_and_index_and_awaits_its_result()
    {
        EvalAsync(
            "Array.fromAsync([1, 2], function (v, i) { return Promise.resolve(this.k + v * 10 + i); }, { k: 100 })" +
            "  .then(a => { done = a.join(); });")
            .Should().Be("110,121");
    }

    [Spec("ecma262", "https://tc39.es/proposal-array-from-async/#sec-array.fromAsync", "2.1.1.1 Array.fromAsync")]
    [SpecFact]
    public void FromAsync_rejects_instead_of_throwing_for_a_non_callable_mapfn()
    {
        EvalAsync(
            "var p; try { p = Array.fromAsync([], 5); } catch (e) { done = 'sync ' + e.name; }" +
            "if (p) { p.then(() => { done = 'fulfilled'; }, e => { done = e.name; }); }")
            .Should().Be("TypeError");
    }

    [Spec("ecma262", "https://tc39.es/proposal-array-from-async/#sec-array.fromAsync", "2.1.1.1 Array.fromAsync")]
    [SpecFact]
    public void FromAsync_constructs_this_after_getting_the_iterator_and_its_next_method()
    {
        EvalAsync(
            "var log = []; function C() { log.push('construct'); }" +
            "var items = { get [Symbol.iterator]() { log.push('get iterator'); return function () { log.push('call iterator');" +
            "  return { get next() { log.push('get next'); return function () { return { done: true }; }; } }; }; } };" +
            "Array.fromAsync.call(C, items).then(() => { done = log.join(); });")
            .Should().Be("get iterator,call iterator,get next,construct");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-%asyncfromsynciteratorprototype%.return", "27.1.5.2.2 %AsyncFromSyncIteratorPrototype%.return")]
    [SpecFact]
    public void FromAsync_closes_a_sync_iterator_through_the_async_from_sync_return()
    {
        // AsyncIteratorClose awaits the wrapper's promise, which itself waits
        // one job for the awaited value, so the rejection lands after t4.
        EvalAsync(
            "var log = [];" +
            "var items = { [Symbol.iterator]() { return { next() { return { value: 1, done: false }; }, return() { log.push('return');" +
            "  return { get done() { log.push('get done'); return false; }, get value() { log.push('get value'); return 'v'; } }; } }; } };" +
            "Array.fromAsync(items, () => { throw 'boom'; }).then(() => {}, e => log.push('rejected ' + e));" +
            "Promise.resolve().then(() => log.push('t1')).then(() => log.push('t2')).then(() => log.push('t3'))" +
            "  .then(() => log.push('t4')).then(() => log.push('t5')).then(() => { done = log.join(); });")
            .Should().Be("t1,return,get done,get value,t2,t3,t4,rejected boom,t5");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-%asyncfromsynciteratorprototype%.next", "27.1.5.2.1 %AsyncFromSyncIteratorPrototype%.next")]
    [SpecFact]
    public void FromAsync_awaits_the_rejected_promise_when_a_sync_next_is_abrupt()
    {
        EvalAsync(
            "var log = [];" +
            "Array.fromAsync({ [Symbol.iterator]() { return { next() { throw 'x'; } }; } }).then(() => {}, e => log.push('rejected ' + e));" +
            "Array.fromAsync({ [Symbol.iterator]() { return { next() { return 5; } }; } }).then(() => {}, e => log.push('rejected ' + e.name));" +
            "Promise.resolve().then(() => log.push('t1')).then(() => log.push('t2')).then(() => { done = log.join(); });")
            .Should().Be("t1,rejected x,rejected TypeError,t2");
    }

    // ------------------------------------------------------------- Helpers

    /// <summary>Runs <paramref name="src"/>, drains the job queue and returns the global <c>done</c>.</summary>
    private static string EvalAsync(string src)
    {
        var rt = new JsRuntime();
        var program = new JsParser("var done;" + src).ParseProgram();
        new JsVm(rt).Run(JsCompiler.CompileForEval(program));
        rt.DrainMicrotasks();
        return rt.GetGlobal("done").AsString;
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
