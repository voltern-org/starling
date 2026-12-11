using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Spec;
namespace Starling.Js.Tests.Parse;

// wp:M3-69 — parse-phase early errors added in a batch (return outside a
// function, await/yield in formals and async/static contexts, optional-chain
// restrictions, coalesce-without-parens, labelled function statements in
// iteration bodies, for-of/for-in head and destructuring rules, class/object
// early errors, catch-binding conflicts). Each cluster pairs an invalid form
// (must be a JsParseException) with a valid neighbor (must parse).
[TestClass]
public class JsParserEarlyErrorTests
{
    private static void Bad(string src)
    {
        Action act = () => new JsParser(src).ParseProgram();
        act.Should().Throw<JsParseException>(src);
    }

    private static void Ok(string src)
    {
        Action act = () => new JsParser(src).ParseProgram();
        act.Should().NotThrow(src);
    }

    private static void BadModule(string src)
    {
        Action act = () => new JsParser(src).ParseModule();
        act.Should().Throw<JsParseException>(src);
    }

    private static void OkModule(string src)
    {
        Action act = () => new JsParser(src).ParseModule();
        act.Should().NotThrow(src);
    }

    // ----- return outside a function (§13.10.1) ----------------------------

    [TestMethod]
    public void Return_outside_function_is_error()
    {
        Bad("return;");
        Bad("return 1;");
        Bad("{ return; }");
        Bad("if (x) return;");
        Bad("for (;;) return;");
        Ok("function f() { return; }");
        Ok("function f() { return 1; }");
        Ok("() => { return 1; };");
        Ok("({ m() { return 1; } });");
    }

    // ----- coalesce without parentheses (§12.6) ----------------------------

    [TestMethod]
    public void Coalesce_mixed_with_logical_is_error()
    {
        Bad("a ?? b || c;");
        Bad("a ?? b && c;");
        Bad("a || b ?? c;");
        Bad("a && b ?? c;");
        Ok("a ?? (b || c);");
        Ok("(a || b) ?? c;");
        Ok("a ?? b ?? c;");
        Ok("a ?? b;");
    }

    // ----- optional chaining restrictions (§13.3.1.1) ----------------------

    [TestMethod]
    public void Optional_chain_restrictions_are_errors()
    {
        Bad("a?.b`tpl`;");          // tagged template on optional chain
        Bad("a?.b()`tpl`;");
        Bad("a?.b++;");             // postfix update on optional chain
        Bad("a?.b--;");
        Bad("--a?.b;");            // prefix update on optional chain
        Bad("++a?.b;");
        Ok("a?.b;");
        Ok("a?.b();");
        Ok("(a?.b)`tpl`;");        // parenthesis breaks the chain — valid
        Ok("a.b`tpl`;");
        Ok("a.b++;");
    }

    // ----- await in async formals / async binding (§15.8.1) ----------------

    [TestMethod]
    public void Await_in_async_arrow_formals_is_error()
    {
        Bad("async (await) => {};");
        Bad("async (x = await) => {};");
        Bad("async await => {};");
        Bad("async (a = await => {}) => {};");      // nested-arrow param position
        Bad("async (a = (await) => {}) => {};");
        Ok("async (a, b) => a;");
        Ok("async (x = 1) => x;");
        Ok("async function f() { await 1; };");      // await expr in body is fine
    }

    [TestMethod]
    public void Await_as_async_function_name_is_error()
    {
        Bad("(async function await() {});");
        Bad("(async function* await() {});");
        Ok("(async function f() {});");
        Ok("(function await() {});");               // sloppy non-async — valid
    }

    // ----- yield/await expressions in formal parameters --------------------

    [TestMethod]
    public void Yield_or_await_expr_in_formals_is_error()
    {
        Bad("function* g(x = yield) {}");
        Bad("function* g() { (x = yield) => {}; }");
        Bad("(async function* (x = await 1) {});");
        Bad("(async function* (x = yield) {});");
        Ok("function* g(x = 1) {}");
        Ok("(async function (x = 1) {});");
    }

    // ----- arrow ASI / duplicate params (§15.3) ----------------------------

    [TestMethod]
    public void Arrow_line_terminator_before_thick_arrow_is_error()
    {
        Bad("var f = ()\n=> {};");
        Bad("var f = x\n=> {};");
        Bad("var f = (a, b)\n=> {};");
        Ok("var f = () => {};");
        Ok("var f = x => x;");
    }

