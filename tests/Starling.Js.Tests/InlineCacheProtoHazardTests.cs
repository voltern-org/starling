using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests;

/// <summary>
/// Adversarial tests targeting the inherited-property READ cache and the
/// add-new-property WRITE cache. Each test exercises a call site many times so the cache fills,
/// then tries to trip a stale or wrong cached result.
/// </summary>
[TestClass]
public class InlineCacheProtoHazardTests
{
    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }

    // =========================================================================
    // 1. POLYMORPHIC PROTOTYPES at one READ site
    // =========================================================================

    /// <summary>
    /// Same receiver shape, four different prototypes — fill the cache on
    /// proto-with-value, then hit with proto-with-getter, proto-with-nothing,
    /// and own-shadow variants.
    /// </summary>
    [TestMethod]
    public void Poly_read_same_receiver_shape_different_proto_value_vs_getter_vs_missing_vs_own()
    {
        // Each call site sees the SAME receiver shape {z:0} but different prototypes.
        Eval(@"
            function read(o) { return o.x; }

            // proto1: x as plain value
            var proto1 = { x: 10 };
            // proto2: x as a getter
            var proto2 = Object.create(Object.prototype);
            Object.defineProperty(proto2, 'x', { get: function() { return 20; }, configurable: true });
            // proto3: no x at all
            var proto3 = {};
            // proto4: receiver has own x (shadow)
            var proto4 = { x: 999 };

            var a = Object.create(proto1); a.z = 0;
            var b = Object.create(proto2); b.z = 0;
            var c = Object.create(proto3); c.z = 0;
            var d = Object.create(proto4); d.z = 0; d.x = 40;  // own x shadows proto

            // Warm up with proto1 objects (fills cache with proto-read ic)
            var sum = 0;
            for (var i = 0; i < 100; i++) sum += read(a);

            // Now exercise all variants
            var r1 = read(a);   // expects 10
            var r2 = read(b);   // expects 20 (getter)
            var r3 = read(c);   // expects undefined
            var r4 = read(d);   // expects 40 (own shadow)

            // Confirm: 10 + 20 + 0 + 40 = 70; undefined coerces to 0 via Number
            r1 + '|' + r2 + '|' + r3 + '|' + r4;
        ").AsString.Should().Be("10|20|undefined|40");
    }

    [TestMethod]
    public void Poly_read_getter_first_then_plain_value()
    {
        // Fill cache with a getter holder, then switch to a plain-value holder.
        Eval(@"
            function read(o) { return o.x; }
            var protoGetter = Object.create(Object.prototype);
            Object.defineProperty(protoGetter, 'x', { get: function() { return 77; }, configurable: true });
            var protoVal = { x: 55 };

            var a = Object.create(protoGetter); a.z = 0;
            var b = Object.create(protoVal);    b.z = 0;

            // warm on getter path
            for (var i = 0; i < 100; i++) read(a);

            read(a) + '|' + read(b);
        ").AsString.Should().Be("77|55");
    }

    [TestMethod]
    public void Poly_read_all_have_missing_x_but_one()
    {
        Eval(@"
            function read(o) { return o.x; }
            var base = {};
            var a = Object.create(base); a.z = 0;
            var b = Object.create(base); b.z = 0;
            var c = Object.create(base); c.z = 0;
            // Warm cache: all miss (undefined)
            for (var i = 0; i < 60; i++) { read(a); read(b); }
            // Now add x to base AFTER cache is warm — should NOT be cached stale
            base.x = 99;
            read(c);
        ").AsNumber.Should().Be(99);
    }

    [TestMethod]
    public void Poly_read_two_protos_alternating()
    {
        // Alternating between two protos with different x values — cache must
        // not lock onto one value.
        Eval(@"
            function read(o) { return o.x; }
            var p1 = { x: 1 };
            var p2 = { x: 2 };
            var a = Object.create(p1); a.z = 0;
            var b = Object.create(p2); b.z = 0;

            var last = 0;
            for (var i = 0; i < 200; i++) {
                last = read(i % 2 === 0 ? a : b);
            }
            // last iteration i=199 (odd) => b => 2
            last;
        ").AsNumber.Should().Be(2);
    }

    [TestMethod]
    public void Poly_read_sum_alternating_two_protos()
    {
        Eval(@"
            function read(o) { return o.x; }
            var p1 = { x: 3 };
            var p2 = { x: 7 };
            var a = Object.create(p1); a.z = 0;
            var b = Object.create(p2); b.z = 0;

            var sum = 0;
            for (var i = 0; i < 100; i++) {
                sum += read(a) + read(b);
            }
            // 100 * (3 + 7) = 1000
            sum;
        ").AsNumber.Should().Be(1000);
    }

    // =========================================================================
    // 2. POLYMORPHIC PROTOTYPES at one WRITE site
    // =========================================================================

    [TestMethod]
    public void Poly_write_proto_with_inherited_setter_must_call_setter_not_create_own()
    {
        // After cache warms on "plain add" path, switch to object whose proto has
        // an inherited setter — must invoke the setter, not bypass it.
        Eval(@"
            function write(o) { o.x = 1; return o.hasOwnProperty('x'); }

            var protoPlain = {};
            var sideEffect = 0;
            var protoSetter = Object.create(Object.prototype);
            Object.defineProperty(protoSetter, 'x', {
                set: function(v) { sideEffect = v; },
                get: function()  { return sideEffect; },
                configurable: true
            });

            var a = Object.create(protoPlain);  // plain add — creates own x
            var b = Object.create(protoSetter); // setter — must NOT create own

            // Warm cache on plain add path
            for (var i = 0; i < 100; i++) {
                var tmp = Object.create(protoPlain);
                write(tmp);
            }

            var ownAfterPlain  = write(a);  // true: plain add creates own property
            var ownAfterSetter = write(b);  // false: setter must NOT create own

            ownAfterPlain + '|' + ownAfterSetter + '|' + sideEffect;
        ").AsString.Should().Be("true|false|1");
    }

    [TestMethod]
    public void Poly_write_proto_with_non_writable_inherited_data_must_not_create_own_sloppy()
    {
        // Inherited non-writable data property: sloppy write is silently ignored.
        Eval(@"
            function write(o) { o.x = 99; return o.hasOwnProperty('x') ? o.x : 'no-own'; }

            var protoFrozenX = {};
            Object.defineProperty(protoFrozenX, 'x', { value: 1, writable: false, configurable: false, enumerable: true });

            var protoNormal = {};

            // Warm on normal add
            for (var i = 0; i < 80; i++) {
                var tmp = Object.create(protoNormal);
                write(tmp);
            }

            // Now try with non-writable inherited x — should silently ignore (sloppy)
            var b = Object.create(protoFrozenX);
            write(b);
        ").AsString.Should().Be("no-own");
    }

    [TestMethod]
    public void Poly_write_inherited_writable_data_creates_own_shadow()
    {
        // Writable inherited data: write CREATES own shadow (spec §10.1.9.1).
        Eval(@"
            function write(o, v) { o.x = v; return o.hasOwnProperty('x') ? o.x : 'inherited'; }

            var protoWithX = { x: 0 };
            var a = Object.create(protoWithX);

            for (var i = 0; i < 80; i++) write(a, i);

            // After 80 writes a has its own x; last value is 79
            write(a, 99);
        ").AsNumber.Should().Be(99);
    }

    [TestMethod]
    public void Write_cache_add_then_setter_on_same_prototype_after_warmup()
    {
        // The write cache locks in an add-transition for a prototype with no x.
        // Midway we add a setter for x on that prototype.
        // After that, new objects must invoke the setter, not bypass it.
        Eval(@"
            var proto = {};
            var log = [];

            function makeAndWrite(v) {
                var o = Object.create(proto);
                o.x = v;
                return o.hasOwnProperty('x');
            }

            // Warm: no x on proto, cache fills as add-transition
            for (var i = 0; i < 80; i++) makeAndWrite(i);

            // Install setter on proto — bumps epoch
            Object.defineProperty(proto, 'x', {
                set: function(v) { log.push(v); },
                get: function()  { return log[log.length - 1]; },
                configurable: true
            });

            // Now new objects should invoke setter, not create own property
            var ownResult = makeAndWrite(42);
            ownResult + '|' + log[0];
        ").AsString.Should().Be("false|42");
    }

    // =========================================================================
    // 3. EPOCH INVALIDATION on READ
    // =========================================================================

    [TestMethod]
    public void Epoch_read_mutate_proto_midway_sees_new_value()
    {
        Eval(@"
            function read(o) { return o.m; }
            var proto = { m: 1 };
            var o = Object.create(proto);
            o.z = 0;  // give receiver a non-empty shape

            // Warm cache
            for (var i = 0; i < 100; i++) read(o);

            // Mutate m on the prototype (should bump epoch)
            proto.m = 999;

            read(o);
        ").AsNumber.Should().Be(999);
    }

    [TestMethod]
    public void Epoch_read_delete_then_readd_sees_new_value()
    {
        Eval(@"
            function read(o) { return o.m; }
            var proto = { m: 1 };
            var o = Object.create(proto);
            o.z = 0;

            for (var i = 0; i < 100; i++) read(o);

            delete proto.m;
            proto.m = 42;

            read(o);
        ").AsNumber.Should().Be(42);
    }

    [TestMethod]
    public void Epoch_read_delete_property_from_proto_returns_undefined()
    {
        Eval(@"
            function read(o) { return o.m; }
            var proto = { m: 7 };
            var o = Object.create(proto);
            o.z = 0;

            for (var i = 0; i < 100; i++) read(o);

            delete proto.m;

            String(read(o));
        ").AsString.Should().Be("undefined");
    }

    [TestMethod]
    public void Epoch_read_redefine_as_getter_after_warmup()
    {
        Eval(@"
            function read(o) { return o.m; }
            var proto = { m: 5 };
            var o = Object.create(proto);
            o.z = 0;

            for (var i = 0; i < 100; i++) read(o);

            // Redefine m as a getter — forces proto into dict mode, bumps epoch
            Object.defineProperty(proto, 'm', {
                get: function() { return 55; },
                configurable: true
            });

            read(o);
        ").AsNumber.Should().Be(55);
    }

    [TestMethod]
    public void Epoch_read_multiple_proto_mutations_each_reflected()
    {
        Eval(@"
            function read(o) { return o.v; }
            var proto = { v: 0 };
            var o = Object.create(proto); o.z = 0;

            var results = [];
            for (var i = 1; i <= 5; i++) {
                // Warm N times, then mutate
                for (var j = 0; j < 20; j++) read(o);
                proto.v = i * 10;
                results.push(read(o));
            }
            results.join(',');
        ").AsString.Should().Be("10,20,30,40,50");
    }

    // =========================================================================
    // 4. EPOCH INVALIDATION on ADD (write cache)
    // =========================================================================

    [TestMethod]
    public void Epoch_add_cache_invalidated_when_inherited_setter_added()
    {
        Eval(@"
            var proto = {};
            var log = [];

            // Warm cache: straightforward add-transition (no x on proto)
            for (var i = 0; i < 80; i++) {
                var tmp = Object.create(proto);
                tmp.x = i;
            }

            // Install inherited setter for x
            Object.defineProperty(proto, 'x', {
                set: function(v) { log.push(v); },
                configurable: true
            });

            // New adds must use setter, not fast-path transition
            var o1 = Object.create(proto); o1.x = 101;
            var o2 = Object.create(proto); o2.x = 102;

            log.join(',');
        ").AsString.Should().Be("101,102");
    }

    [TestMethod]
    public void Epoch_add_cache_invalidated_by_non_writable_inherited_property()
    {
        // After adding a non-writable inherited x, the add must be silently
        // rejected in sloppy mode — not bypass via stale cache.
        Eval(@"
            var proto = {};

            for (var i = 0; i < 80; i++) {
                var tmp = Object.create(proto);
                tmp.x = i;
            }

            // Add non-writable x to proto
            Object.defineProperty(proto, 'x', { value: 0, writable: false, configurable: false, enumerable: true });

            var o = Object.create(proto);
            o.x = 123; // sloppy: silently ignored
            o.hasOwnProperty('x');
        ").AsBool.Should().BeFalse();
    }

    // =========================================================================
    // 5. __proto__ / Object.setPrototypeOf swap
    // =========================================================================

    [TestMethod]
    public void SetPrototypeOf_swap_read_reflects_new_proto()
    {
        Eval(@"
            function read(o) { return o.x; }
            var p1 = { x: 1 };
            var p2 = { x: 2 };
            var o = Object.create(p1); o.z = 0;

            for (var i = 0; i < 100; i++) read(o);

            Object.setPrototypeOf(o, p2);

            read(o);
        ").AsNumber.Should().Be(2);
    }

    [TestMethod]
    public void SetPrototypeOf_swap_to_proto_without_property_returns_undefined()
    {
        Eval(@"
            function read(o) { return o.x; }
            var p1 = { x: 10 };
            var p2 = {};
            var o = Object.create(p1); o.z = 0;

            for (var i = 0; i < 100; i++) read(o);

            Object.setPrototypeOf(o, p2);

            String(read(o));
        ").AsString.Should().Be("undefined");
    }

    [TestMethod]
    public void SetPrototypeOf_back_and_forth_always_correct()
    {
        Eval(@"
            function read(o) { return o.x; }
            var p1 = { x: 100 };
            var p2 = { x: 200 };
            var o = Object.create(p1); o.z = 0;

            var results = [];
            for (var i = 0; i < 10; i++) {
                for (var j = 0; j < 10; j++) read(o);
                Object.setPrototypeOf(o, i % 2 === 0 ? p2 : p1);
                results.push(read(o));
            }
            results.join(',');
        ").AsString.Should().Be("200,100,200,100,200,100,200,100,200,100");
    }

    // =========================================================================
    // 6. Inherited DATA read returns LIVE value
    // =========================================================================

    [TestMethod]
    public void Live_proto_value_reflected_after_mutation()
    {
        Eval(@"
            function read(o) { return o.x; }
            var proto = { x: 0 };
            var o = Object.create(proto); o.z = 0;

            var results = [];
            for (var i = 0; i < 50; i++) {
                proto.x = i;
                results.push(read(o));
            }
            results[49];
        ").AsNumber.Should().Be(49);
    }

    [TestMethod]
    public void Live_proto_value_sum_after_mutations()
    {
        // Verify every read sees the mutated value, not a stale cached one.
        Eval(@"
            function read(o) { return o.x; }
            var proto = { x: 0 };
            var o = Object.create(proto); o.z = 0;

            // Warm once
            for (var i = 0; i < 50; i++) read(o);

            var sum = 0;
            for (var i = 1; i <= 10; i++) {
                proto.x = i;
                sum += read(o);
            }
            // 1+2+...+10 = 55
            sum;
        ").AsNumber.Should().Be(55);
    }

    // =========================================================================
    // 7. Own property SHADOWING after caching
    // =========================================================================

    [TestMethod]
    public void Shadow_after_proto_cache_warmed_returns_own_value()
    {
        Eval(@"
            function read(o) { return o.x; }
            var proto = { x: 1 };
            var o = Object.create(proto); o.z = 0;

            // Warm the inherited-property cache
            for (var i = 0; i < 100; i++) read(o);

            // Install own property — must shadow cached proto slot
            o.x = 999;

            read(o);
        ").AsNumber.Should().Be(999);
    }

    [TestMethod]
    public void Shadow_then_delete_own_falls_back_to_proto()
    {
        Eval(@"
            function read(o) { return o.x; }
            var proto = { x: 7 };
            var o = Object.create(proto); o.z = 0;

            for (var i = 0; i < 80; i++) read(o);

            o.x = 100;   // shadow
            read(o);     // should be 100

            delete o.x;  // remove shadow
            read(o);     // should fall back to proto (7)
        ").AsNumber.Should().Be(7);
    }

    [TestMethod]
    public void Shadow_after_cache_verify_both_objects_independent()
    {
        Eval(@"
            function read(o) { return o.x; }
            var proto = { x: 5 };
            var a = Object.create(proto); a.z = 0;
            var b = Object.create(proto); b.z = 0;

            for (var i = 0; i < 80; i++) { read(a); read(b); }

            // Shadow only on b
            b.x = 99;

            read(a) + '|' + read(b);
        ").AsString.Should().Be("5|99");
    }

    // =========================================================================
    // 8. Constructor pattern (add-transition hot path)
    // =========================================================================

    [TestMethod]
    public void Constructor_1000_instances_sum_x_correct()
    {
        Eval(@"
            function P(a, b) { this.x = a; this.y = b; }
            var sumX = 0, sumY = 0;
            for (var i = 0; i < 1000; i++) {
                var o = new P(i, i * 2);
                sumX += o.x;
                sumY += o.y;
            }
            sumX + '|' + sumY;
        ").AsString.Should().Be("499500|999000");  // sum 0..999 = 499500; *2 = 999000
    }

    [TestMethod]
    public void Constructor_with_three_props_sum_correct()
    {
        Eval(@"
            function Q(a, b, c) { this.x = a; this.y = b; this.z = c; }
            var sx = 0, sy = 0, sz = 0;
            for (var i = 0; i < 500; i++) {
                var o = new Q(i, i + 1, i + 2);
                sx += o.x; sy += o.y; sz += o.z;
            }
            sx + '|' + sy + '|' + sz;
        ").AsString.Should().Be("124750|125250|125750");
        // sum(0..499)=124750; sum(1..500)=125250; sum(2..501)=125750
    }

    [TestMethod]
    public void Constructor_same_shape_different_values_no_bleeding()
    {
        Eval(@"
            function P(a, b) { this.x = a; this.y = b; }
            var objects = [];
            for (var i = 0; i < 100; i++) objects.push(new P(i, i * 3));
            // Verify no value bleeds between instances
            var ok = true;
            for (var j = 0; j < 100; j++) {
                if (objects[j].x !== j || objects[j].y !== j * 3) { ok = false; break; }
            }
            ok;
        ").AsBool.Should().BeTrue();
    }

    // =========================================================================
    // 9. Class getter polymorphism
    // =========================================================================

    [TestMethod]
    public void Class_getter_poly_A_vs_B_read_at_same_site()
    {
        Eval(@"
            class A { get v() { return 1; } }
            class B { get v() { return 2; } }
            function readV(o) { return o.v; }

            var a = new A();
            var b = new B();

            // Warm on A
            for (var i = 0; i < 100; i++) readV(a);

            // Now interleave
            var sum = 0;
            for (var i = 0; i < 50; i++) {
                sum += readV(a) + readV(b);
            }
            // 50 * (1+2) = 150
            sum;
        ").AsNumber.Should().Be(150);
    }

    [TestMethod]
    public void Class_getter_three_classes_poly()
    {
        Eval(@"
            class A { get v() { return 10; } }
            class B { get v() { return 20; } }
            class C { get v() { return 30; } }
            function readV(o) { return o.v; }

            var a = new A(), b = new B(), c = new C();

            var sum = 0;
            for (var i = 0; i < 30; i++) {
                sum += readV(a) + readV(b) + readV(c);
            }
            // 30 * 60 = 1800
            sum;
        ").AsNumber.Should().Be(1800);
    }

    [TestMethod]
    public void Class_inherited_method_poly_different_implementations()
    {
        Eval(@"
            class A { greet() { return 'a'; } }
            class B { greet() { return 'b'; } }
            function call(o) { return o.greet(); }

            var a = new A(), b = new B();
            for (var i = 0; i < 100; i++) call(a);

            var results = [];
            for (var i = 0; i < 10; i++) {
                results.push(call(a));
                results.push(call(b));
            }
            results.join('');
        ").AsString.Should().Be("abababababababababab");
    }

    // =========================================================================
    // 10. delete then re-read; freeze prototype then read; deep chain read
    // =========================================================================

    [TestMethod]
    public void Delete_own_after_cache_warmed_falls_back_to_proto()
    {
        Eval(@"
            function read(o) { return o.x; }
            var proto = { x: 3 };
            var o = Object.create(proto); o.z = 0; o.x = 100; // own shadow

            // Warm with own x in place
            for (var i = 0; i < 80; i++) read(o);

            // Delete own x — must now fall back to proto
            delete o.x;

            read(o);
        ").AsNumber.Should().Be(3);
    }

    [TestMethod]
    public void Freeze_proto_then_read_still_returns_correct_value()
    {
        Eval(@"
            function read(o) { return o.x; }
            var proto = { x: 13 };
            var o = Object.create(proto); o.z = 0;

            for (var i = 0; i < 100; i++) read(o);

            Object.freeze(proto);

            read(o);
        ").AsNumber.Should().Be(13);
    }

    [TestMethod]
    public void Deep_two_hop_chain_read_correct()
    {
        Eval(@"
            function read(o) { return o.x; }
            var grandProto = { x: 77 };
            var proto = Object.create(grandProto);
            var o = Object.create(proto); o.z = 0;

            var sum = 0;
            for (var i = 0; i < 100; i++) sum += read(o);

            sum;
        ").AsNumber.Should().Be(7700);
    }

    [TestMethod]
    public void Deep_three_hop_chain_read_correct()
    {
        Eval(@"
            function read(o) { return o.x; }
            var ggp = { x: 5 };
            var gp  = Object.create(ggp);
            var p   = Object.create(gp);
            var o   = Object.create(p); o.z = 0;

            var sum = 0;
            for (var i = 0; i < 50; i++) sum += read(o);

            sum;
        ").AsNumber.Should().Be(250);
    }

    [TestMethod]
    public void Deep_chain_mutation_at_top_seen_by_leaf()
    {
        Eval(@"
            function read(o) { return o.x; }
            var top  = { x: 1 };
            var mid  = Object.create(top);
            var o    = Object.create(mid); o.z = 0;

            for (var i = 0; i < 80; i++) read(o);

            top.x = 999;

            read(o);
        ").AsNumber.Should().Be(999);
    }

    // =========================================================================
    // 11. Proxy mixed with plain object at the same read site
    // =========================================================================

    [TestMethod]
    public void Proxy_at_polymorphic_read_site_returns_correct_value()
    {
        Eval(@"
            function read(o) { return o.x; }
            var plain = { x: 7 };
            var proxy = new Proxy({ x: 0 }, {
                get: function(t, k) { return k === 'x' ? 42 : t[k]; }
            });

            // Warm on plain
            for (var i = 0; i < 100; i++) read(plain);

            // Proxy must NOT hit the cache
            var r1 = read(plain);
            var r2 = read(proxy);

            r1 + '|' + r2;
        ").AsString.Should().Be("7|42");
    }

    [TestMethod]
    public void Proxy_then_plain_plain_gets_own_slot_not_proxy_trap()
    {
        Eval(@"
            function read(o) { return o.x; }
            var proxy = new Proxy({ x: 0 }, {
                get: function(t, k) { return 99; }
            });
            var plain = { x: 5 };

            // Warm on proxy (proxy disables IC)
            for (var i = 0; i < 100; i++) read(proxy);

            // plain should still get its own slot
            read(plain);
        ").AsNumber.Should().Be(5);
    }

    [TestMethod]
    public void Proxy_alternating_with_plain_both_always_correct()
    {
        Eval(@"
            function read(o) { return o.val; }
            var plain  = { val: 100 };
            var traps  = 0;
            var proxy  = new Proxy({}, {
                get: function(t, k) { if (k === 'val') { traps++; return 200; } return t[k]; }
            });

            var sumP = 0, sumQ = 0;
            for (var i = 0; i < 50; i++) {
                sumP += read(plain);
                sumQ += read(proxy);
            }
            sumP + '|' + sumQ + '|' + traps;
        ").AsString.Should().Be("5000|10000|50");
    }

    // =========================================================================
    // 12. Reassigning an EXISTING own property in a tight loop (existing-slot write cache)
    // =========================================================================

    [TestMethod]
    public void Existing_slot_write_cache_reads_back_correct_value_each_iteration()
    {
        Eval(@"
            var o = { x: 0 };
            for (var i = 0; i < 1000; i++) {
                o.x = i;
            }
            o.x;
        ").AsNumber.Should().Be(999);
    }

    [TestMethod]
    public void Existing_slot_write_cache_two_props_no_bleeding()
    {
        Eval(@"
            var o = { a: 0, b: 0 };
            for (var i = 0; i < 500; i++) {
                o.a = i;
                o.b = i * 2;
            }
            o.a + '|' + o.b;
        ").AsString.Should().Be("499|998");
    }

    [TestMethod]
    public void Existing_slot_write_cache_sum_is_correct()
    {
        Eval(@"
            var o = { x: 0 };
            var sum = 0;
            for (var i = 0; i < 100; i++) {
                o.x = i;
                sum += o.x;
            }
            // 0+1+...+99 = 4950
            sum;
        ").AsNumber.Should().Be(4950);
    }

    [TestMethod]
    public void Existing_slot_write_cache_multiple_objects_same_shape()
    {
        Eval(@"
            var objects = [];
            for (var i = 0; i < 100; i++) objects.push({ x: 0 });

            for (var i = 0; i < 100; i++) {
                objects[i].x = i + 1;
            }

            var ok = true;
            for (var j = 0; j < 100; j++) {
                if (objects[j].x !== j + 1) { ok = false; break; }
            }
            ok;
        ").AsBool.Should().BeTrue();
    }

    // =========================================================================
    // 13. Additional hazard: cache at one call site with many receiver types
    // =========================================================================

    [TestMethod]
    public void Cache_site_sees_object_with_own_x_then_inherited_x_then_undefined()
    {
        Eval(@"
            function read(o) { return o.x; }

            var withOwn      = { x: 1 };
            var withInherited = Object.create({ x: 2 }); withInherited.z = 0;
            var withNeither   = Object.create({}); withNeither.z = 0;

            for (var i = 0; i < 60; i++) read(withOwn);
            for (var i = 0; i < 60; i++) read(withInherited);
            for (var i = 0; i < 60; i++) read(withNeither);

            read(withOwn) + '|' + read(withInherited) + '|' + String(read(withNeither));
        ").AsString.Should().Be("1|2|undefined");
    }

    [TestMethod]
    public void Inherited_read_cache_not_confused_by_sibling_with_own_property()
    {
        // Two objects share a prototype. One later gets its own x.
        // The sibling's read must still return the prototype value.
        Eval(@"
            function read(o) { return o.x; }
            var proto = { x: 11 };
            var a = Object.create(proto); a.z = 0;
            var b = Object.create(proto); b.z = 0;

            for (var i = 0; i < 100; i++) { read(a); read(b); }

            // Only b gets own x
            b.x = 22;

            read(a) + '|' + read(b);
        ").AsString.Should().Be("11|22");
    }

    [TestMethod]
    public void Write_cache_add_transition_gives_independent_slots_per_instance()
    {
        // Exercise the add-transition write cache 1000 times; every instance
        // must have its own independent slot value.
        Eval(@"
            var proto = {};
            var instances = [];
            for (var i = 0; i < 1000; i++) {
                var o = Object.create(proto);
                o.x = i;
                instances.push(o);
            }
            var ok = true;
            for (var j = 0; j < 1000; j++) {
                if (instances[j].x !== j) { ok = false; break; }
            }
            ok;
        ").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Read_cache_prototype_slot_not_mixed_with_own_slot_when_shapes_differ()
    {
        // Objects a and b have DIFFERENT receiver shapes but the property lives
        // on the same prototype. The cache must key off the receiver shape, not
        // just the prototype identity.
        Eval(@"
            function read(o) { return o.x; }
            var proto = { x: 7 };

            var a = Object.create(proto);           // shape: Root (0 own props)
            var b = Object.create(proto); b.y = 0;  // shape: {y} (1 own prop)

            for (var i = 0; i < 80; i++) { read(a); read(b); }

            read(a) + '|' + read(b);
        ").AsString.Should().Be("7|7");
    }

    [TestMethod]
    public void Proto_mutation_epoch_bump_seen_across_different_receiver_objects()
    {
        // Multiple receivers sharing the same prototype. Mutate the prototype.
        // Every receiver's next read must see the new value.
        Eval(@"
            function read(o) { return o.x; }
            var proto = { x: 1 };
            var receivers = [];
            for (var i = 0; i < 10; i++) {
                var r = Object.create(proto); r.z = 0;
                receivers.push(r);
            }

            // Warm
            for (var i = 0; i < 100; i++) read(receivers[i % 10]);

            proto.x = 99;

            var allCorrect = true;
            for (var j = 0; j < 10; j++) {
                if (read(receivers[j]) !== 99) { allCorrect = false; break; }
            }
            allCorrect;
        ").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void SetPrototypeOf_receiver_to_null_returns_undefined_for_inherited_prop()
    {
        Eval(@"
            function read(o) { return o.x; }
            var proto = { x: 5 };
            var o = Object.create(proto); o.z = 0;

            for (var i = 0; i < 80; i++) read(o);

            Object.setPrototypeOf(o, null);

            String(read(o));
        ").AsString.Should().Be("undefined");
    }

    [TestMethod]
    public void Write_add_cache_proto_change_on_receiver_invalidates_transition()
    {
        // The add-transition cache checks o.Prototype == ic.Proto. Changing the
        // receiver's prototype must invalidate the cached transition.
        Eval(@"
            var protoA = {};
            var protoB = {};
            Object.defineProperty(protoB, 'x', {
                set: function(v) { /* swallow */ },
                configurable: true
            });

            function makeAndAdd(proto) {
                var o = Object.create(proto);
                o.x = 42;
                return o.hasOwnProperty('x');
            }

            // Warm on protoA (plain add)
            for (var i = 0; i < 80; i++) makeAndAdd(protoA);

            // Switch to protoB which has a setter — must NOT bypass it
            var result = makeAndAdd(protoB);

            // protoB has setter so own x must NOT be created
            result;
        ").AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void Read_cache_distinguishes_receiver_shape_root_vs_one_prop()
    {
        // Two objects on the same prototype but with different shapes —
        // root shape (no own) and {y} shape. Both must return the prototype's x.
        Eval(@"
            function read(o) { return o.x; }
            var proto = { x: 42 };
            var noOwn = Object.create(proto);
            var oneOwn = Object.create(proto); oneOwn.y = 0;

            var sum = 0;
            for (var i = 0; i < 100; i++) {
                sum += read(noOwn) + read(oneOwn);
            }
            sum;
        ").AsNumber.Should().Be(8400); // 100 * (42 + 42) = 8400
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-definefield", "7.3.32 DefineField")]
    [SpecFact]
    public void Class_field_define_site_warmed_on_plain_objects_calls_a_proxy_defineProperty_trap()
    {
        // The return override makes the field's target any object, so one
        // field site sees plain objects and then a proxy of the same shape.
        Eval(@"
            class Base { constructor(o) { return o; } }
            class C extends Base { x = 1; }
            for (var i = 0; i < 100; i++) { new C({}); }
            var traps = 0, target = {};
            new C(new Proxy(target, { defineProperty: function (t, k, d) { traps++; return Reflect.defineProperty(t, k, d); } }));
            traps + '|' + target.x + '|' + Object.keys(new C({})).join();
        ").AsString.Should().Be("1|1|x");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ordinarysetwithowndescriptor", "10.1.9.2 OrdinarySetWithOwnDescriptor")]
    [SpecFact]
    public void Add_through_a_proxy_prototype_calls_its_set_trap_every_time()
    {
        Eval(@"
            var calls = 0;
            var p = new Proxy({}, { set: function (t, k, v, r) { calls++; return Reflect.set(t, k, v, r); } });
            for (var i = 0; i < 5; i++) { Object.create(p).x = i; }
            calls;
        ").AsNumber.Should().Be(5);
    }

    // =========================================================================
    // 14. Multi-hop chains: the property lives four prototypes above the receiver
    // =========================================================================

    // `Shaped` puts x and m on a holder that has only data properties. `Dict`
    // gives the holder an accessor x beside a method m, as a WebIDL interface
    // prototype has. Both read 1 from x and 'm1' from m() until a test mutates
    // the chain.
    private const string Chain = @"
        function read(o) { return o.x; }
        function callM(o) { return o.m(); }
        function build(top) {
            var c3 = Object.create(top), c2 = Object.create(c3), c1 = Object.create(c2), o = Object.create(c1);
            o.z = 0;
            return { top: top, c3: c3, c2: c2, c1: c1, o: o };
        }
        function Shaped() { return build({ x: 1, m: function () { return 'm1'; } }); }
        function Dict() {
            var top = { m: function () { return 'm1'; } };
            Object.defineProperty(top, 'x', { get: function () { return 1; }, configurable: true });
            return build(top);
        }
        function warm(o) { var s = ''; for (var i = 0; i < 100; i++) { s = read(o) + callM(o); } return s; }
        function show(o) {
            var m;
            try { m = callM(o); } catch (e) { m = e.constructor.name; }
            return String(read(o)) + '|' + m;
        }
    ";

    private static string EvalChain(string body) => Eval(Chain + body).AsString;

    [TestMethod]
    [DataRow("Shaped")]
    [DataRow("Dict")]
    public void Multi_hop_warm_read_returns_holder_value(string kind)
    {
        EvalChain($"var c = {kind}(); warm(c.o) + '/' + show(c.o);").Should().Be("1m1/1|m1");
    }

    [TestMethod]
    [DataRow("Shaped")]
    [DataRow("Dict")]
    public void Multi_hop_shadow_added_on_receiver_wins(string kind)
    {
        EvalChain($@"var c = {kind}(); warm(c.o);
            Object.defineProperty(c.o, 'x', {{ value: 5, configurable: true }}); c.o.m = function () {{ return 'own'; }};
            show(c.o);").Should().Be("5|own");
    }

    [TestMethod]
    [DataRow("Shaped")]
    [DataRow("Dict")]
    public void Multi_hop_shadow_added_on_intermediate_prototype_wins(string kind)
    {
        EvalChain($@"var c = {kind}(); warm(c.o);
            Object.defineProperty(c.c2, 'x', {{ value: 7, configurable: true }}); c.c2.m = function () {{ return 'mid'; }};
            show(c.o);").Should().Be("7|mid");
    }

    [TestMethod]
    [DataRow("Shaped")]
    [DataRow("Dict")]
    public void Multi_hop_shadow_added_on_intermediate_through_a_warm_store_site_wins(string kind)
    {
        EvalChain($@"var c = {kind}(); warm(c.o);
            function put(t) {{ t.m = function () {{ return 'put'; }}; }}
            for (var i = 0; i < 100; i++) {{ put(Object.create(c.c3)); }}
            put(c.c2);
            show(c.o);").Should().Be("1|put");
    }

    [TestMethod]
    [DataRow("Shaped")]
    [DataRow("Dict")]
    public void Multi_hop_accessor_shadow_defined_on_intermediate_wins(string kind)
    {
        EvalChain($@"var c = {kind}(); warm(c.o);
            Object.defineProperty(c.c1, 'x', {{ get: function () {{ return 8; }}, configurable: true }});
            show(c.o);").Should().Be("8|m1");
    }

    [TestMethod]
    [DataRow("Shaped")]
    [DataRow("Dict")]
    public void Multi_hop_property_added_to_dictionary_mode_intermediate_wins(string kind)
    {
        EvalChain($@"var c = {kind}();
            c.c2.gone = 1; delete c.c2.gone;
            warm(c.o);
            Object.defineProperty(c.c2, 'x', {{ value: 7, configurable: true }}); c.c2.m = function () {{ return 'mid'; }};
            show(c.o);").Should().Be("7|mid");
    }

    [TestMethod]
    [DataRow("Shaped")]
    [DataRow("Dict")]
    public void Multi_hop_property_deleted_from_holder_reads_undefined(string kind)
    {
        EvalChain($@"var c = {kind}(); warm(c.o);
            delete c.top.x; delete c.top.m;
            show(c.o);").Should().Be("undefined|TypeError");
    }

    [TestMethod]
    [DataRow("Shaped")]
    [DataRow("Dict")]
    public void Multi_hop_method_assigned_on_holder_is_seen(string kind)
    {
        EvalChain($@"var c = {kind}(); warm(c.o);
            c.top.m = function () {{ return 'm2'; }};
            show(c.o);").Should().Be("1|m2");
    }

    [TestMethod]
    public void Multi_hop_getter_replaced_on_holder_is_seen()
    {
        EvalChain(@"var c = Dict(); warm(c.o);
            Object.defineProperty(c.top, 'x', { get: function () { return 2; }, configurable: true });
            show(c.o);").Should().Be("2|m1");
    }

    [TestMethod]
    public void Multi_hop_data_turned_into_accessor_and_back_is_seen()
    {
        EvalChain(@"var c = Shaped(); warm(c.o);
            var seen = [];
            Object.defineProperty(c.top, 'x', { get: function () { return 2; }, configurable: true });
            seen.push(show(c.o)); warm(c.o);
            Object.defineProperty(c.top, 'x', { value: 3, writable: true, configurable: true });
            seen.push(show(c.o)); warm(c.o);
            c.top.x = 4;
            seen.push(show(c.o));
            seen.join(',');").Should().Be("2|m1,3|m1,4|m1");
    }

    [TestMethod]
    public void Multi_hop_accessor_without_getter_reads_undefined_until_one_is_defined()
    {
        EvalChain(@"var c = Shaped();
            Object.defineProperty(c.top, 'x', { set: function (v) { }, configurable: true });
            var seen = [];
            warm(c.o); seen.push(show(c.o));
            Object.defineProperty(c.top, 'x', { get: function () { return 6; } });
            seen.push(show(c.o));
            seen.join(',');").Should().Be("undefined|m1,6|m1");
    }

    [TestMethod]
    [DataRow("Shaped")]
    [DataRow("Dict")]
    public void Multi_hop_setPrototypeOf_on_receiver_reads_new_chain(string kind)
    {
        EvalChain($@"var c = {kind}(); warm(c.o);
            Object.setPrototypeOf(c.o, {{ x: 9, m: function () {{ return 'new'; }} }});
            show(c.o);").Should().Be("9|new");
    }

    [TestMethod]
    [DataRow("Shaped")]
    [DataRow("Dict")]
    public void Multi_hop_setPrototypeOf_on_intermediate_reads_new_chain(string kind)
    {
        EvalChain($@"var c = {kind}(); warm(c.o);
            Object.setPrototypeOf(c.c2, {{ x: 9, m: function () {{ return 'new'; }} }});
            show(c.o);").Should().Be("9|new");
    }

    [TestMethod]
    [DataRow("Shaped")]
    [DataRow("Dict")]
    public void Multi_hop_setPrototypeOf_null_on_intermediate_reads_undefined(string kind)
    {
        EvalChain($@"var c = {kind}(); warm(c.o);
            Object.setPrototypeOf(c.c3, null);
            show(c.o);").Should().Be("undefined|TypeError");
    }

    [TestMethod]
    [DataRow("Shaped")]
    [DataRow("Dict")]
    public void Multi_hop_same_receiver_shape_on_two_chains_reads_each_chain(string kind)
    {
        EvalChain($@"var a = {kind}(), b = build({{ x: 2, m: function () {{ return 'm2'; }} }});
            var seen = [];
            for (var i = 0; i < 50; i++) {{ seen = [show(a.o), show(b.o)]; }}
            seen.join(',');").Should().Be("1|m1,2|m2");
    }

    [TestMethod]
    public void Multi_hop_getter_and_method_receive_the_original_receiver()
    {
        EvalChain(@"
            var top = { m: function () { return this.id; } };
            Object.defineProperty(top, 'x', { get: function () { return this.id; } });
            var c1 = Object.create(Object.create(Object.create(top)));
            var a = Object.create(c1); a.id = 'a';
            var b = Object.create(c1); b.id = 'b';
            var s = '';
            for (var i = 0; i < 50; i++) { s = read(a) + read(b) + callM(a) + callM(b); }
            s;").Should().Be("abab");
    }

    [TestMethod]
    public void Getter_on_Object_prototype_receives_a_primitive_receiver()
    {
        EvalChain(@"
            Object.defineProperty(Object.prototype, 'x', {
                get: function () { 'use strict'; return typeof this; }, configurable: true
            });
            var s = '';
            for (var i = 0; i < 50; i++) { s = read(5) + '|' + read('str') + '|' + read(true) + '|' + read({}); }
            delete Object.prototype.x;
            s;").Should().Be("number|string|boolean|object");
    }

    [TestMethod]
    [DataRow("Shaped")]
    [DataRow("Dict")]
    public void Multi_hop_proxy_spliced_into_a_warm_chain_runs_its_get_trap(string kind)
    {
        EvalChain($@"var c = {kind}(); warm(c.o);
            var traps = 0;
            Object.setPrototypeOf(c.c2, new Proxy(c.c3, {{
                get: function (t, k, r) {{ traps++; return k === 'x' ? 42 : Reflect.get(t, k, r); }}
            }}));
            show(c.o) + '|' + traps;").Should().Be("42|m1|2");
    }

    [TestMethod]
    public void Multi_hop_proxy_in_chain_runs_its_get_trap_on_every_read()
    {
        EvalChain(@"var traps = 0;
            var top = { x: 1 };
            var proxy = new Proxy(top, { get: function (t, k, r) { traps++; return Reflect.get(t, k, r); } });
            var o = Object.create(Object.create(Object.create(proxy))); o.z = 0;
            var sum = 0;
            for (var i = 0; i < 50; i++) { sum += read(o); }
            sum + '|' + traps;").Should().Be("50|50");
    }

    [TestMethod]
    public void Multi_hop_getter_that_throws_propagates_and_later_reads_recover()
    {
        EvalChain(@"var fail = false;
            var top = {};
            Object.defineProperty(top, 'x', { get: function () { if (fail) { throw new RangeError('boom'); } return 1; } });
            var c = build(top);
            for (var i = 0; i < 100; i++) { read(c.o); }
            var seen = [];
            fail = true;
            try { read(c.o); seen.push('no throw'); } catch (e) { seen.push(e.constructor.name + ':' + e.message); }
            fail = false;
            seen.push(read(c.o));
            seen.join(',');").Should().Be("RangeError:boom,1");
    }

    [TestMethod]
    public void Multi_hop_getter_that_shadows_itself_during_its_call_is_replaced_on_the_next_read()
    {
        EvalChain(@"var calls = 0;
            var top = {};
            var c = build(top);
            Object.defineProperty(top, 'x', { configurable: true, get: function () {
                calls++;
                if (calls === 101) { Object.defineProperty(c.c1, 'x', { value: 'shadow' }); }
                return 'getter';
            } });
            for (var i = 0; i < 100; i++) { read(c.o); }
            var seen = [read(c.o), read(c.o), read(c.o), calls];
            seen.join(',');").Should().Be("getter,shadow,shadow,101");
    }

    [TestMethod]
    public void Multi_hop_getter_that_relinks_the_chain_during_its_call_is_left_behind()
    {
        EvalChain(@"var calls = 0;
            var top = {};
            var c = build(top);
            Object.defineProperty(top, 'x', { configurable: true, get: function () {
                calls++;
                if (calls === 101) { Object.setPrototypeOf(c.c2, { x: 'relinked' }); }
                return 'getter';
            } });
            for (var i = 0; i < 100; i++) { read(c.o); }
            var seen = [read(c.o), read(c.o), calls];
            seen.join(',');").Should().Be("getter,relinked,101");
    }

    [TestMethod]
    public void Multi_hop_getter_that_replaces_itself_during_its_call_is_replaced_on_the_next_read()
    {
        EvalChain(@"var top = {};
            var c = build(top);
            var swap = false;
            Object.defineProperty(top, 'x', { configurable: true, get: function () {
                if (swap) { Object.defineProperty(top, 'x', { configurable: true, get: function () { return 'second'; } }); }
                return 'first';
            } });
            for (var i = 0; i < 100; i++) { read(c.o); }
            swap = true;
            [read(c.o), read(c.o)].join(',');").Should().Be("first,second");
    }

    [TestMethod]
    [DataRow("Shaped")]
    [DataRow("Dict")]
    public void Multi_hop_frozen_holder_still_reads_its_values(string kind)
    {
        EvalChain($@"var c = {kind}(); warm(c.o);
            Object.freeze(c.top);
            show(c.o);").Should().Be("1|m1");
    }

    // =========================================================================
    // Reads and writes inside one loop that runs long enough to be compiled
    // =========================================================================

    // receiver -> mid -> top. The loop reads through `o` 6000 times and runs
    // the change once, at iteration 3000. The change is an assignment, a
    // delete or a native call on values built before the loop, so the loop
    // body holds nothing that sends that iteration back to the interpreter.
    private static JsValue EvalHotLoop(string setup, string read, string change)
        => Eval($@"(function () {{
            var top = {{}}, mid = Object.create(top), o = Object.create(mid);
            o.own = 0;
            {setup}
            var seen = [], last;
            for (var i = 0; i < 6000; i++) {{
                if (i === 3000) {{ {change} }}
                var v = {read};
                if (v !== last) {{ seen.push(i + ':' + v); last = v; }}
            }}
            return seen.join(',');
        }})();");

    [TestMethod]
    [DataRow("", "o.x = 'own';", "0:top,3000:own")]
    [DataRow("", "mid.x = 'mid';", "0:top,3000:mid")]
    [DataRow("", "top.x = 'written';", "0:top,3000:written")]
    [DataRow("", "delete top.x;", "0:top,3000:undefined")]
    [DataRow("var d = { configurable: true, get: function () { return 'getter'; } };", "Object.defineProperty(top, 'x', d);", "0:top,3000:getter")]
    [DataRow("var d = { configurable: true, get: function () { return 'getter'; } };", "Object.defineProperty(mid, 'x', d);", "0:top,3000:getter")]
    [DataRow("var p = { x: 'relinked' };", "Object.setPrototypeOf(o, p);", "0:top,3000:relinked")]
    [DataRow("var p = { x: 'relinked' };", "Object.setPrototypeOf(mid, p);", "0:top,3000:relinked")]
    public void Hot_loop_inherited_data_read_sees_a_change_made_mid_loop(string prepare, string change, string expected)
    {
        EvalHotLoop("top.x = 'top';" + prepare, "o.x", change).AsString.Should().Be(expected);
    }

    [TestMethod]
    [DataRow("var d = { configurable: true, value: 'own' };", "Object.defineProperty(o, 'x', d);", "0:first,3000:own")]
    [DataRow("var d = { configurable: true, value: 'mid' };", "Object.defineProperty(mid, 'x', d);", "0:first,3000:mid")]
    [DataRow("var d = { configurable: true, get: function () { return 'second'; } };", "Object.defineProperty(top, 'x', d);", "0:first,3000:second")]
    [DataRow("var d = { configurable: true, value: 'data' };", "Object.defineProperty(top, 'x', d);", "0:first,3000:data")]
    [DataRow("var d = { configurable: true, get: function () { return 'mid getter'; } };", "Object.defineProperty(mid, 'x', d);", "0:first,3000:mid getter")]
    [DataRow("", "delete top.x;", "0:first,3000:undefined")]
    [DataRow("var p = { x: 'relinked' };", "Object.setPrototypeOf(o, p);", "0:first,3000:relinked")]
    [DataRow("var p = { get x() { return 'relinked'; } };", "Object.setPrototypeOf(mid, p);", "0:first,3000:relinked")]
    public void Hot_loop_inherited_getter_read_sees_a_change_made_mid_loop(string prepare, string change, string expected)
    {
        EvalHotLoop("Object.defineProperty(top, 'x', { configurable: true, get: function () { return 'first'; } });" + prepare, "o.x", change)
            .AsString.Should().Be(expected);
    }

    [TestMethod]
    [DataRow("", "o.m = Math.floor;", "0:2.5,3000:-3")]
    [DataRow("", "mid.m = Math.floor;", "0:2.5,3000:-3")]
    [DataRow("", "top.m = Math.ceil;", "0:2.5,3000:-2")]
    [DataRow("var d = { configurable: true, get: function () { return Math.floor; } };", "Object.defineProperty(top, 'm', d);", "0:2.5,3000:-3")]
    [DataRow("var p = { m: Math.floor };", "Object.setPrototypeOf(o, p);", "0:2.5,3000:-3")]
    [DataRow("var p = { m: Math.ceil };", "Object.setPrototypeOf(mid, p);", "0:2.5,3000:-2")]
    public void Hot_loop_inherited_method_call_sees_a_change_made_mid_loop(string prepare, string change, string expected)
    {
        EvalHotLoop("top.m = Math.abs;" + prepare, "o.m(-2.5)", change).AsString.Should().Be(expected);
    }

    [TestMethod]
    [DataRow("mid.x = 'mid';", "0:top,3000:mid")]
    [DataRow("top.x = 'written';", "0:top,3000:written")]
    [DataRow("delete top.x;", "0:top,3000:undefined")]
    public void Hot_loop_dictionary_mode_holder_read_sees_a_change_made_mid_loop(string change, string expected)
    {
        EvalHotLoop("top.x = 'top'; top.gone = 1; delete top.gone;", "o.x", change).AsString.Should().Be(expected);
    }

    [TestMethod]
    [DataRow("var d = { configurable: true, set: function (x) { sets++; } };", "Object.defineProperty(proto, 'v', d);", "3000|3000|false")]
    [DataRow("var d = { configurable: true, writable: false, value: 'fixed' };", "Object.defineProperty(proto, 'v', d);", "3000|0|false")]
    [DataRow("var p = { set v(x) { sets++; } };", "Object.setPrototypeOf(proto, p);", "3000|3000|false")]
    public void Hot_loop_property_add_stops_when_the_chain_gains_a_setter_or_read_only_property(string prepare, string change, string expected)
    {
        Eval($@"(function () {{
            var proto = {{}}, sets = 0, added = 0, t, hasOwn = Object.prototype.hasOwnProperty;
            {prepare}
            for (var i = 0; i < 6000; i++) {{
                if (i === 3000) {{ {change} }}
                t = Object.create(proto);
                t.v = i;
                if (hasOwn.call(t, 'v')) {{ added++; }}
            }}
            return added + '|' + sets + '|' + hasOwn.call(t, 'v');
        }})();").AsString.Should().Be(expected);
    }

    [TestMethod]
    public void Hot_loop_makes_the_first_call_of_functions_that_have_not_run()
    {
        Eval(@"(function () {
            function direct(n) { return n * 2 + 1; }
            function target(n) { return this.base + n; }
            var bound = target.bind({ base: 100 });
            var holder = Object.create({ get late() { return inner(); } });
            function inner() { return 'got'; }
            var sum = 0, seen = [];
            for (var i = 0; i < 6000; i++) {
                sum += i & 1;
                if (i === 4000) { seen.push(direct(i)); }
                if (i === 4500) { seen.push(bound(i)); }
                if (i === 5000) { seen.push(holder.late); }
            }
            return seen.join(',') + '|' + sum;
        })();").AsString.Should().Be("8001,4600,got|3000");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-array-exotic-objects", "10.4.2 Array Exotic Objects")]
    [SpecFact]
    public void Array_reads_and_writes_at_one_site_keep_length_and_elements_live()
    {
        // With a length in Object.prototype's storage, one read site sees
        // arrays of different lengths, an object that
        // inherits from an array, and a method on Array.prototype that is
        // replaced; one write site stores to a far-sparse element by name.
        Eval(@"(function () {
            function len(o) { return o.length; }
            function el(o) { return o['100']; }
            function put(o, v) { o['100'] = v; }
            Object.prototype.length = -1000;
            var s = 0;
            for (var i = 0; i < 50; i++) { var a = []; a.length = i; s += len(a); }
            var arr = [1, 2, 3];
            var heir = Object.create(arr);
            s += len(heir) + len(arr);
            var sparse = []; sparse[100] = 'x';
            for (var j = 0; j < 20; j++) { el(sparse); put(sparse, j); }
            Object.defineProperty(sparse, '100', { writable: false, configurable: false });
            put(sparse, 'no');
            sparse.length = 0;
            var push = Array.prototype.push;
            Array.prototype.push = function () { return 'mine'; };
            var replaced = [].push(1);
            Array.prototype.push = push;
            delete Object.prototype.length;
            return s + '|' + el([]) + '|' + sparse.length + ',' + sparse[100] + '|' + replaced + [].push(1, 2);
        })();").AsString.Should().Be("1231|undefined|101,19|mine2");
    }
}
