using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;
namespace Starling.Js.Tests.Intrinsics;

/// <summary>End-to-end coverage for ECMA-262 §28.2 Proxy + §10.5 trap semantics.</summary>
[TestClass]
public class ProxyTests
{
    [TestMethod]
    public void Empty_handler_is_transparent_to_target_properties()
    {
        Eval("var p = new Proxy({a:1}, {}); p.a;").AsNumber.Should().Be(1);
        Eval("var p = new Proxy({a:1}, {}); 'a' in p;").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Get_trap_intercepts_property_reads()
    {
        Eval(@"
            var p = new Proxy({}, { get: function(t, k) { return k + '!'; } });
            p.foo;
        ").AsString.Should().Be("foo!");
    }

    [TestMethod]
    public void Proxy_toString_uses_target_or_handler_get_trap()
    {
        Eval(@"
            var targetWithToString = { toString: function() { return 'target'; } };
            new Proxy(targetWithToString, {}).toString();
        ").AsString.Should().Be("target");

        Eval(@"
            var handler = {
                get: function(target, prop, receiver) {
                    return prop === 'toString'
                        ? function() { return 'handler'; }
                        : Reflect.get(target, prop, receiver);
                }
            };
            new Proxy({ toString: function() { return 'target'; } }, handler).toString();
        ").AsString.Should().Be("handler");

        Eval(@"
            var handler = {
                get: function(target, prop, receiver) {
                    return prop === 'toString'
                        ? function() { return 'handler'; }
                        : Reflect.get(target, prop, receiver);
                }
            };
            '' + new Proxy({}, handler);
        ").AsString.Should().Be("handler");
    }

    [TestMethod]
    public void Set_trap_observes_side_effects_and_signals_success()
    {
        Eval(@"
            var observed = null;
            var p = new Proxy({}, {
                set: function(t, k, v) { observed = k + '=' + v; return true; }
            });
            p.x = 7;
            observed;
        ").AsString.Should().Be("x=7");
    }

    [TestMethod]
    public void Has_trap_drives_in_operator()
    {
        Eval("var p = new Proxy({}, { has: function() { return true; } }); 'foo' in p;").AsBool.Should().BeTrue();
        Eval("var p = new Proxy({a:1}, { has: function() { return false; } }); 'a' in p;").AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void DeleteProperty_trap_drives_delete_operator()
    {
        Eval(@"
            var hits = 0;
            var p = new Proxy({a:1}, {
                deleteProperty: function(t, k) { hits++; delete t[k]; return true; }
            });
            var ok = delete p.a;
            ok ? hits : -1;
        ").AsNumber.Should().Be(1);
    }

    [TestMethod]
    public void GetOwnPropertyDescriptor_trap_drives_object_descriptor_access()
    {
        Eval(@"
            var p = new Proxy({}, {
                getOwnPropertyDescriptor: function(t, k) {
                    return { value: 42, writable: true, enumerable: true, configurable: true };
                }
            });
            Object.getOwnPropertyDescriptor(p, 'x').value;
        ").AsNumber.Should().Be(42);
    }

    [TestMethod]
    public void DefineProperty_trap_intercepts_object_defineProperty()
    {
        Eval(@"
            var seenKey = null;
            var p = new Proxy({}, {
                defineProperty: function(t, k, d) { seenKey = k; return true; }
            });
            Object.defineProperty(p, 'foo', { value: 1, writable: true, enumerable: true, configurable: true });
            seenKey;
        ").AsString.Should().Be("foo");
    }

    [TestMethod]
    public void GetPrototypeOf_and_setPrototypeOf_traps_route_correctly()
    {
        Eval(@"
            var fake = { tag: 'fake-proto' };
            var p = new Proxy({}, { getPrototypeOf: function(t) { return fake; } });
            Object.getPrototypeOf(p).tag;
        ").AsString.Should().Be("fake-proto");
        Eval(@"
            var hits = 0;
            var p = new Proxy({}, { setPrototypeOf: function(t, v) { hits++; return true; } });
            Object.setPrototypeOf(p, {});
            hits;
        ").AsNumber.Should().Be(1);
    }

    [TestMethod]
    public void IsExtensible_and_preventExtensions_traps_route_correctly()
    {
        Eval(@"
            var p = new Proxy({}, { isExtensible: function(t) { return Object.isExtensible(t); } });
            Object.isExtensible(p);
        ").AsBool.Should().BeTrue();
        Eval(@"
            var hits = 0;
            var t = {};
            var p = new Proxy(t, {
                preventExtensions: function(target) { hits++; Object.preventExtensions(target); return true; }
            });
            Object.preventExtensions(p);
            hits + (Object.isExtensible(p) ? 100 : 0);
        ").AsNumber.Should().Be(1);
    }

    [TestMethod]
    public void OwnKeys_trap_drives_object_keys()
    {
        var r = Eval(@"
            var p = new Proxy({}, { ownKeys: function() { return ['a', 'b', 'c']; }, getOwnPropertyDescriptor: function(t,k) {
                return { value: 1, writable: true, enumerable: true, configurable: true };
            } });
            var keys = Object.keys(p);
            keys.length + ':' + keys[0] + ',' + keys[1] + ',' + keys[2];
        ");
        r.AsString.Should().Be("3:a,b,c");
    }

    [TestMethod]
    public void Apply_trap_intercepts_function_call()
    {
        Eval(@"
            var p = new Proxy(function(){}, {
                apply: function(t, this_, args) { return args[0] * 2; }
            });
            p(5);
        ").AsNumber.Should().Be(10);
    }

    [TestMethod]
    public void Construct_trap_intercepts_new_call()
    {
        Eval(@"
            function Base() {}
            var P = new Proxy(Base, {
                construct: function(t, args, nt) { return { x: 7 }; }
            });
            new P().x;
        ").AsNumber.Should().Be(7);
    }

    [TestMethod]
    public void OwnKeys_invariant_throws_when_non_extensible_target_omits_keys()
    {
        Action act = () => Eval(@"
            var t = { a: 1 };
            Object.preventExtensions(t);
            var p = new Proxy(t, { ownKeys: function() { return []; } });
            Object.keys(p);
        ");
        act.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void DefineProperty_trap_receives_only_present_descriptor_fields()
    {
        Eval(@"
            var p = new Proxy({}, {
                defineProperty: function(t, k, d) {
                    return ('value' in d)
                        && !('writable' in d)
                        && !('enumerable' in d)
                        && !('configurable' in d);
                }
            });
            Reflect.defineProperty(p, 'x', { value: 1 });
        ").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Object_defineProperty_descriptor_proxy_gets_fields_in_spec_order_before_throw()
    {
        var r = Eval(@"
            (function() {
            var get = [];
            var p = new Proxy({
                enumerable: true,
                configurable: true,
                value: true,
                writable: true,
                get: function() {},
                set: function() {}
            }, {
                get: function(o, k) {
                    get.push(k);
                    return o[k];
                }
            });
            var result = 'did not fail';
            try {
                Object.defineProperty({}, 'foo', p);
            } catch (e) {
                result = get.join(',');
            }
            return result;
            })();");

        r.AsString.Should().Be("enumerable,configurable,value,writable,get,set");
    }

    [TestMethod]
    public void Object_defineProperties_proxy_gets_descriptor_values()
    {
        var r = Eval(@"
            (function() {
            var get = [];
            var p = new Proxy({ foo: {}, bar: {} }, {
                get: function(o, k) {
                    get.push(k);
                    return o[k];
                }
            });
            Object.defineProperties({}, p);
            return get.join(',');
            })();");

        r.AsString.Should().Be("foo,bar");
    }

    [TestMethod]
    public void GetOwnPropertyDescriptor_trap_cannot_report_new_property_on_non_extensible_target()
    {
        Action act = () => Eval(@"
            var t = {};
            Object.preventExtensions(t);
            var p = new Proxy(t, {
                getOwnPropertyDescriptor: function() {
                    return { value: 1, writable: true, enumerable: true, configurable: true };
                }
            });
            Reflect.getOwnPropertyDescriptor(p, 'x');
        ");
        act.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void DefineProperty_trap_cannot_claim_incompatible_redefinition()
    {
        Action act = () => Eval(@"
            var t = {};
            Object.defineProperty(t, 'x', { value: 1, writable: false, configurable: false });
            var p = new Proxy(t, { defineProperty: function() { return true; } });
            Reflect.defineProperty(p, 'x', { value: 2 });
        ");
        act.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void Revocable_returns_proxy_and_revoke_that_invalidates_access()
    {
        Eval(@"
            var pair = Proxy.revocable({a: 1}, {});
            pair.proxy.a;
        ").AsNumber.Should().Be(1);

        Action act = () => Eval(@"
            var pair = Proxy.revocable({a: 1}, {});
            pair.revoke();
            pair.proxy.a;
        ");
        act.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void Proxy_is_callable_only_if_target_is_callable()
    {
        // Calling a proxy wrapping a non-callable target should throw.
        Action act = () => Eval(@"
            var p = new Proxy({}, {});
            p();
        ");
        act.Should().Throw<JsThrow>();
    }

    [TestMethod]
    public void Get_trap_invariant_throws_when_returning_different_value_for_non_configurable_non_writable()
    {
        Action act = () => Eval(@"
            var t = {};
            Object.defineProperty(t, 'x', { value: 42, writable: false, configurable: false });
            var p = new Proxy(t, { get: function() { return 99; } });
            p.x;
        ");
        act.Should().Throw<JsThrow>();
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-hasownproperty", "7.3.12 HasOwnProperty")]
    [SpecFact]
    public void Own_property_checks_forward_to_target_without_getOwnPropertyDescriptor_trap()
    {
        const string proxy = @"
            var p = new Proxy({a:1}, {
                get: function(t, k, r) { return Reflect.get(t, k, r); },
                has: function(t, k) { return k in t; }
            });";

        Eval(proxy + "[Object.prototype.hasOwnProperty.call(p, 'a'), Object.hasOwn(p, 'a'), Object.hasOwn(p, 'b')].join();")
            .AsString.Should().Be("true,true,false");
        Eval(proxy + "JSON.stringify(p);").AsString.Should().Be("{\"a\":1}");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-proxy-object-internal-methods-and-internal-slots-getownproperty-p", "10.5.5 [[GetOwnProperty]]")]
    [SpecFact]
    public void HasOwnProperty_calls_getOwnPropertyDescriptor_trap()
    {
        Eval(@"
            var log = [];
            var p = new Proxy({}, {
                getOwnPropertyDescriptor: function(t, k) { log.push(k); return { value: 1, configurable: true }; }
            });
            Object.prototype.hasOwnProperty.call(p, 'x') + ':' + log.join();
        ").AsString.Should().Be("true:x");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-privatefieldadd", "7.3.27 PrivateFieldAdd")]
    [SpecFact]
    public void Private_field_on_a_proxy_receiver_ignores_the_target_fields()
    {
        Eval(@"
            class Base { constructor(o) { return o; } }
            class C extends Base { #x = 1; static has(o) { return #x in o; } }
            var t = {};
            new C(new Proxy(t, {}));
            new C(new Proxy(t, {}));
            C.has(t);
        ").AsBool.Should().BeFalse();
    }

    private const string TrapLog = @"
        var log = [];
        var handler = {};
        ['defineProperty', 'getOwnPropertyDescriptor', 'get', 'set', 'has', 'ownKeys', 'isExtensible', 'preventExtensions']
            .forEach(function (k) { handler[k] = function () { log.push(k); return Reflect[k].apply(null, arguments); }; });
        class Base { constructor(o) { return o; } }
        class C extends Base {
            #x = 1;
            #m() { return 'm'; }
            get #a() { return this.#x; }
            static get(o) { return o.#x; }
            static set(o, v) { o.#x = v; }
            static call(o) { return o.#m() + o.#a; }
        }
        var t = {};
        var p = new Proxy(t, handler);
    ";

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-privatefieldadd", "7.3.27 PrivateFieldAdd")]
    [SpecFact]
    public void Private_elements_on_a_proxy_receiver_stay_out_of_the_target()
    {
        Eval(TrapLog + @"
            new C(p);
            var added = log.join();
            log.length = 0;
            C.set(p, 5);
            [Reflect.ownKeys(t).length, added, C.get(p), C.call(p), log.join()].join('|');
        ").AsString.Should().Be("0|isExtensible,isExtensible|5|m5|");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-privateelementfind", "7.3.26 PrivateElementFind")]
    [SpecFact]
    public void Private_elements_are_not_own_property_keys()
    {
        Eval(TrapLog + @"
            class D { #y = 1; static #z = 2; #n() {} }
            var o = new C({});
            [Reflect.ownKeys(o).length, Object.getOwnPropertyNames(new D()).length,
             Object.getOwnPropertyNames(C.prototype).join(), Object.getOwnPropertyNames(D).join()].join('|');
        ").AsString.Should().Be("0|0|constructor|length,name,prototype");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-privatefieldadd", "7.3.27 PrivateFieldAdd")]
    [SpecFact]
    public void Private_field_add_checks_extensibility_through_the_proxy_trap()
    {
        Eval(TrapLog + @"
            Object.preventExtensions(p);
            log.length = 0;
            var r;
            try { new C(p); r = 'added'; } catch (e) { r = e.constructor.name; }
            r + '|' + log.join();
        ").AsString.Should().Be("TypeError|isExtensible");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-enumerate-object-properties", "14.7.5.9 EnumerateObjectProperties")]
    [SpecFact]
    public void For_in_reaches_keys_inherited_through_a_get_prototype_of_trap()
    {
        Eval(@"
            var p = new Proxy({ own: 1 }, { getPrototypeOf() { return { inherited: 1 }; } });
            var r = [];
            for (var k in p) r.push(k);
            r.join();
        ").AsString.Should().Be("own,inherited");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-enumerate-object-properties", "14.7.5.9 EnumerateObjectProperties")]
    [SpecFact]
    public void For_in_over_a_proxy_reads_own_keys_once_and_each_descriptor()
    {
        Eval(@"
            var log = [];
            var p = new Proxy({ a: 1, b: 2 }, {
                ownKeys(t) { log.push('ownKeys'); return Reflect.ownKeys(t); },
                getOwnPropertyDescriptor(t, k) { log.push('gopd:' + k); return Reflect.getOwnPropertyDescriptor(t, k); },
                getPrototypeOf(t) { log.push('getPrototypeOf'); return null; }
            });
            var r = [];
            for (var k in p) r.push(k);
            r.join() + '|' + log.join();
        ").AsString.Should().StartWith("a,b|ownKeys,gopd:a,gopd:b,getPrototypeOf");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-enumerate-object-properties", "14.7.5.9 EnumerateObjectProperties")]
    [SpecFact]
    public void For_in_skips_a_key_made_non_enumerable_before_its_visit()
    {
        Eval(@"
            var o = { a: 1, b: 2, c: 3 };
            var r = [];
            for (var k in o) {
                r.push(k);
                if (k === 'a') Object.defineProperty(o, 'b', { enumerable: false });
            }
            r.join();
        ").AsString.Should().Be("a,c");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-enumerate-object-properties", "14.7.5.9 EnumerateObjectProperties")]
    [SpecFact]
    public void For_in_visits_an_inherited_key_after_a_nearer_non_enumerable_one_is_added()
    {
        Eval(@"
            var o = Object.create({ b: 1 });
            o.a = 1;
            var seen = [];
            for (var k in o) {
                seen.push(k);
                if (k === 'a') Object.defineProperty(o, 'b', { enumerable: false });
            }
            seen.join();
        ").AsString.Should().Be("a,b");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ordinaryget", "10.1.8.1 OrdinaryGet")]
    [SpecFact]
    public void Get_through_a_proxy_on_the_prototype_chain_calls_its_get_trap()
    {
        Eval(@"
            var receiver;
            var p = new Proxy({}, { get: function (t, k, r) { receiver = r; return k + '!'; } });
            var o = Object.create(p);
            o.foo + ',' + (receiver === o);
        ").AsString.Should().Be("foo!,true");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ordinarysetwithowndescriptor", "10.1.9.2 OrdinarySetWithOwnDescriptor")]
    [SpecFact]
    public void Set_through_a_proxy_on_the_prototype_chain_calls_its_set_trap()
    {
        Eval(@"
            var log = [];
            var p = new Proxy({}, { set: function (t, k, v, r) { log.push(k + '=' + v + ',' + (r === o)); return true; } });
            var o = Object.create(p);
            o.x = 1;
            log.join() + ';' + Object.prototype.hasOwnProperty.call(o, 'x');
        ").AsString.Should().Be("x=1,true;false");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-typeof-operator", "13.5.3 The typeof Operator")]
    [SpecFact]
    public void Revoked_callable_proxy_stays_callable()
    {
        Eval(@"
            var r = Proxy.revocable(function () {}, {});
            r.revoke();
            var name;
            try { r.proxy(); } catch (e) { name = e.constructor.name; }
            [typeof r.proxy, typeof new Proxy(r.proxy, {}), name].join();
        ").AsString.Should().Be("function,function,TypeError");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-proxy-target-handler", "28.2.1.1 Proxy")]
    [SpecFact]
    public void Proxy_without_new_throws_a_TypeError()
    {
        Eval("try { Proxy({}, {}); 'no error'; } catch (e) { e.constructor === TypeError ? 'TypeError' : 'other'; }")
            .AsString.Should().Be("TypeError");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-proxy-target-handler", "28.2.1.1 Proxy ( target, handler )")]
    [SpecFact]
    public void Call_with_a_constructor_receiver_throws_TypeError()
    {
        Eval("try { Proxy.call(Map, {}, {}); 'no error'; } catch (e) { e.constructor === TypeError ? 'TypeError' : 'other'; }")
            .AsString.Should().Be("TypeError");
    }

    private const string DescriptorTrapLog = @"
        function traps(define) {
            var has = [], get = [];
            var d = new Proxy({ value: 1, writable: true, enumerable: true, configurable: true }, {
                has: function (t, k) { has.push(k); return k in t; },
                get: function (t, k, r) { get.push(k); return Reflect.get(t, k, r); }
            });
            define(d);
            return has.join(' ') + ' | ' + get.join(' ');
        }";

    private const string OneReadPerField =
        "enumerable configurable value writable get set | enumerable configurable value writable";

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-topropertydescriptor", "6.2.6.5 ToPropertyDescriptor")]
    [SpecFact]
    public void Object_defineProperty_reads_each_descriptor_field_once()
        => Eval(DescriptorTrapLog + "traps(function (d) { Object.defineProperty({}, 'x', d); });")
            .AsString.Should().Be(OneReadPerField);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-topropertydescriptor", "6.2.6.5 ToPropertyDescriptor")]
    [SpecFact]
    public void Object_defineProperties_reads_each_descriptor_field_once()
        => Eval(DescriptorTrapLog + "traps(function (d) { Object.defineProperties({}, { x: d }); });")
            .AsString.Should().Be(OneReadPerField);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-topropertydescriptor", "6.2.6.5 ToPropertyDescriptor")]
    [SpecFact]
    public void Reflect_defineProperty_reads_each_descriptor_field_once()
        => Eval(DescriptorTrapLog + "traps(function (d) { Reflect.defineProperty({}, 'x', d); });")
            .AsString.Should().Be(OneReadPerField);

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
