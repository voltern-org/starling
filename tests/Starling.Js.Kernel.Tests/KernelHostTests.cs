// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using AwesomeAssertions;

namespace Starling.Js.Kernel.Tests;

/// <summary>
/// Host objects under the rule the kernel uses: a cell owns its host object,
/// a C# reference to a host object does not keep its cell alive, and the
/// collector empties the members of a host object when it frees the cell.
/// Each test runs with the default collector and in stress mode.
/// </summary>
[TestClass]
public class KernelHostTests
{
    private static KernelVm NewVm(bool stress) => new(new KernelOptions { Stress = stress });

    private static double Run(KernelVm vm, string source) => vm.RunNumber(KernelScriptTests.Compile(source));

    /// <summary>Makes the host object a global of the VM, with the methods of its type.</summary>
    private static void Expose(KernelVm vm, string name, HostObject host)
    {
        byte anchor = 0;
        using var scope = new HandleScope(vm, ref anchor);
        var prototype = scope.NewObject();
        if (host is Counter)
        {
            scope.SetProperty(prototype, "add", scope.NewFunction<Counter.Add>());
            scope.DefineGetter(prototype, "count", scope.NewFunction<Counter.GetCount>());
        }
        else
        {
            scope.SetProperty(prototype, "on", scope.NewFunction<Emitter.On>());
            scope.SetProperty(prototype, "emit", scope.NewFunction<Emitter.Emit>());
            scope.SetProperty(prototype, "keep", scope.NewFunction<Emitter.Keep>());
            scope.SetProperty(prototype, "kept", scope.NewFunction<Emitter.Kept>());
        }

        scope.SetProperty(scope.Global(), name, scope.Wrap(host, prototype));
    }

