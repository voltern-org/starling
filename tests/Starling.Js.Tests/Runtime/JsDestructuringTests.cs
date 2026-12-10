using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;
namespace Starling.Js.Tests.Runtime;

/// <summary>
/// End-to-end parse → compile → run coverage for ECMA-262 §13.15
/// destructuring assignment and §14.3.3 destructuring binding patterns.
/// </summary>
[TestClass]
public class JsDestructuringTests
{
    [TestMethod]
    public void Array_binding_patterns_cover_defaults_holes_rest_and_nested()
    {
        Eval("let [a, b] = [1, 2]; a + b;").AsNumber.Should().Be(3);
        Eval("const [x, y, z] = [3, 4, 5]; x * 100 + y * 10 + z;").AsNumber.Should().Be(345);
        Eval("var [p, q] = [6, 7]; p + q;").AsNumber.Should().Be(13);
        Eval("let [a = 1, b = 2] = [undefined, 9]; a * 10 + b;").AsNumber.Should().Be(19);
        Eval("let [a = 1, b = 2] = [null, undefined]; (a === null ? 10 : 0) + b;").AsNumber.Should().Be(12);
        Eval("let [, , c] = [1, 2, 3]; c;").AsNumber.Should().Be(3);
        Eval("let [head, ...tail] = [1, 2, 3, 4]; head * 100 + tail.length * 10 + tail[0] + tail[2];").AsNumber.Should().Be(136);
        Eval("let [head, ...tail] = [1]; tail.length;").AsNumber.Should().Be(0);
        Eval("let [[a, b], c] = [[4, 5], 6]; a * 100 + b * 10 + c;").AsNumber.Should().Be(456);
    }

    [TestMethod]
    public void Object_binding_patterns_cover_shorthand_renames_defaults_computed_rest_and_nested()
    {
        Eval("let {x, y} = {x: 1, y: 2}; x + y;").AsNumber.Should().Be(3);
        Eval("let {x: a, y: b} = {x: 3, y: 4}; a * 10 + b;").AsNumber.Should().Be(34);
        Eval("let {x = 1, y: b = 2} = {x: undefined, y: 8}; x * 10 + b;").AsNumber.Should().Be(18);
        Eval("let {x = 1, y: b = 2} = {x: null}; (x === null ? 10 : 0) + b;").AsNumber.Should().Be(12);
        Eval("let k = 'dyn'; let {[k]: v} = {dyn: 42}; v;").AsNumber.Should().Be(42);
        Eval("let {a, b, ...rest} = {a: 1, b: 2, c: 3, d: 4}; rest.c * 10 + rest.d;").AsNumber.Should().Be(34);
        Eval("let {...rest} = {}; rest.length === undefined && rest.x === undefined;").AsBool.Should().BeTrue();
        Eval("let {a: {b, c}} = {a: {b: 5, c: 6}}; b * 10 + c;").AsNumber.Should().Be(56);
        Eval("let {arr: [x, y]} = {arr: [7, 8]}; x * 10 + y;").AsNumber.Should().Be(78);
        Eval("let {a: [x = 1, ...r], z = 9, ...rest} = {a: [undefined, 2, 3], keep: 4}; x * 1000 + r.length * 100 + r[1] * 10 + z + rest.keep;").AsNumber.Should().Be(1243);
    }

    [TestMethod]
    public void Function_and_arrow_parameters_can_destructure()
    {
        Eval("function f({x, y}, [a, b = 5]) { return x + y + a + b; } f({x: 1, y: 2}, [3]);").AsNumber.Should().Be(11);
        Eval("function f({x = 1} = {}) { return x; } f();").AsNumber.Should().Be(1);
        Eval("function f([a = 2, b] = [undefined, 3]) { return a * 10 + b; } f();").AsNumber.Should().Be(23);
        Eval("function f({x = 1} = {}) { return x; } f({x: 9});").AsNumber.Should().Be(9);
        Eval("var add = ({x, y}) => x + y; add({x: 4, y: 5});").AsNumber.Should().Be(9);
        Eval("var first = ([a, b = 6]) => a * 10 + b; first([7]);").AsNumber.Should().Be(76);
        Eval("function f({x}, [a, b = 5]) { return (x === undefined ? 10 : x) + (a === undefined ? 20 : a) + b; } f({}, []);").AsNumber.Should().Be(35);
    }

