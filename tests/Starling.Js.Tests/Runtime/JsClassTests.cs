using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;
namespace Starling.Js.Tests.Runtime;

/// <summary>
/// End-to-end (parse → compile → run) tests for B1b-2a class declarations,
/// expressions, <c>extends</c>/<c>super</c>, accessors, static members,
/// private fields, and instance/static field initializers.
/// </summary>
[TestClass]
public class JsClassTests
{
    [TestMethod]
    public void Bare_class_constructs_instance_whose_prototype_is_class_prototype()
    {
        Eval(@"
            class Foo {}
            var f = new Foo();
            Object.getPrototypeOf(f) === Foo.prototype;
        ").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Class_declaration_is_block_scoped()
    {
        Eval(@"
            class C {}
            var c1 = C;
            {
              class C {}
              var c2 = C;
            }
            C === c1;
        ").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Method_callable_on_instance()
    {
        Eval(@"
            class Foo { greet() { return 'hi'; } }
            new Foo().greet();
        ").AsString.Should().Be("hi");
    }

    [TestMethod]
    public void Constructor_assigns_to_this()
    {
        Eval(@"
            class Foo { constructor(x) { this.x = x; } }
            new Foo(5).x;
        ").AsNumber.Should().Be(5);
    }

    [TestMethod]
    public void Getter_returns_value()
    {
        Eval(@"
            class Foo { get x() { return 1; } }
            new Foo().x;
        ").AsNumber.Should().Be(1);
    }

    [TestMethod]
    public void Getter_can_destructure_nested_members()
    {
        Eval(@"
            class Board {
                constructor() {
                    this.grid = { width: 10, height: 10 };
                }

                get width() {
                    const { grid } = this;
                    return grid.width;
                }

                get doubleWidth() {
                    const { width } = this;
                    return width * 2;
                }
            }
            var board = new Board();
            board.width + ',' + board.doubleWidth;
        ").AsString.Should().Be("10,20");
    }

    [TestMethod]
    public void Setter_writes_via_accessor()
    {
        Eval(@"
            class Foo { set x(v) { this._v = v; } }
            var f = new Foo(); f.x = 7; f._v;
        ").AsNumber.Should().Be(7);
    }

    [TestMethod]
    public void Static_method_lives_on_constructor()
    {
        Eval(@"
            class Foo { static bar() { return 42; } }
            Foo.bar();
        ").AsNumber.Should().Be(42);
    }

    [TestMethod]
    public void Extends_inherits_method_through_prototype_chain()
    {
        Eval(@"
            class A { hello() { return 'a'; } }
            class B extends A {}
            new B().hello();
        ").AsString.Should().Be("a");
    }

    [TestMethod]
    public void Super_method_calls_parent_method()
    {
        Eval(@"
            class A { greet() { return 'a'; } }
            class B extends A { greet() { return super.greet() + 'b'; } }
            new B().greet();
        ").AsString.Should().Be("ab");
    }

    [TestMethod]
    public void Super_call_in_constructor_passes_args()
    {
        Eval(@"
            class A { constructor(x) { this.x = x; } }
            class B extends A { constructor() { super(7); } }
            new B().x;
        ").AsNumber.Should().Be(7);
    }

    [TestMethod]
    public void This_before_super_throws_reference_error()
    {
        var act = () => Eval(@"
            class A {}
            class B extends A { constructor() { this.x = 1; super(); } }
            new B();
        ");
        act.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void Default_derived_constructor_forwards_args()
    {
        Eval(@"
            class A { constructor(x, y) { this.s = x + y; } }
            class B extends A {}
            new B(2, 3).s;
        ").AsNumber.Should().Be(5);
    }

    [TestMethod]
    public void Instance_field_with_literal()
    {
        Eval(@"
            class Foo { x = 5; }
            new Foo().x;
        ").AsNumber.Should().Be(5);
    }

    [TestMethod]
    public void Field_initializer_can_reference_this()
    {
        Eval(@"
            class Foo { name = 'foo'; greeting = 'hi ' + this.name; }
            new Foo().greeting;
        ").AsString.Should().Be("hi foo");
    }

    [TestMethod]
    public void Static_field_lives_on_constructor()
    {
        Eval(@"
            class Foo { static count = 0; }
            Foo.count;
        ").AsNumber.Should().Be(0);
    }

    [TestMethod]
    public void Static_block_runs_at_class_evaluation_with_this_constructor()
    {
        Eval(@"
            class Foo { static x = 1; static { this.y = 2; } }
            Foo.x + ',' + Foo.y;
        ").AsString.Should().Be("1,2");
    }

    [TestMethod]
    public void Private_field_readable_via_accessor_inside_class()
    {
        Eval(@"
            class Foo { #x = 7; get x() { return this.#x; } }
            new Foo().x;
        ").AsNumber.Should().Be(7);
    }

    [TestMethod]
    public void Private_method_callable_only_inside_class()
    {
        Eval(@"
            class Foo { #greet() { return 'hi'; } greet() { return this.#greet(); } }
            new Foo().greet();
        ").AsString.Should().Be("hi");
    }

    [TestMethod]
    public void Static_private_field_accessed_via_class()
    {
        Eval(@"
            class Foo {
                static #count = 0;
                static inc() { Foo.#count = Foo.#count + 1; return Foo.#count; }
            }
            Foo.inc();
        ").AsNumber.Should().Be(1);
    }

    [TestMethod]
    public void Class_expression_anonymous()
    {
        Eval(@"
            var F = class { x() { return 1; } };
            new F().x();
        ").AsNumber.Should().Be(1);
    }

    [TestMethod]
    public void Static_method_inheritance_through_constructor_prototype_chain()
    {
        Eval(@"
            class A { static bar() { return 42; } }
            class B extends A {}
            B.bar();
        ").AsNumber.Should().Be(42);
    }

    [TestMethod]
    public void Class_expression_with_constructor_returns_instance()
    {
        Eval(@"
            var F = class { constructor(n) { this.n = n; } };
            new F(11).n;
        ").AsNumber.Should().Be(11);
    }

    // -------------------------------------------- Private-member brand checks
    // wp:M3-66 — accessing a private member the receiver does not carry is a
    // TypeError (§13.3.4 PrivateGet/PrivateSet/PrivateElementFind); the brand is
    // installed when instance elements initialize (post-super() for a derived
    // class), so access before that throws too. The success cases confirm valid
    // private read/write/call is not regressed.

    [TestMethod]
    public void Valid_private_field_read_write_and_method_call_work()
    {
        Eval(@"
            class C {
                #x = 1;
                #m() { return this.#x; }
                read() { return this.#x; }
                bump() { this.#x = this.#x + 1; return this.#x; }
                callM() { return this.#m(); }
            }
            var c = new C();
            '' + c.read() + c.bump() + c.callM();
        ").AsString.Should().Be("122");
    }

    [TestMethod]
    public void Private_field_read_on_wrong_receiver_throws_type_error()
    {
        ExpectTypeError(@"
            class C { #x = 1; read(o) { return o.#x; } }
            new C().read({});
        ");
    }

    [TestMethod]
    public void Private_field_write_on_wrong_receiver_throws_type_error()
    {
        ExpectTypeError(@"
            class C { #x = 1; write(o) { o.#x = 5; } }
            new C().write({});
        ");
    }

    [TestMethod]
    public void Private_method_call_on_wrong_receiver_throws_type_error()
    {
        ExpectTypeError(@"
            class C { #m() { return 1; } call(o) { return o.#m(); } }
            new C().call({});
        ");
    }

    [TestMethod]
    public void Private_in_on_wrong_receiver_is_false_not_true()
    {
        Eval(@"
            class C { #x = 1; has(o) { return #x in o; } }
            var c = new C();
            (c.has(c)) && !(c.has({}));
        ").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Static_private_method_on_subclass_receiver_throws_type_error()
    {
        // §15.7.10 — only the class constructor itself carries a static private
        // member's brand; a subclass constructor receiver must throw.
        ExpectTypeError(@"
            class C { static f() { return this.#g(); } static #g() { return 42; } }
            class D extends C {}
            D.f();
        ");
    }

    [TestMethod]
    public void Static_private_method_on_own_constructor_works()
    {
        Eval(@"
            class C { static f() { return this.#g(); } static #g() { return 42; } }
            C.f();
        ").AsNumber.Should().Be(42);
    }

    [TestMethod]
    public void Static_private_field_on_subclass_receiver_throws_type_error()
    {
        ExpectTypeError(@"
            class C { static #v = 7; static read() { return this.#v; } }
            class D extends C {}
            D.read();
        ");
    }

    [TestMethod]
    public void Private_method_call_before_super_returns_throws_type_error()
    {
        // The base constructor calls this.f(), which reaches D.prototype.f and
        // calls this.#m() — but D's private method brand is not installed until
        // super() returns, so this throws (prod-private-method-before-super).
        ExpectTypeError(@"
            var C = class { constructor() { this.f(); } };
            class D extends C { f() { this.#m(); } #m() { return 42; } }
            new D();
        ");
    }

    [TestMethod]
    public void Private_field_access_before_super_returns_throws_type_error()
    {
        ExpectTypeError(@"
            var C = class { constructor() { this.f(); } };
            class D extends C { #x = 1; f() { return this.#x; } }
            new D();
        ");
    }

    [TestMethod]
    public void Private_field_access_through_proxy_throws_type_error()
    {
        // Private access is never trapped; the proxy object is not a brand
        // carrier, so reading #x with the proxy as receiver throws.
        ExpectTypeError(@"
            class C { #x = 1; x() { return this.#x; } }
            var c = new C();
            var p = new Proxy(c, {});
            p.x();
        ");
    }

    [TestMethod]
    public void Static_private_method_through_proxy_throws_type_error()
    {
        ExpectTypeError(@"
            class C { static #m() { return 1; } static x() { return this.#m(); } }
            var P = new Proxy(C, {});
            P.x();
        ");
    }

    [TestMethod]
    public void Private_method_call_through_proxy_throws_type_error_but_direct_works()
    {
        Eval(@"
            class C { #m() { return 1; } x() { return this.#m(); } }
            var c = new C();
            c.x();
        ").AsNumber.Should().Be(1);

        ExpectTypeError(@"
            class C { #m() { return 1; } x() { return this.#m(); } }
            var c = new C();
            new Proxy(c, {}).x();
        ");
    }

    // ------------------------------------------ wp:M3-77 private element fixes

    [TestMethod]
    public void Private_in_returns_true_for_instance_false_otherwise_no_crash()
    {
        // §13.10 ergonomic brand check — `#x in obj` evaluates to whether obj
        // carries the #x brand; it never crashes and yields false for a plain
        // object that lacks the brand.
        Eval(@"
            class C { #x = 1; static has(o) { return #x in o; } }
            var c = new C();
            (C.has(c) === true) && (C.has({}) === false);
        ").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Private_in_for_method_brand_is_true_on_instance()
    {
        Eval(@"
            class C { #m() { return 1; } static has(o) { return #m in o; } }
            C.has(new C());
        ").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Private_method_getter_setter_callable_on_valid_instance()
    {
        // A private method, getter, and setter all register their brand on the
        // instance, so valid access from inside the class succeeds.
        Eval(@"
            class C {
                #v = 0;
                #m() { return 7; }
                get #g() { return this.#v; }
                set #s(x) { this.#v = x; }
                run() { this.#s = 5; return this.#m() + this.#g; }
            }
            new C().run();
        ").AsNumber.Should().Be(12);
    }

    [TestMethod]
    public void Private_method_access_through_inner_arrow_succeeds()
    {
        // §10.2.1.1 — an inner arrow inherits the method's `this`, so the brand
        // check on `this.#m()` finds the instance's brand.
        Eval(@"
            class C { #m() { return 'ok'; } method() { var f = () => this.#m(); return f(); } }
            new C().method();
        ").AsString.Should().Be("ok");
    }

    [TestMethod]
    public void Private_method_call_on_wrong_receiver_via_arrow_still_throws()
    {
        ExpectTypeError(@"
            class C { #m() { return 1; } method() { var f = () => this.#m(); return f(); } }
            var c = new C(); var o = {};
            c.method.call(o);
        ");
    }

    [TestMethod]
    public void Forward_referenced_private_name_resolves()
    {
        // A method body references #later before its declaration appears in the
        // class body; CollectPrivateNames makes all private names visible first.
        Eval(@"
            class C { early() { return this.#later(); } #later() { return 99; } }
            new C().early();
        ").AsNumber.Should().Be(99);
    }

    [TestMethod]
    public void Nested_class_references_outer_private_name()
    {
        // An inner class's method references the OUTER class's private name; the
        // private-name scope of every enclosing class body is visible.
        Eval(@"
            class Outer {
                #secret = 42;
                make() {
                    var self = this;
                    class Inner { read() { return self.#secret; } }
                    return new Inner().read();
                }
            }
            new Outer().make();
        ").AsNumber.Should().Be(42);
    }

    [TestMethod]
    public void Destructuring_into_private_member_target_works_no_crash()
    {
        // §13.15 — `({a: this.#x} = obj)` and `[this.#y] = arr`: a private member
        // as a destructuring-assignment target stores through the brand-checked
        // PrivateSet (previously crashed casting PrivateNameExpression to Identifier).
        Eval(@"
            class C {
                #x = 0; #y = 0;
                load() {
                    ({ a: this.#x } = { a: 11 });
                    [this.#y] = [22];
                    return this.#x + this.#y;
                }
            }
            new C().load();
        ").AsNumber.Should().Be(33);
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#prod-MemberExpression", "13.3")]
    public void New_constructs_a_private_member_with_and_without_arguments()
    {
        Eval(@"
            class Box { constructor(v) { this.v = v === undefined ? 5 : v; } }
            class C {
                #ctor = Box;
                withArgs() { return new this.#ctor(37).v; }
                bare() { return (new this.#ctor).v; }
            }
            var c = new C();
            c.withArgs() + c.bare();
        ").AsNumber.Should().Be(42);
    }

    [TestMethod]
    public void Private_name_visible_to_direct_eval()
    {
        // §19.2.1.1 — a direct eval inherits the enclosing class's private
        // environment, so a private-member access resolves inside eval'd code.
        Eval("class C { #m = 44; getWithEval() { return eval('this.#m'); } } new C().getWithEval();")
            .AsNumber.Should().Be(44);
    }

    // §19.2.1.1 step 10 — a direct eval in a computed key runs in the class's
    // PrivateEnvironment, which ClassDefinitionEvaluation sets before the keys
    // (§15.7.14 step 6). Each class evaluation has its own Private Names. An
    // exception caught inside the eval code does not leave that environment.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-performeval", "19.2.1.1 PerformEval")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-classdefinitionevaluation", "15.7.14 ClassDefinitionEvaluation")]
    [SpecFact]
    public void Direct_eval_in_a_computed_key_uses_the_class_private_names()
    {
        Eval(@"
            function err(f) { try { return f(); } catch (e) { return e.constructor.name; } }
            function make(v) {
                var get, call, caught, nested, inner;
                class A {
                    static #x = v;
                    #m() { return v * 10; }
                    static [(get = eval('(o) => o.#x'), 'k')] = 1;
                    [(call = eval('(o) => o.#m()'), 'j')]() {}
                    static [(caught = eval('try { throw 0; } catch {} (o) => o.#x'), 'c')] = 2;
                    static [(nested = eval(""try { throw 0; } catch {} eval('(o) => o.#x')""), 'n')] = 3;
                    static [(inner = eval('try { class B { [(() => { throw 0; })()]() {} } } catch {} (o) => o.#x'), 'i')] = 4;
                }
                return [A, get, call, caught, nested, inner];
            }
            var [A1, get1, call1, caught1, nested1, inner1] = make(1), [A2, get2, call2] = make(2);
            [get1(A1), get2(A2), call1(new A1()), call2(new A2()),
             err(() => get1(A2)), err(() => call2(new A1())),
             caught1(A1), nested1(A1), inner1(A1)].join(',');
        ").AsString.Should().Be("1,2,10,20,TypeError,TypeError,1,1,1");
    }

    [TestMethod]
    public void Private_name_in_direct_eval_wrong_receiver_throws()
    {
        ExpectTypeError("class C { #m = 44; getWithEval() { return eval('this.#m'); } } class D { #m = 44; } var c = new C(); var d = new D(); c.getWithEval.call(d);");
    }

    // An arrow function has no own super binding, new.target or this: a
    // super() call inside it constructs through the enclosing derived
    // constructor and binds that constructor's this.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-super-keyword-runtime-semantics-evaluation", "13.3.7.1 Runtime Semantics: Evaluation")]
    [SpecFact]
    public void Super_call_in_arrow_binds_enclosing_constructor_this()
    {
        Eval(@"
            var count = 0;
            class A { constructor() { count++; this.a = 1; } }
            class B extends A {
                f = 'field';
                constructor() { (() => super())(); this.after = this.a + 1; }
            }
            var b = new B();
            [count, b.a, b.after, b.f, b instanceof B].join(',');
        ").AsString.Should().Be("1,1,2,field,true");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-bindthisvalue", "9.1.1.3.1 BindThisValue")]
    [SpecFact]
    public void Second_super_call_throws_reference_error_after_constructing_parent()
    {
        Eval(@"
            var count = 0;
            class A { constructor() { count++; } }
            class B extends A { constructor() { super(); try { super(); } catch (e) { this.err = e.constructor.name; } } }
            var b = new B();
            b.err + ',' + count;
        ").AsString.Should().Be("ReferenceError,2");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-arrow-function-definitions-runtime-semantics-evaluation", "15.3.4 Runtime Semantics: InstantiateArrowFunctionExpression")]
    [SpecFact]
    public void Arrow_reads_enclosing_new_target()
    {
        Eval(@"
            function F() { return () => new.target; }
            var arrow = new F();
            (arrow() === F) + ',' + (F()() === undefined);
        ").AsString.Should().Be("true,true");
    }

    // A named class has its own immutable inner binding: reassigning the
    // outer declaration does not change what the class body sees, writing the
    // inner name is a TypeError, and the heritage expression sees it in TDZ.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-classdefinitionevaluation", "15.7.14 ClassDefinitionEvaluation")]
    [SpecFact]
    public void Class_inner_name_binding_is_separate_and_immutable()
    {
        Eval(@"
            function f() {
                class C { m() { return C; } w() { C = 1; } }
                var cls = C;
                C = null;
                var err;
                try { cls.prototype.w(); } catch (e) { err = e.constructor.name; }
                return [cls.prototype.m() === cls, err].join(',');
            }
            class D { m() { return D; } }
            var d = D;
            D = null;
            f() + ',' + (d.prototype.m() === d);
        ").AsString.Should().Be("true,TypeError,true");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-classdefinitionevaluation", "15.7.14 ClassDefinitionEvaluation")]
    [SpecFact]
    public void Class_heritage_reads_inner_name_in_tdz()
    {
        Eval(@"
            var r;
            try { var x = (class x extends x {}); } catch (e) { r = e.constructor.name; }
            r;
        ").AsString.Should().Be("ReferenceError");
    }

    // §7.3.31 PrivateMethodOrAccessorAdd — installing a private method brand
    // twice on one object, or on a non-extensible object, is a TypeError.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-privatemethodoraccessoradd", "7.3.31 PrivateMethodOrAccessorAdd")]
    [SpecFact]
    public void Private_method_brand_rejects_reinstall_and_non_extensible_target()
    {
        Eval(@"
            class Base { constructor(o) { return o; } }
            class C extends Base { #m() { return 1; } has(o) { return #m in o; } }
            var obj = {};
            new C(obj);
            var twice;
            try { new C(obj); } catch (e) { twice = e.constructor.name; }
            var sealed = Object.preventExtensions({}), sealedErr;
            try { new C(sealed); } catch (e) { sealedErr = e.constructor.name; }
            [twice, sealedErr, C.prototype.has(sealed)].join(',');
        ").AsString.Should().Be("TypeError,TypeError,false");
    }

    // §7.3.27 PrivateElementFind — a private method is found through the
    // receiver's own private elements, not its prototype chain or a Proxy trap.
    // A private method is not writable, static or not.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-privateelementfind", "7.3.27 PrivateElementFind")]
    [SpecFact]
    public void Private_method_lookup_does_not_use_receiver_prototype_or_proxy()
    {
        Eval(@"
            var trapped = [];
            class Base { constructor(o) { return o; } }
            class C extends Base { #m() { return 42; } static call(o) { return o.#m(); } }
            class P { constructor() { return new Proxy(this, { get(t, k) { trapped.push(k); return t[k]; } }); } }
            class D extends P { get #g() { return 3; } read() { return this.#g; } }
            class S { static #s() {} static write() { this.#s = 0; } }
            var w;
            try { S.write(); } catch (e) { w = e.constructor.name; }
            [C.call(new C({})), new D().read(), trapped.join('|'), w].join(',');
        ").AsString.Should().Be("42,3,read,TypeError");
    }

    // §15.7.14 / §15.7.10 — accessors are named "get x"/"set x", anonymous
    // functions in field initializers take the field name, and an anonymous
    // class receives its inferred name before its static elements run.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-classfielddefinitionevaluation", "15.7.10 ClassFieldDefinitionEvaluation")]
    [SpecFact]
    public void Class_element_functions_get_spec_names()
    {
        Eval(@"
            var seen;
            class A {
                get id() {} set id(v) {}
                f = () => 1;
                static #p = function() {};
                static g = class {};
                static p() { return A.#p.name; }
            }
            var C = class { static { seen = this.name; } };
            var d = Object.getOwnPropertyDescriptor(A.prototype, 'id');
            [d.get.name, d.set.name, new A().f.name, A.p(), A.g.name, seen].join(',');
        ").AsString.Should().Be("get id,set id,f,#p,g,C");
    }

    // §15.7.14 steps 31-34 — every instance field is registered before static
    // elements run, and static fields and static blocks run in source order.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-classdefinitionevaluation", "15.7.14 ClassDefinitionEvaluation")]
    [SpecFact]
    public void Static_fields_and_blocks_run_in_source_order()
    {
        Eval(@"
            var log = [];
            class C {
                static a = log.push('a');
                static { log.push('block1'); }
                static b = log.push('b:' + new C().late);
                static { log.push('block2'); }
                late = 'late';
            }
            log.join(',');
        ").AsString.Should().Be("a,block1,b:late,block2");
    }

    // §15.7.14 — each evaluation of a class creates new Private Names, so two
    // classes from one class expression keep separate fields on one object.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-classdefinitionevaluation", "15.7.14 ClassDefinitionEvaluation")]
    [SpecFact]
    public void Each_class_evaluation_has_its_own_private_field_storage()
    {
        Eval(@"
            function make(v) {
                return class extends (class { constructor(o) { return o; } }) {
                    #x = v;
                    static g(o) { return o.#x; }
                    static s(o, w) { o.#x = w; }
                };
            }
            var o = {};
            var A = make(1), B = make(2);
            new A(o); new B(o);
            var before = A.g(o) + ',' + B.g(o);
            A.s(o, 3);
            before + '|' + A.g(o) + ',' + B.g(o);
        ").AsString.Should().Be("1,2|3,2");
    }

    // PrivateFieldAdd (nonextensible-applies-to-private) — a static private
    // field is not added to a constructor that an earlier static block froze,
    // with or without an initializer.
    [Spec("tc39-nonextensible-applies-to-private", "https://tc39.es/proposal-nonextensible-applies-to-private/#sec-privatefieldadd", "7.3.27 PrivateFieldAdd")]
    [SpecFact]
    public void Static_private_field_is_not_added_to_a_non_extensible_constructor()
    {
        Eval(@"
            function err(f) { try { f(); return 'ok'; } catch (e) { return e.constructor.name; } }
            [err(() => { class C { static { Object.preventExtensions(this); } static #x; } }),
             err(() => { class C { static { Object.preventExtensions(this); } static #x = 1; } }),
             err(() => { class C { static #x; static { Object.preventExtensions(this); } } })].join(',');
        ").AsString.Should().Be("TypeError,TypeError,ok");
    }

    // ----------------------------------------------------- Helpers

    private static void ExpectTypeError(string src)
    {
        JsThrow? caught = null;
        try { Eval(src); }
        catch (JsThrow t) { caught = t; }
        caught.Should().NotBeNull("the snippet should throw a TypeError");
        caught!.Value.IsObject.Should().BeTrue();
        // The thrown error's constructor name should be "TypeError".
        caught.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
    }

    // Each decorator logs its context; decorators of one target run last to first.
    [Spec("tc39-decorators", "https://github.com/tc39/proposal-decorators", "Decorators")]
    [SpecFact]
    [DataRow("@d('a') @d('b') class C {}", "b:class:C,a:class:C")]
    [DataRow("var o = { ['x']: @d('a') class {} }; var C = (@d('b') class {}); var s = { [Symbol('s')]: @d('c') class {} }", "a:class:x,b:class:C,c:class:[s]")]
    [DataRow("class K { static ['f'] = @d('a') class {}; static g = (@d('b') class {}) }", "a:class:f,b:class:g")]
    [DataRow("var o = { ['x']: @(v => { log.push(v.name) }) class {} }; var C = (@(v => { log.push(v.name) }) class {}); log.push(o.x.name, C.name)", "x,C,x,C")]
    [DataRow("class C { @d('m') m() {} @d('s') static #p() {} @d('f') f = 1; @d('x') accessor x; @d('g') get [k]() {} }",
        "s:method:#p:true:true:function,m:method:m:false:false:function,x:accessor:x:false:false:object,g:getter:key:false:false:function,f:field:f:false:false:undefined")]
    [DataRow("@d('c') class C { @d('m') m() {} }", "m:method:m:false:false:function,c:class:C")]
    [DataRow("try { class C { @(() => 1) m() {} } } catch (e) { log.push(e.name) }", "TypeError")]
    [DataRow("try { @(1) class C {} } catch (e) { log.push(e.name) }", "TypeError")]
    [DataRow("@d('a') class C { static { log.push('static') } }", "a:class:C,static")]
    [DataRow("class C { @d('f') f; @d('m') m() {} @d('sf') static sf; @d('sm') static sm() {} @d('x') accessor x; }",
        "sm:method:sm:true:false:function,m:method:m:false:false:function,x:accessor:x:false:false:object,sf:field:sf:true:false:undefined,f:field:f:false:false:undefined")]
    [DataRow("var o = { dec(v, c) { log.push(this === o) } }; @o.dec class C { @o.dec m() {} @(o.dec) n() {} }", "true,true,true")]
    [DataRow("var o = { dec(v, c) { log.push(this === o) } }; @(o?.dec) class C { @(o?.dec) m() {} @(o?.['dec']) n() {} @((null?.x ?? o)?.dec) p() {} @((o?.x, o).dec) q() {} }", "true,true,true,true,true")]
    [DataRow("var n = null; var o = { inner: { dec(v, c) { log.push(this === o.inner) } } }; @((n?.x ?? o).inner?.dec) class C { @((n?.x ?? o).inner?.dec) m() {} }", "true,true")]
    [DataRow("var n = null; var w = { o: null }; try { @(n?.dec) class C {} } catch (e) { log.push(e.name) } try { @(w.o?.p.dec) class D {} } catch (e) { log.push(e.name) } try { (@(n?.()) class {})?.prototype; log.push('no error') } catch (e) { log.push(e.name) }", "TypeError,TypeError,TypeError")]
    [DataRow("try { class C { @(() => { void C }) m() {} } } catch (e) { log.push(e.name) }", "ReferenceError")]
    [DataRow("var D = @(() => { log.push(typeof D) }) class C {}", "undefined")]
    [DataRow("@(K => { log.push(new K().x) }) class C { x = 1 }", "1")]
    [DataRow("class C { @(v => { log.push(String(v.tag)) }) @(v => { v.tag = 'b' }) accessor x; }", "undefined")]
    [DataRow("var o; class B { dec() { log.push(this === o) } } class A extends B { m() { @(super.dec) class C { @(super.dec) n() {} } } } o = new A(); o.m()", "true,true")]
    public void Decorators_that_return_undefined_run_in_order_with_their_context(string body, string expected)
    {
        var src = "var log = []; var k = 'key';"
            + " function d(tag) { return (v, c) => { log.push([tag, c.kind, String(c.name)].concat('static' in c ? [c.static, c.private, typeof v] : []).join(':')); }; }"
            + body + "; log.join(',')";
        Eval(src).AsString.Should().Be(expected);
    }

    [Spec("tc39-decorators", "https://github.com/tc39/proposal-decorators", "Decorators")]
    [SpecFact]
    public void Decorator_expressions_are_evaluated_in_source_order_before_the_class_runs()
    {
        var src = "var log = []; function d(t) { log.push('eval ' + t); return () => { log.push('call ' + t); }; }"
            + " @d(1) class C { @d(2) m() {} @d(3) static f = log.push('init'); } log.join(',')";
        Eval(src).AsString.Should().Be("eval 1,eval 2,eval 3,call 2,call 3,call 1,init");
    }

    [Spec("tc39-decorators", "https://github.com/tc39/proposal-decorators", "Decorators")]
    [SpecFact]
    [DataRow("var log = []; function d(n) { log.push(n); return () => {}; } class C { @d(1) f; @d(2) m() {} [log.push(3)]() {} @d(4) static g; } log.join(',')", "1,2,3,4")]
    [DataRow("function f() { let x = 0; @(() => { x = 1; }) class C {} return x; } f()", "1")]
    [DataRow("var read; class C { #x = 1; @((read = o => o.#x), () => {}) m() {} } read(new C())", "1")]
    public void Decorator_expressions_evaluate_in_source_order_in_the_class_scope(string src, string expected)
    {
        JsValue.ToStringValue(Eval(src)).Should().Be(expected);
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