    [TestMethod]
    public void Duplicate_arrow_and_method_params_are_errors()
    {
        Bad("(a, a) => {};");
        Bad("async (a, a) => {};");
        Bad("({ m(a, a) {} });");
        Bad("({ async m(a, a) {} });");
        Ok("(a, b) => {};");
        Ok("({ m(a, b) {} });");
        Ok("function f(a, a) {}");                   // sloppy simple list — still legal
    }

    // ----- accessor arity (§15.4.1) ----------------------------------------

    [TestMethod]
    public void Accessor_arity_is_enforced()
    {
        Bad("({ get x(v) {} });");
        Bad("({ set x() {} });");
        Bad("({ set x(a, b) {} });");
        Bad("({ set x(...r) {} });");
        Bad("(class { get x(v) {} });");
        Bad("(class { set x() {} });");
        Bad("(class { set x(...r) {} });");
        Ok("({ get x() { return 1; }, set x(v) {} });");
        Ok("(class { get x() { return 1; } set x(v) {} });");
    }

    // ----- labelled function statement in iteration body (Annex B.3.2) -----

    [TestMethod]
    public void Labelled_function_in_iteration_body_is_error()
    {
        Bad("for (;;) lbl: function f() {}");
        Bad("for (var x in {}) lbl: function f() {}");
        Bad("for (var x of []) lbl: function f() {}");
        Bad("while (false) lbl: function f() {}");
        Bad("do lbl: function f() {} while (false);");
        Bad("if (false) a: b: function f() {}");      // §14.6.1 IsLabelledFunction, any label depth
        Ok("lbl: function f() {}");                    // sloppy single label — legal
        Ok("for (;;) { lbl: function f() {} }");        // function inside a block — legal
        Bad("if (false) lbl: function f() {}");         // §14.6.1 IsLabelledFunction
        Ok("a: b: function f() {}");                   // §B.3.1 any number of labels
        Bad("with ({}) lbl: function f() {}");
    }

    // ----- for-of / for-in head & destructuring (§14.7.5) ------------------

