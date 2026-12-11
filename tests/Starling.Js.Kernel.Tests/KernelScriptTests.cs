// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;

namespace Starling.Js.Kernel.Tests;

/// <summary>
/// The kernel interpreter returns what Node.js returns. Each script also runs
/// in stress mode, where the VM collects before every allocation, overwrites
/// freed cells, checks after each collection that no live cell or root refers
/// to a freed cell, and checks the interpreter's stack bounds on every
/// instruction.
/// </summary>
[TestClass]
public class KernelScriptTests
{
    internal static Chunk Compile(string source) => JsCompiler.CompileForEval(new JsParser(source).ParseProgram());

    private static double Run(string source, bool stress)
    {
        using var vm = new KernelVm(new KernelOptions { Stress = stress });
        return vm.RunNumber(Compile(source));
    }

    [TestMethod]
    [DynamicData(nameof(KernelScripts.Names), typeof(KernelScripts))]
    public void Script_returns_the_Node_result(string name)
    {
        var (source, expected) = KernelScripts.All[name];

        Run(source, stress: false).Should().Be(expected);
    }

    [TestMethod]
    [DynamicData(nameof(KernelScripts.Names), typeof(KernelScripts))]
    public void Script_returns_the_Node_result_when_every_allocation_collects(string name)
    {
        var (source, expected) = KernelScripts.All[name];

        Run(source, stress: true).Should().Be(expected);
    }

    [TestMethod]
    public void A_script_that_allocates_past_the_floor_collects_and_keeps_its_result()
    {
        var (source, expected) = KernelScripts.All["survivors"];
        using var vm = new KernelVm(new KernelOptions { CollectionFloorBytes = 4096 });

        vm.RunNumber(Compile(source)).Should().Be(expected);

        vm.CollectionCount.Should().BePositive();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void A_read_of_a_captured_let_before_its_initialization_throws_a_ReferenceError(bool stress)
    {
        var act = () => Run("(function () { function read() { return v; } read(); let v = 1; return 0; })()", stress);

        act.Should().Throw<KernelJsException>().WithMessage("ReferenceError*");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Unbounded_recursion_throws_a_RangeError(bool stress)
    {
        var act = () => Run("function r(n) { return r(n + 1) + 1; }\nr(0)", stress);

        act.Should().Throw<KernelJsException>().WithMessage("RangeError: Maximum call stack size exceeded");
    }

    [TestMethod]
    public void A_read_of_an_undeclared_global_throws_a_ReferenceError()
    {
        var act = () => Run("(function () { return missing; })()", stress: false);

        act.Should().Throw<KernelJsException>().WithMessage("ReferenceError: missing is not defined");
    }

    [TestMethod]
    public void A_class_constructor_called_without_new_throws_a_TypeError()
    {
        var act = () => Run("(function () { class A { self() { return A; } } return A(); })()", stress: false);

        act.Should().Throw<KernelJsException>().WithMessage("TypeError*");
    }

    [TestMethod]
    public void An_opcode_outside_the_subset_is_rejected_before_the_script_runs()
    {
        var act = () => Run("(function () { var a = 7; return a / 2; })()", stress: false);

        act.Should().Throw<KernelUnsupportedException>();
    }

    [TestMethod]
    public void A_class_that_redefines_an_accessor_as_a_method_is_rejected()
    {
        var act = () => Run("(function () { class A { get x() { return 1; } x() { return A; } } return new A().x(); })()", stress: false);

        act.Should().Throw<KernelUnsupportedException>();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void The_host_stops_a_loop_without_end_and_the_vm_runs_the_next_program(bool stress)
    {
        using var stop = new CancellationTokenSource();
        using var vm = new KernelVm(new KernelOptions { Stress = stress }) { AbortToken = stop.Token };
        var loop = Compile("(function () { var i = 0; for (;;) { i = (i + 1) | 0; } })()");
        stop.Cancel();

        var act = () => vm.RunNumber(loop);

        act.Should().Throw<OperationCanceledException>();
        vm.AbortToken = CancellationToken.None;
        vm.RunNumber(Compile("(function () { var s = 0; for (var i = 0; i < 5000; i++) { s = (s + i) | 0; } return s; })()")).Should().Be(12497500);
    }

    [TestMethod]
    public void A_vm_runs_a_second_program_after_an_uncaught_throw()
    {
        using var vm = new KernelVm();
        var failing = () => vm.RunNumber(Compile("function r(n) { return r(n + 1) + 1; }\nr(0)"));
        failing.Should().Throw<KernelJsException>();

        vm.RunNumber(Compile(KernelScripts.All["fib"].Source)).Should().Be(KernelScripts.All["fib"].Expected);
    }
}