    [TestMethod]
    public void Parameter_destructuring_iterates_strings_and_boxes_primitives()
    {
        Eval("function f([a, b, c]) { return a + b + ':' + (c === undefined); } f('ab');")
            .AsString.Should().Be("ab:true");
        Eval("function f({ toFixed }, { slice }) { return toFixed === Number.prototype.toFixed && slice === String.prototype.slice; } f(2, '');")
            .AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Parameter_destructuring_supports_computed_properties_length_and_nested_rest()
    {
        Eval("var qux = 'corge'; function f({ [qux]: grault }) { return grault; } f({ corge: 'garply' });")
            .AsString.Should().Be("garply");
        Eval("((x = 42, y) => {}).length + ',' + ((x, y = 42, z) => {}).length + ',' + ((a, b = 39,) => {}).length + ',' + function({a, b}, [c, d]){}.length;")
            .AsString.Should().Be("0,1,1,2");
        Eval("function f([x, ...[y, ...z]]) { return x + ',' + y + ',' + z.join(','); } f([1, 2, 3, 4]);")
            .AsString.Should().Be("1,2,3,4");
    }

    [TestMethod]
    public void Assignment_patterns_write_existing_bindings_and_return_rhs()
    {
        Eval("var a = 0, b = 0; [a, b] = [8, 9]; a * 10 + b;").AsNumber.Should().Be(89);
        Eval("var x = 0, y = 0; ({x, y} = {x: 2, y: 3}); x * 10 + y;").AsNumber.Should().Be(23);
        Eval("var a = 0, b = 0, r; [a = 1, ...r] = [undefined, 5, 6]; a * 100 + r.length * 10 + r[1];").AsNumber.Should().Be(126);
        Eval("var b = 0, rest; ({a: {b = 4}, ...rest} = {a: {}, c: 7}); b * 10 + rest.c;").AsNumber.Should().Be(47);
        Eval("var obj = {a: 1, b: 2}; var r = ({a, b} = obj); r === obj;").AsBool.Should().BeTrue();
    }


    [TestMethod]
    public void Destructuring_edge_cases_cover_missing_values_members_and_computed_rest()
    {
        Eval("let [a = 1] = []; a;").AsNumber.Should().Be(1);
        Eval("let [a = 1] = [undefined]; a;").AsNumber.Should().Be(1);
        Eval("let [a = 1] = [null]; a === null;").AsBool.Should().BeTrue();
        Eval("let [,,] = []; 42;").AsNumber.Should().Be(42);
        Eval("let [a,,b = 4, ...r] = [1, 2, undefined, 5, 6]; a * 1000 + b * 100 + r.length * 10 + r[1];").AsNumber.Should().Be(1426);
        Eval("let {missing: value = 6} = {}; value;").AsNumber.Should().Be(6);
        Eval("let {a: {b = 2} = {}} = {}; b;").AsNumber.Should().Be(2);
        Eval("let {a: [x = 3] = []} = {}; x;").AsNumber.Should().Be(3);
        Eval("let k = 'x'; let {[k]: v = 7} = {}; v;").AsNumber.Should().Be(7);
        Eval("let k = 'a'; let {[k]: v, ...r} = {a: 1, b: 2}; v * 10 + r.b;").AsNumber.Should().Be(12);
        Eval("let k = 'a'; let {[k]: v, ...r} = {a: 1, b: 2}; r.a === undefined;").AsBool.Should().BeTrue();
        Eval("var o = {}; [o.a] = [3]; o.a;").AsNumber.Should().Be(3);
        Eval("var o = {}; ({x: o.x} = {x: 4}); o.x;").AsNumber.Should().Be(4);
        Eval("var a = 0; ({x: [a = 8]} = {x: []}); a;").AsNumber.Should().Be(8);
        Eval("var rest; ({...rest} = {}); rest.foo === undefined;").AsBool.Should().BeTrue();
        Eval("function f([a = 1]) { return a; } f([]);").AsNumber.Should().Be(1);
        Eval("function f({a: [x, ...r]}) { return x * 100 + r.length * 10 + r[0]; } f({a: [5, 6, 7]});").AsNumber.Should().Be(526);
        Eval("var f = ([a] = [9]) => a; f();").AsNumber.Should().Be(9);
        Eval("var f = ({x = 10} = {}) => x; f({x: undefined});").AsNumber.Should().Be(10);
        Eval("var a = 1, b = 2; [b, a] = [a, b]; a * 10 + b;").AsNumber.Should().Be(21);
    }

    [TestMethod]
    public void Var_destructuring_in_for_of_hoists_nested_bindings_in_strict_mode()
    {
        Eval(@"
            'use strict';
            (function() {
                var results = [];
                for (var [[x, y, z] = [4, 5, 6]] of [[]]) {
                    results.push(x, y, z);
                }
                return results.join(',');
            })();
        ").AsString.Should().Be("4,5,6");

        Eval(@"
            'use strict';
            (function() {
                for (var { a, b } of [{ a: 1, b: 2 }]) {}
                return a + ',' + b;
            })();
        ").AsString.Should().Be("1,2");
    }

    [TestMethod]
    public void Assignment_patterns_cover_holes_renames_computed_keys_and_nested_targets()
    {
        // Array assignment: holes and array-in-array nesting writing existing bindings.
        Eval("var a = 0; [, a] = [1, 2]; a;").AsNumber.Should().Be(2);
        Eval("var a = 0, b = 0; [[a], { b }] = [[1], { b: 2 }]; a * 10 + b;").AsNumber.Should().Be(12);
        // Rest into an existing binding.
        Eval("var a = 0, r; [a, ...r] = [1, 2, 3]; a * 100 + r.length * 10 + r[1];").AsNumber.Should().Be(123);
        // Object assignment: rename + default + computed key targeting existing bindings.
        Eval("var x1 = 0; ({ a: x1 } = { a: 7 }); x1;").AsNumber.Should().Be(7);
        Eval("var a = 0; ({ a = 9 } = {}); a;").AsNumber.Should().Be(9);
        Eval("var k = 'z', v = 0; ({ [k]: v } = { z: 4 }); v;").AsNumber.Should().Be(4);
        Eval("var a = 0, r; ({ a, ...r } = { a: 1, b: 2, c: 3 }); a * 100 + r.b * 10 + r.c;").AsNumber.Should().Be(123);
        // Short RHS yields undefined for missing elements.
        Eval("var a = 0, b = 0, c = 0; [a, b, c] = [1, 2]; (c === undefined ? 1 : 0) * 100 + a * 10 + b;").AsNumber.Should().Be(112);
    }

    [TestMethod]
    public void Assignment_pattern_member_targets_cover_dotted_and_computed_forms()
    {
        // Mixed identifier + dotted-member + computed-member targets in one array pattern.
        Eval("var obj = {}, arr = [], i = 0; [obj.a, arr[i]] = [5, 6]; obj.a * 10 + arr[0];").AsNumber.Should().Be(56);
        // Computed-member target inside an array pattern, with a hole before it.
        Eval("var arr = [], i = 1; [, arr[i]] = [9, 8]; arr[1];").AsNumber.Should().Be(8);
        // Object pattern writing through a member target (renamed key -> member).
        Eval("var obj = {}; ({ p: obj.a } = { p: 8 }); obj.a;").AsNumber.Should().Be(8);
        // Nested array pattern under an object property, target with default, writing a member.
        Eval("var o = {}; ({ x: [o.a = 3] } = { x: [] }); o.a;").AsNumber.Should().Be(3);
    }

    [TestMethod]
    public void Assignment_pattern_evaluation_order_is_left_to_right()
    {
        // §13.15.5: member-target reference (base + computed key) is resolved in
        // source order as each element is processed, left to right.
        Eval("var log = ''; function L(n) { log += n; return {}; } [L('a').p, L('b').q] = [1, 2]; log;")
            .AsString.Should().Be("ab");
        // Computed-key member target evaluates the key expression.
        Eval("var log = ''; var o = {}; function K() { log += 'k'; return 'p'; } [o[K()]] = [5]; log + o.p;")
            .AsString.Should().Be("k5");
        // The destructuring assignment expression evaluates to (and returns) the RHS itself.
        Eval("var rhs = { a: 1 }; var x = 0; var res = ({ a: x } = rhs); res === rhs;").AsBool.Should().BeTrue();
        Eval("var a = 0, b = 0; var rhs = [3, 4]; var res = ([a, b] = rhs); res === rhs;").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Compound_operator_with_destructuring_target_is_rejected()
    {
        // §13.15.1: a destructuring pattern only pairs with the plain `=` operator;
        // any compound form is an early SyntaxError (surfaced as JsParseException).
        var compile = () =>
        {
            var program = new JsParser("var a = 0; [a] += [1];").ParseProgram();
            JsCompiler.CompileForEval(program);
        };
        compile.Should().Throw<JsParseException>();
    }

    [TestMethod]
    public void Arrow_captures_enclosing_method_this_lexically()
    {
        // §10.2.1.1 / §13.2.5 — an arrow has no own `this`; it resolves `this`
        // to the nearest enclosing ordinary function (here the method `m`). The
        // earlier compiler used the arrow's call-time `this`, yielding undefined;
        // wp:M3-77 makes the arrow capture the method's `this` as an upvalue.
        Eval("var o = { x: 3, m() { var f = () => this.x; return f(); } }; o.m();")
            .AsNumber.Should().Be(3);
        Eval("var o = { m() { var f = () => this; return f() === this; } }; o.m();")
            .AsBool.Should().BeTrue();
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-iteratorbindinginitialization", "8.6.3 IteratorBindingInitialization")]
    public void Array_destructuring_in_a_loop_leaves_the_operand_stack_balanced()
    {
        // Each element step and each rest element must consume the iterator
        // record it reads. A leaked operand per destructuring overflows the
        // JS stack after about a thousand iterations.
        Eval("""
            var x = [1, 2, 3], sum = 0;
            for (var i = 0; i < 5000; i++) {
                var [a, b] = x;
                var [, c, ...r] = x;
                [a, ...b] = x;
                sum += a + c + r[0] + b.length;
            }
            sum;
            """).AsNumber.Should().Be(5000 * 8);
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-destructuringassignmentevaluation", "13.15.5.2 DestructuringAssignmentEvaluation")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-iteratorclose", "7.4.11 IteratorClose")]
    public void Array_assignment_pattern_closes_the_iterator_on_return_completion()
    {
        const string Iterable = """
            var log = [];
            var iterable = {};
            iterable[Symbol.iterator] = function () {
                return {
                    next() { log.push('next'); return { done: false }; },
                    return() { log.push('return'); return RET; },
                };
            };
            """;
        // A generator return() while the pattern is suspended in a default
        // or a target is a return completion: IteratorClose calls return().
        Eval(Iterable.Replace("RET", "{}", StringComparison.Ordinal) + """
            function* g() { [ {} = yield ] = iterable; log.push('unreachable'); }
            var it = g(); it.next();
            var r = it.return(7);
            log.join() + ':' + r.value + ':' + r.done;
            """).AsString.Should().Be("next,return:7:true");
        Eval(Iterable.Replace("RET", "{}", StringComparison.Ordinal) + """
            function* g() { [ {}[yield] ] = iterable; }
            var it = g(); it.next(); it.return(7);
            log.join();
            """).AsString.Should().Be("return");
        // For a return completion, an error from return() and a non-object
        // result replace the completion.
        Eval(Iterable.Replace("RET", "null", StringComparison.Ordinal) + """
            function* g() { [ x = yield ] = iterable; }
            var x, it = g(); it.next();
            try { it.return(7); 'no error'; } catch (e) { e.constructor.name; }
            """).AsString.Should().Be("TypeError");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-iteratordestructuringassignmentevaluation", "13.15.5.5 IteratorDestructuringAssignmentEvaluation")]
    public void Array_rest_member_target_is_evaluated_before_the_iterator_is_drained()
    {
        const string Iterable = """
            var nextCount = 0, returnCount = 0, x;
            var iterable = {};
            iterable[Symbol.iterator] = function () {
                return {
                    next() { nextCount++; return { done: nextCount > 10 }; },
                    return() { returnCount++; return {}; },
                };
            };
            function thrower() { throw new Error('target'); }
            """;
        Eval(Iterable + """
            try { [...{}[thrower()]] = iterable; } catch (e) { }
            nextCount + ':' + returnCount;
            """).AsString.Should().Be("0:1");
        Eval(Iterable + """
            try { [x, ...{}[thrower()]] = iterable; } catch (e) { }
            nextCount + ':' + returnCount;
            """).AsString.Should().Be("1:1");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-keyeddestructuringassignmentevaluation", "13.15.5.6 KeyedDestructuringAssignmentEvaluation")]
    public void Object_assignment_pattern_evaluates_the_target_before_reading_the_source()
    {
        Eval("""
            var log = [];
            function key(name, value) { log.push(name); return { toString() { log.push(name + '-tostring'); return value; } }; }
            var source = { get p() { log.push('get'); } };
            var target = { set q(v) { log.push('set'); } };
            ({ [key('source-key', 'p')]: (log.push('target'), target)[key('target-key', 'q')] } = source);
            log.join();
            """).AsString.Should().Be("source-key,source-key-tostring,target,target-key,get,target-key-tostring,set");
        // Object rest: the target reference is evaluated before the copy.
        Eval("""
            var log = [];
            var source = { get p() { log.push('get'); return 1; } };
            ({ ...(log.push('target'), {}).r } = source);
            log.join();
            """).AsString.Should().Be("target,get");
        // `this` in a derived constructor before super() throws before the
        // getter runs.
        Eval("""
            var log = [];
            class C extends Object {
                #f;
                constructor() {
                    var o = { get a() { log.push('get'); } };
                    try { ({ a: this.#f } = o); } catch (e) { log.push(e.constructor.name); }
                    return {};
                }
            }
            new C();
            log.join();
            """).AsString.Should().Be("ReferenceError");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-iteratorbindinginitialization", "8.6.3 IteratorBindingInitialization")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-keyedbindinginitialization", "14.3.3.3 KeyedBindingInitialization")]
    public void Assignment_to_a_const_in_a_binding_default_throws_TypeError()
    {
        // The default initializer is ordinary code, not the declaration's own
        // initialization, so it cannot write a const.
        Eval("""
            function run(body) {
                try { return String(body()); } catch (e) { return e.name; }
            }
            [
                run(function () { const K = 0; let [a = (K = 1)] = []; return K; }),
                run(function () { const K = 0; let { a = (K = 1) } = {}; return K; }),
                run(function () { const K = 0; for (let [a = (K = 1)] of [[]]) {} return K; }),
                run(function () { const K = 0; for (const [a = (K = 1)] = []; ;) { break; } return K; }),
                run(function () { const K = 0; (function ([a = (K = 1)]) {})([]); return K; }),
            ].join();
            """).AsString.Should().Be("TypeError,TypeError,TypeError,TypeError,TypeError");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-destructuring-binding-patterns-runtime-semantics-propertybindinginitialization", "14.3.3.1 PropertyBindingInitialization")]
    public void Assignment_to_a_const_in_a_computed_binding_key_throws_TypeError()
    {
        // A computed key is ordinary code, not the declaration's own
        // initialization, so it cannot write a const.
        Eval("""
            function run(body) {
                try { return String(body()); } catch (e) { return e.name; }
            }
            [
                run(function () { const K = 0; let { [K = 1]: a } = {}; return K; }),
                run(function () { const K = 0; for (let { [K = 1]: a } of [{}]) {} return K; }),
                run(function () { const K = 0; for (const { [K = 1]: a } = {}; ;) { break; } return K; }),
            ].join();
            """).AsString.Should().Be("TypeError,TypeError,TypeError");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-string-exotic-objects-getownproperty-p", "10.4.3.1 String [[GetOwnProperty]]")]
    public void Index_key_in_a_pattern_reads_the_string_character()
        => Eval("""var {0: a, 1: b, 5: c} = "xy"; [a, b, c].join();""").AsString.Should().Be("x,y,");

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-string-exotic-objects-getownproperty-p", "10.4.3.1 String [[GetOwnProperty]]")]
    public void Index_key_in_a_for_of_head_pattern_reads_the_string_character()
        => Eval("""var r = []; for (const {0: c} of ["ab"]) { r.push(c); } r.join();""").AsString.Should().Be("a");

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-getv", "7.3.3 GetV")]
    public void Index_key_past_the_string_end_reads_String_prototype_with_the_primitive_as_this()
        => Eval("""
            Object.defineProperty(String.prototype, 7, {
                configurable: true,
                get() { "use strict"; return typeof this + ":" + this; },
            });
            var {7: g} = "xy";
            delete String.prototype[7];
            g;
            """).AsString.Should().Be("string:xy");

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-iteratorclose", "7.4.11 IteratorClose")]
    public void Array_pattern_closes_with_a_return_method_added_after_earlier_closes()
        => Eval("""
            var log = [];
            var pair = [1, 2, 3];
            function take() { var [a] = pair; return a; }
            var iteratorProto = Object.getPrototypeOf(Object.getPrototypeOf([][Symbol.iterator]()));
            take(); take();
            iteratorProto.return = undefined;
            take();
            iteratorProto.return = function () { log.push("existing key"); return {}; };
            take();
            delete iteratorProto.return;
            take();
            Object.prototype.return = function () { log.push("added key"); return {}; };
            take();
            delete Object.prototype.return;
            log.join();
            """).AsString.Should().Be("existing key,added key");

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