    [TestMethod]
    public void For_of_head_and_dstr_rules()
    {
        Bad("for (var x of [], []) {}");               // RHS is AssignmentExpression
        Bad("for (var x o\\u0066 []) ;");              // escaped 'of'
        Bad("for (async of [1]) ;");                    // bare async LHS
        Bad("for ([...x,] of [[]]) ;");                // rest-before-comma in dstr
        Ok("for (var x of []) {}");
        Ok("for (x of a) {}");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-for-statement", "14.7.4 The for Statement")]
    public void For_head_declaration_needs_an_initializer_for_const_and_patterns()
    {
        Bad("for (const x; ; ) ;");
        Bad("for (const x = 5, y; ; ) ;");
        Bad("for (const [z]; ; ) ;");
        Bad("for (let [z]; ; ) ;");
        Bad("for (var {z}; ; ) ;");
        Bad("for (var a, [b]; ; ) ;");
        Ok("for (let x, y = 5; ; ) ;");
        Ok("for (var x; ; ) ;");
        Ok("for (let [z] = [3]; ; ) ;");
        Ok("for (const [z] of []) ;");
        Ok("for (var {z} in {}) ;");
    }

    [TestMethod]
    public void For_of_rhs_is_single_assignment_expression()
    {
        Bad("for (x of a, b) {}");
        Ok("for (x of (a, b)) {}");                     // parenthesized sequence is one AssignmentExpression
        Ok("for (x of a) {}");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-destructuring-assignment", "13.15.5 Destructuring Assignment")]
    public void Rest_before_comma_in_dstr_is_error()
    {
        Bad("[...x,] = [];");
        Bad("[...x, y] = [];");
        Ok("[...x] = [];");
        Ok("[a, ...x] = [];");
        Bad("({...x,} = {});");
        Bad("for ({...x,} of [{}]) ;");
        Ok("({...x} = {});");
        Ok("({a, ...x} = {});");
        Ok("({...x,});");
    }

    // ----- cover-initialized name (§13.2.5.1) ------------------------------

    [TestMethod]
    public void Cover_initialized_name_only_valid_in_pattern()
    {
        Bad("({ a = 1 });");
        Bad("f({ a = 1 });");
        Bad("({ a = 1 } + 1);");
        Ok("({ a = 1 } = {});");
        Ok("({ a: { b = 1 } } = {});");
        Ok("({ a = 1 }) => {};");                       // arrow params reinterpret
        Ok("({ a: 1 });");
    }

    // ----- class field / static block early errors (§15.7.1) ---------------

    [TestMethod]
    public void Class_field_named_constructor_is_error()
    {
        Bad("class C { constructor; }");
        Bad("class C { 'constructor'; }");
        Bad("class C { static constructor; }");
        Ok("class C { constructor() {} }");            // a constructor METHOD is fine
        Ok("class C { foo; }");
        Ok("class C { static foo; }");
    }

    [TestMethod]
    public void Static_block_await_and_return_are_errors()
    {
        Bad("class C { static { return; } }");
        Bad("class C { static { await 0; } }");
        Bad("class C { static { (await => 0); } }");
        Bad("class C { static { class await {} } }");
        Bad("class C { static { ({ await }); } }");
        Ok("class C { static { let x = 1; } }");
        Ok("class C { static { (async () => { await 1; })(); } }");  // nested async fn resets
    }

    // ----- catch binding conflicts (§14.15.1) ------------------------------

    [TestMethod]
    public void Catch_binding_conflicts_are_errors()
    {
        Bad("try {} catch ([x, x]) {}");
        Bad("try {} catch (x) { let x; }");
        Bad("try {} catch (e) { function e() {} }");
        Ok("try {} catch (e) {}");
        Ok("try {} catch ([a, b]) {}");
        Ok("try {} catch (x) { var x; }");             // var redeclare is allowed
    }

    // ----- yield delegate / argument no-LineTerminator (§15.5) -------------

    [TestMethod]
    public void Yield_star_after_newline_is_error()
    {
        Bad("function* g() { yield\n* 1; }");
        Ok("function* g() { yield * 1; }");
        Ok("function* g() { yield\n1; }");             // ASI: bare yield then 1
    }

    // ----- shorthand reserved-word in strict mode (§13.2.5.1) --------------

    [TestMethod]
    public void Shorthand_strict_reserved_word_is_error()
    {
        Bad("'use strict'; ({ let });");
        Bad("'use strict'; ({ public });");
        Bad("'use strict'; ({ static });");
        Ok("({ let });");                              // sloppy — legal
        Ok("'use strict'; ({ foo });");
    }

    // ----- Test262 language/ parser gaps (2026-12) --------------------------

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-__proto__-property-names-in-object-initializers", "B.3.1 __proto__ Property Names in Object Initializers")]
    public void Duplicate_proto_is_allowed_only_in_assignment_patterns()
    {
        Ok("var x, y; ({ __proto__: x, __proto__: y } = {});");
        Ok("var x, y; [{ __proto__: x, __proto__: y }] = [{}];");
        Ok("({ __proto__: x, __proto__: y }) => 0;");
        Bad("({ __proto__: 1, __proto__: 2 });");
        Bad("f({ __proto__: 1, '__proto__': 2 });");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-async-arrow-function-definitions", "15.9 Async Arrow Function Definitions")]
    public void Async_arrow_parameters_allow_a_trailing_comma()
    {
        Ok("async (a,) => {};");
        Ok("async (a, b = 39,) => a;");
        Bad("async (,) => {};");
        Bad("async (a,,) => {};");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-function-definitions", "15.2 Function Definitions")]
    public void Function_declaration_name_uses_the_enclosing_await_context()
    {
        Bad("async function f() { function await() {} }");
        Bad("class C { static { function await() {} } }");
        Ok("async function await() { return 1 }");
        Ok("function f() { function await() {} }");
        Ok("function* yield() {}");
        Bad("function* g() { function* yield() {} }");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-identifiers-static-semantics-early-errors", "13.1.1 Static Semantics: Early Errors")]
    public void Await_outside_an_await_context_is_an_identifier_in_scripts()
    {
        Bad("await x;");
        Bad("function f() { await x; }");
        Bad("async function f() { function g() { await 1; } }");
        Bad("async function f() { return function () { return await x; }; }");
        Bad("var f = () => await 1;");
        Ok("var await = 1; await;");
        Ok("function f() { var await; return await + 1; }");
        Ok("await\nx;");
        Ok("async function f() { await x; }");
        Ok("var f = async () => await 1;");
        Ok("async function f() { return () => await 1; }");
        BadModule("function f() { await x; }");
        BadModule("var await;");
        OkModule("await x;");
        Bad("async function f(a = await 1) {}");
        Bad("async function f() { var await; }");
        Bad("class C { static { await; } }");
        Bad("class C { static { await 0; } }");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-identifiers-static-semantics-early-errors", "13.1.1 Static Semantics: Early Errors")]
    public void Yield_outside_a_generator_is_an_identifier_in_sloppy_scripts()
    {
        Bad("function f() { yield x; }");
        Bad("function* g() { function f() { yield 1; } }");
        Bad("'use strict'; var yield;");
        Bad("function f() { 'use strict'; yield; }");
        Bad("function* g() { var yield; }");
        Bad("function* g(a = yield) {}");
        Ok("var yield = 1; yield;");
        Ok("function* g() { yield 1; }");
        Ok("function* g() { function f() { return yield; } }");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-class-definitions-static-semantics-early-errors", "15.7.1 Static Semantics: Early Errors")]
    public void Arrow_body_in_static_block_is_not_an_await_context()
    {
        Ok("class C { static { (() => { let await; }); } }");
        Ok("class C { static { (() => { class await {} }); } }");
        Ok("class C { static { (() => { var [await] = []; }); } }");
        Ok("class C { static { (() => { var {await} = {}; }); } }");
        Ok("class C { static { (() => { try {} catch (await) {} }); } }");
        Ok("class C { static { (() => ({ await })); } }");
        Bad("class C { static { let await; } }");
        Bad("class C { static { (await) => 0; } }");
        Bad("async function f() { let await; }");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-class-definitions-static-semantics-early-errors", "15.7.1 Static Semantics: Early Errors")]
    public void Static_block_allows_new_target_and_super_property()
    {
        Ok("class C { static { new.target; } }");
        Ok("class C extends Object { static { super.x; } }");
        Bad("class C { static { super(); } }");
        Bad("class C { static { (class { [arguments]() {} }); } }");
        Bad("class C { static { () => arguments; } }");
        Ok("class C { static { (function (a = arguments) { arguments; }); } }");
        Ok("class C { static { (class { m(a = arguments) { arguments; } }); } }");
        Bad("class C { static { x: x: 0; } }");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-await", "15.8 Async Function Definitions")]
    public void Await_is_an_identifier_reference_in_script_code()
    {
        Ok("async function await() {} await instanceof Function;");
        Ok("var await; await in {};");
        Ok("var await; await ? 1 : 2;");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-conditional-operator", "13.14 Conditional Operator")]
    public void Conditional_consequent_allows_in_inside_for_header()
    {
        Ok("for (true ? '' in {} : 0; false; ) ;");
        Bad("for (true ? 0 : '' in {}; false; ) ;");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-async-arrow-function-definitions-static-semantics-early-errors", "15.9.1 Static Semantics: Early Errors")]
    public void Async_arrow_parameters_reject_await_expressions()
    {
        Bad("async(a = await/r/g) => {};");
        Bad("async(a = await) => {};");
        Bad("async function f() { async (a = await 1) => {}; }");
        Bad("async function f() { (a = await 1) => {}; }");
        Ok("var await, r, g; async(await /r/g);");
        Ok("async(a = 1) => {};");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-for-in-and-for-of-statements", "14.7.5 The for-in, for-of, and for-await-of Statements")]
    public void For_await_requires_of()
    {
        Bad("async function f() { for await (a in null); }");
        Bad("async function f() { for await (var a in null); }");
        Bad("async function f() { for await (let a in null); }");
        Bad("async function f() { for await ([a] in null); }");
        Ok("async function f() { for await (a of []); }");
        Ok("async function f() { for (a in null); }");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-keywords-and-reserved-words", "12.7.2 Keywords and Reserved Words")]
    public void Escaped_contextual_keywords_are_not_keywords()
    {
        Bad(@"im\u0070ort('x');");
        BadModule(@"im\u0070ort.meta;");
        Bad(@"function f() { new.t\u0061rget; }");
        Bad(@"\u0061sync function f(){}");
        Ok(@"var async; for (\u0061sync of [7]);");
        Ok("var async; for ((async) of [7]);");
        Ok("var async; async function f() { for await (async of [7]); }");
        Bad("var async; for (async of [7]);");
        Ok("this.let = 0; l\\u0065t // ASI\na;\nvar a;");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-keywords-and-reserved-words", "12.7.2 Keywords and Reserved Words")]
    public void Escaped_reserved_words_are_not_keywords()
    {
        Bad(@"\u0064o {} while (0)");
        Bad(@"for (var x i\u006e {}) ;");
        Bad(@"x \u0069n {}");
        Ok(@"var o = { \u0069n: 1 }; o.\u0069n");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-labelled-statements-static-semantics-early-errors", "14.13.1 Static Semantics: Early Errors")]
    public void Strict_reserved_word_is_not_a_label_in_strict_code()
    {
        Ok("let: 42");
        Ok(@"l\u0065t: 42; st\u0061tic: 1");
        Bad("'use strict'; let: 42");
        Bad("'use strict'\n let: 42");
        Bad(@"'use strict'; l\u0065t: 42");
        Bad(@"'use strict'; if (1) st\u0061tic: 42;");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-destructuring-assignment-static-semantics-early-errors", "13.15.5.1 Static Semantics: Early Errors")]
    public void Parenthesized_assignment_is_not_a_destructuring_element()
    {
        Bad("var a; [(a = 5)] = [1];");
        Bad("var a, b; ({ a: (b = 7) } = {});");
        Bad("var o = {}; [(o.x = 1)] = [];");
        Ok("var a; [(a) = 5] = [1];");
        Ok("var a, b; ({ a: (a) = 5, b } = {});");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-variable-statement", "14.3.2 Variable Statement")]
    public void Binding_pattern_declaration_needs_an_initializer()
    {
        Bad("var [a];");
        Bad("var {a};");
        Bad("let [a];");
        Bad("var x = 1, [y];");
        Ok("var [a] = [];");
        Ok("let {a} = {}, b;");
        Ok("for (var [a] of []) ;");
        Ok("for (let {a} in {}) ;");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-arrow-function-definitions", "15.3 Arrow Function Definitions")]
    public void Arrow_concise_body_in_a_for_head_keeps_the_in_restriction()
    {
        Bad("for (x => 0 in 1;;) break;");
        Ok("for (x => (0 in 1);;) break;");
        Ok("for (var f = x => { return 0 in {}; };;) break;");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-left-hand-side-expressions", "13.3 Left-Hand-Side Expressions")]
    public void Optional_chain_after_new_without_arguments_is_an_error()
    {
        Bad("new o?.C();");
        Bad("new o?.['C']();");
        Bad("new C?.();");
        Ok("new C()?.x;");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-labelled-statements-static-semantics-early-errors", "14.13.1 Static Semantics: Early Errors")]
    public void Label_identifier_rules()
    {
        Ok("yield: 1;");
        Ok(@"yi\u0065ld: 1;");
        BadModule("await: 1;");
        BadModule(@"aw\u0061it: 1;");
        BadModule("label: { label: 0; }");
        Bad("label: { label: 0; }");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-switch-statement-static-semantics-early-errors", "14.12.1 Static Semantics: Early Errors")]
    public void Switch_with_two_default_clauses_is_error()
    {
        Bad("switch (0) { default: break; default: break; }");
        Bad("switch (0) { default: case 1: default: }");
        Ok("switch (0) { case 0: default: case 1: }");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-built-in-function-objects", "13.3.12 Meta Properties")]
    public void New_target_in_top_level_arrow_is_error()
    {
        Bad("() => { new.target; };");
        Bad("() => new.target;");
        Ok("function f() { () => new.target; }");
        Ok("function f(a = new.target) {}");
        Ok("({ m(a = () => new.target) {} });");
        Bad("(a = new.target) => a;");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-performeval", "19.2.1.1 PerformEval")]
    public void Direct_eval_in_a_function_allows_new_target_but_not_return()
    {
        var inFunction = new JsParser.DirectEvalContext(
            CallerStrict: false, InFunction: true, InMethod: false, InDerivedConstructor: false);
        Action ret = () => new JsParser("return;").ParseProgram(inFunction);
        ret.Should().Throw<JsParseException>();
        Action nt = () => new JsParser("new.target;").ParseProgram(inFunction);
        nt.Should().NotThrow();
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-import-calls", "13.3.10 Import Calls")]
    public void Parenthesized_import_call_may_follow_new()
    {
        Ok("new (import(''));");
        Ok("new (function() {}, import(''));");
        Bad("new import('');");
        Ok("new (import('')).prop;");
        Bad("new import('').prop;");
        Bad("new import('')[0]();");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-object-initializer", "13.2.5 Object Initializer")]
    public void BigInt_literal_is_a_property_name()
    {
        Ok("({ 999999999999999999n: true, 1n() {} });");
        Ok("class C { 1n() {} static 2n = 1; }");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-literals-string-literals", "12.9.4 String Literals")]
    public void String_literal_may_contain_line_and_paragraph_separators()
    {
        Ok("'\u2028';");
        Ok("\"\u2029\";");
        Bad("'\n';");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-class-definitions", "15.7 Class Definitions")]
    public void Class_heritage_is_strict_code()
        => Bad("class C extends (function B() { with ({}); return B; }()) {}");

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-class-definitions", "15.7 Class Definitions")]
    public void Field_named_get_or_set_before_generator_method_uses_asi()
    {
        Ok("class A { get\n*a() {} }");
        Ok("class B { static set\n*a(x) {} }");
        Bad("class A { get *a() {} }");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-module-semantics-static-semantics-early-errors", "16.2.1.1 Static Semantics: Early Errors")]
    public void Module_export_names_must_be_well_formed()
    {
        BadModule("export { \"\\uD83D\" } from 'x';");
        BadModule("export { \"a\" as \"\\uD83D\" } from 'x';");
        BadModule("import { \"\\uD83D\" as foo } from 'x';");
        BadModule("function Foo() {} export { Foo as \"\\uD83D\" }");
        OkModule("export * as \"All\" from 'x';");
        OkModule("export { \"\\uD83D\\uDE00\" as x } from 'x';");
    }

    // ----- Decorators and auto-accessors (TC39 decorators proposal) ----------

    [Spec("tc39-decorators", "https://github.com/tc39/proposal-decorators", "Decorators")]
    [SpecFact]
    public void Decorators_parse_before_classes_and_class_elements()
    {
        Ok("@a @b.c @d.e(1) @f.#g @(h()) class C {}");
        Ok("var C = @a class {};");
        Ok("class C { @a m() {} @a static f; @a accessor x; @a get g() {} @a static #p() {} @a.b() [k] = 1; }");
        Ok("var yield; @yield class C {}");
        Ok("function await() {} @(await) class C {}");
    }

    [Spec("tc39-decorators", "https://github.com/tc39/proposal-decorators", "Decorators")]
    [SpecFact]
    public void Decorators_reject_other_targets_and_expression_forms()
    {
        Bad("@a function f() {}");
        Bad("@a let x = 1;");
        Bad("class C { @a constructor() {} }");
        Bad("class C { @a static {} }");
        Bad("if (x) @a class C {}");
        Bad("@a[b] class C {}");
        Bad("@a?.b class C {}");
        Bad("@1 class C {}");
        Bad("@a.b.(c) class C {}");
        Bad("'use strict'; @yield class C {}");
        Bad("@a export class C {}");
    }

    [Spec("tc39-decorators", "https://github.com/tc39/proposal-decorators", "Decorators")]
    [SpecFact]
    public void Decorators_go_before_or_after_export_but_not_both()
    {
        OkModule("export @a class C {}");
        OkModule("@a export class C {}");
        OkModule("export default @a class {}");
        OkModule("@a export default class {}");
        OkModule("export default @a class C {} export const x = 1;");
        BadModule("@a export @b class C {}");
        BadModule("@a export default @b class {}");
        BadModule("@a export const x = 1;");
        BadModule("@a export function f() {}");
        BadModule("@a export default function () {}");
    }

    [Spec("tc39-decorators", "https://github.com/tc39/proposal-decorators", "Decorators")]
    [SpecFact]
    public void A_decorator_naming_an_undeclared_private_name_is_rejected()
    {
        Action act = () => JsCompiler.Compile(new JsParser("class D { static { @D.#undeclared class C {} } }").ParseProgram());
        act.Should().Throw<JsParseException>();
    }

    [Spec("tc39-decorators", "https://github.com/tc39/proposal-decorators", "Class auto-accessors")]
    [SpecFact]
    public void Accessor_is_a_keyword_only_before_a_name_on_the_same_line()
    {
        Ok("class C { accessor x; accessor #p = 1; accessor [k]; accessor 'a'; accessor 1; static accessor s; }");
        Ok("class C { accessor; accessor = 1; accessor() {} static accessor; }");
        Ok("class C { accessor\n x; }");
        Bad("class C { accessor *x() {} }");
        Bad("class C { accessor x() {} }");
        Bad("class C { accessor #x; get #x() {} }");
        Bad("class C { accessor #x; #x; }");
        Bad("class C { accessor constructor; }");
        Bad("class C { static accessor prototype; }");
    }
}