    /// <summary>Removes the reference that <see cref="Expose"/> made.</summary>
    private static void Hide(KernelVm vm, string name)
    {
        byte anchor = 0;
        using var scope = new HandleScope(vm, ref anchor);
        scope.SetProperty(scope.Global(), name, scope.Undefined());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void A_script_calls_a_host_method_and_reads_a_host_property(bool stress)
    {
        using var vm = NewVm(stress);
        Expose(vm, "host", new Counter());

        var result = Run(vm, """
            (function () {
              var acc = 0;
              for (var i = 0; i < 300; i++) { acc = (acc + host.add(i & 7) + host.count) | 0; }
              return acc;
            })()
            """);

        result.Should().Be(312892);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void A_host_method_called_on_another_receiver_throws_a_TypeError(bool stress)
    {
        using var vm = NewVm(stress);
        Expose(vm, "host", new Counter());

        var result = Run(vm, """
            (function () {
              var f = host.add, r = 0;
              try { f.call({}, 1); } catch (e) { r = 9; }
              return r + f.call(host, 2) * 10 + host.count * 100;
            })()
            """);

        result.Should().Be(229);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void A_host_method_called_on_a_host_object_of_another_type_throws_a_TypeError(bool stress)
    {
        using var vm = NewVm(stress);
        Expose(vm, "host", new Counter());
        Expose(vm, "e", new Emitter());

        var result = Run(vm, """
            (function () {
              var r = 0;
              try { host.add.call(e, 1); } catch (err) { r += 1; }
              try { e.emit.call(host, 1); } catch (err) { r += 2; }
              return r + host.add(4) * 10;
            })()
            """);

        result.Should().Be(43);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void A_host_function_reads_a_missing_argument_as_undefined_and_returns_undefined_by_default(bool stress)
    {
        using var vm = NewVm(stress);
        Expose(vm, "e", new Emitter());

        var result = Run(vm, """
            (function () {
              var u, r = 0;
              if (e.keep(7) === u) { r += 1; }
              if (e.kept() === 7) { r += 2; }
              if (e.keep() === u) { r += 4; }
              if (e.kept() === u) { r += 8; }
              if (e.on(function (x) { return x; }) === u) { r += 16; }
              if (e.on() === u) { r += 32; }
              return r;
            })()
            """);

        result.Should().Be(63);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void A_host_function_that_calls_a_value_that_is_not_a_function_throws_a_TypeError(bool stress)
    {
        using var vm = NewVm(stress);
        Expose(vm, "e", new Emitter());

        var result = Run(vm, """
            (function () {
              var r = 0;
              try { e.emit(1); } catch (err) { r += 1; }
              e.on(1);
              try { e.emit(1); } catch (err) { r += 2; }
              e.on(function (x) { return x + 4; });
              return r + e.emit(1) * 10;
            })()
            """);

        result.Should().Be(53);
    }

    [TestMethod]
    public void A_csharp_exception_in_a_host_function_reaches_the_caller_and_the_vm_still_runs()
    {
        using var vm = NewVm(stress: false);
        Expose(vm, "host", new Counter());

        // Counter.Add reads its argument as a number without a check.
        var act = () => Run(vm, "(function () { try { return host.add(); } catch (e) { return 1; } })()");

        act.Should().Throw<InvalidOperationException>();
        Run(vm, "(function () { return host.add(3); })()").Should().Be(3);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void The_collector_frees_a_cycle_of_host_objects_and_listener_closures(bool stress)
    {
        using var vm = NewVm(stress);
        var a = new Emitter();
        var b = new Emitter();
        Expose(vm, "a", a);
        Expose(vm, "b", b);
        Run(vm, """
            (function () {
              var x = a, y = b;
              x.on(function () { return y; });
              y.on(function () { return x; });
              return 1;
            })()
            """);
        a.HasListener.Should().BeTrue();
        b.HasListener.Should().BeTrue();

        Hide(vm, "a");
        Hide(vm, "b");
        vm.Collect();

        a.HasCell.Should().BeFalse();
        b.HasCell.Should().BeFalse();
        a.HasListener.Should().BeFalse();
        b.HasListener.Should().BeFalse();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void A_host_object_that_only_csharp_code_holds_keeps_no_value_and_no_cell(bool stress)
    {
        // C# code holds Q. No JS root reaches the cell of Q. Q stores the cell of P.
        using var vm = NewVm(stress);
        var q = new Emitter();
        var p = new Emitter();
        Expose(vm, "q", q);
        Expose(vm, "p", p);
        Run(vm, "(function () { q.keep(p); return 1; })()");
        q.HasKept.Should().BeTrue();

        Hide(vm, "q");
        Hide(vm, "p");
        vm.Collect();

        q.HasCell.Should().BeFalse();
        q.HasKept.Should().BeFalse();
        p.HasCell.Should().BeFalse();

        // Q gets a new cell, which holds nothing of the old one.
        Expose(vm, "q", q);
        Run(vm, "(function () { var u; return q.kept() === u ? 1 : 0; })()").Should().Be(1);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void A_host_object_that_a_script_still_reaches_keeps_its_cell_when_its_holder_is_freed(bool stress)
    {
        using var vm = NewVm(stress);
        var q = new Emitter();
        var p = new Emitter();
        Expose(vm, "q", q);
        Expose(vm, "p", p);
        Run(vm, "(function () { q.keep(p); p.on(function (x) { return x + 4; }); return 1; })()");

        Hide(vm, "q");
        vm.Collect();

        q.HasCell.Should().BeFalse();
        p.HasCell.Should().BeTrue();
        Run(vm, "(function () { return p.emit(1); })()").Should().Be(5);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void A_host_object_that_only_a_member_of_a_rooted_host_object_reaches_stays_usable(bool stress)
    {
        // No C# code holds P. Only a member of Q reaches the cell of P.
        using var vm = NewVm(stress);
        Expose(vm, "q", new Emitter());
        KeepAnotherEmitterInQ(vm);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        vm.Collect();

        Run(vm, "(function () { return q.kept().emit(1); })()").Should().Be(5);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void KeepAnotherEmitterInQ(KernelVm vm)
    {
        Expose(vm, "p", new Emitter());
        Run(vm, "(function () { q.keep(p); p.on(function (x) { return x + 4; }); return 1; })()");
        Hide(vm, "p");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void A_listener_on_a_host_object_that_a_rooted_host_object_reports_still_fires(bool stress)
    {
        using var vm = NewVm(stress);
        var parent = new Emitter();
        var child = new Emitter();
        parent.Child = child;
        Expose(vm, "parent", parent);
        Expose(vm, "child", child);
        Run(vm, "(function () { child.on(function (x) { return x + 1; }); return 1; })()");
        var root = parent.Root(vm);
        Hide(vm, "parent");
        Hide(vm, "child");

        vm.Collect();

        child.HasCell.Should().BeTrue();
        child.Fire(vm, 41).Should().Be(42);

        root.Dispose();
        vm.Collect();

        parent.HasCell.Should().BeFalse();
        child.HasCell.Should().BeFalse();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void A_throw_in_a_listener_reaches_the_catch_block_around_the_host_call(bool stress)
    {
        using var vm = NewVm(stress);
        Expose(vm, "e", new Emitter());

        var result = Run(vm, """
            (function () {
              e.on(function (x) { var n = null; return n.missing; });
              var r = 0;
              try { e.emit(1); } catch (err) { r = 9; }
              e.on(function (x) { return x + 1; });
              return r + e.emit(1);
            })()
            """);

        result.Should().Be(11);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void A_host_function_that_calls_itself_without_end_throws_a_RangeError(bool stress)
    {
        using var vm = NewVm(stress);
        Expose(vm, "e", new Emitter());

        var result = Run(vm, """
            (function () {
              e.on(e.emit);
              try { e.emit(1); } catch (err) { return 7; }
              return 0;
            })()
            """);

        result.Should().Be(7);
    }

    [TestMethod]
    public void A_throw_in_a_listener_reaches_csharp_code_that_called_it()
    {
        using var vm = NewVm(stress: false);
        var emitter = new Emitter();
        Expose(vm, "e", emitter);
        Run(vm, "(function () { e.on(function (x) { var n = null; return n.missing; }); return 1; })()");

        var act = () => emitter.Fire(vm, 1);

        act.Should().Throw<KernelJsException>().WithMessage("TypeError*");
    }

    [TestMethod]
    public void A_host_object_without_a_cell_rejects_a_value()
    {
        using var vm = NewVm(stress: false);
        var emitter = new Emitter();

        var act = () => emitter.KeepNumber(vm, 1);

        act.Should().Throw<InvalidOperationException>();
    }

    [TestMethod]
    public void Disposing_the_vm_takes_the_cell_from_its_host_objects()
    {
        var emitter = new Emitter();
        using (var vm = NewVm(stress: false))
        {
            Expose(vm, "e", emitter);
            Run(vm, "(function () { e.keep(e); return 1; })()");
            emitter.HasKept.Should().BeTrue();
        }

        emitter.HasCell.Should().BeFalse();
        emitter.HasKept.Should().BeFalse();
    }

    private sealed class Counter : HostObject
    {
        private int _count;

        protected override void VisitMembers(ref MemberVisitor visitor)
        {
        }

        public readonly struct Add : IHostFunction
        {
            public static void Invoke(ref CallContext context)
            {
                var counter = context.Receiver<Counter>();
                counter._count = (counter._count + (int)context.Argument(0).AsNumber()) & 0xFFFF;
                context.Return(counter._count);
            }
        }

        public readonly struct GetCount : IHostFunction
        {
            public static void Invoke(ref CallContext context) => context.Return(context.Receiver<Counter>()._count);
        }
    }

    /// <summary>A host object with one listener, one kept value and one child host object.</summary>
    private sealed class Emitter : HostObject
    {
        private Member _listener;
        private Member _kept;

        public Emitter? Child { get; set; }

        public bool HasListener => !_listener.IsEmpty;

        public bool HasKept => !_kept.IsEmpty;

        protected override void VisitMembers(ref MemberVisitor visitor)
        {
            visitor.Visit(ref _listener);
            visitor.Visit(ref _kept);
            visitor.Visit(Child);
        }

        public Root Root(KernelVm vm)
        {
            byte anchor = 0;
            using var scope = new HandleScope(vm, ref anchor);
            return scope.CreateRoot(scope.Wrap(this, scope.Undefined()));
        }

        /// <summary>Calls the listener from C# code.</summary>
        public double Fire(KernelVm vm, double argument)
        {
            byte anchor = 0;
            using var scope = new HandleScope(vm, ref anchor);
            var listener = GetMember(scope, ref _listener);
            return scope.Call(listener, scope.Wrap(this, scope.Undefined()), scope.Number(argument)).AsNumber();
        }

        public void KeepNumber(KernelVm vm, double value)
        {
            byte anchor = 0;
            using var scope = new HandleScope(vm, ref anchor);
            SetMember(ref _kept, scope.Number(value));
        }

        public readonly struct On : IHostFunction
        {
            public static void Invoke(ref CallContext context)
            {
                var self = context.Receiver<Emitter>();
                self.SetMember(ref self._listener, context.Argument(0));
            }
        }

        public readonly struct Emit : IHostFunction
        {
            public static void Invoke(ref CallContext context)
            {
                var self = context.Receiver<Emitter>();
                byte anchor = 0;
                using var scope = new HandleScope(context.Vm, ref anchor);
                var listener = GetMember(scope, ref self._listener);
                context.Return(scope.Call(listener, context.This, context.Argument(0)));
            }
        }

        public readonly struct Keep : IHostFunction
        {
            public static void Invoke(ref CallContext context)
            {
                var self = context.Receiver<Emitter>();
                self.SetMember(ref self._kept, context.Argument(0));
            }
        }

        public readonly struct Kept : IHostFunction
        {
            public static void Invoke(ref CallContext context)
            {
                var self = context.Receiver<Emitter>();
                byte anchor = 0;
                using var scope = new HandleScope(context.Vm, ref anchor);
                context.Return(GetMember(scope, ref self._kept));
            }
        }
    }
}
