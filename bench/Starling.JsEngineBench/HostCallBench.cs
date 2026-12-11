// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using Starling.Js.Bytecode;
using Starling.Js.Jit;
using Starling.Js.Kernel;
using Starling.Js.Parse;
using Starling.Js.Runtime;

namespace Starling.JsEngineBench;

/// <summary>
/// A loop that calls a C# method on a host object and reads one of its
/// accessor properties. <see cref="EngineTable"/> defines the host object as
/// the page bindings do: a plain wrapper object, native functions on its
/// prototype, and a weak table from the wrapper to the C# object.
/// <see cref="EngineSubclass"/> makes the wrapper a <see cref="JsObject"/>
/// subclass that holds the state, so the call needs no table.
/// <see cref="Kernel"/> runs the same script on the kernel interpreter with a
/// <see cref="HostObject"/>. Each invocation makes its runtime or VM. Each
/// run must return the value Node.js returns for the same loop over a plain
/// object.
/// </summary>
[MemoryDiagnoser]
public class HostCallBench
{
    internal const string Source = """
        (function () {
          var acc = 0;
          for (var i = 0; i < 1000000; i++) { acc = (acc + host.add(i & 7) + host.count) | 0; }
          return acc;
        })()
        """;

    internal const double Expected = 814803008;

    private static readonly ConditionalWeakTable<JsObject, Counter> WrapperToCounter = [];

    private Chunk _chunk = null!;

    /// <summary>Run the engine cases with the compiled tier. The kernel has none.</summary>
    [Params(false, true)]
    public bool Jit;

    [GlobalSetup]
    public void Setup() => _chunk = JsCompiler.CompileForEval(new JsParser(Source).ParseProgram());

    [Benchmark(Baseline = true)]
    public double EngineTable()
    {
        var runtime = new JsRuntime();
        var realm = runtime.Realm;
        var prototype = new JsObject(realm.ObjectPrototype);
        var add = new JsNativeFunction(realm, "add", 1, static (thisValue, args) =>
        {
            var counter = CounterOf(thisValue);
            counter.Count = (counter.Count + (int)args[0].AsNumber) & 0xFFFF;
            return JsValue.Number(counter.Count);
        }, isConstructor: false);
        var count = new JsNativeFunction(realm, "get count", 0,
            static (thisValue, _) => JsValue.Number(CounterOf(thisValue).Count), isConstructor: false);
        prototype.DefineOwnProperty("add",
            PropertyDescriptor.Data(JsValue.Object(add), writable: true, enumerable: true, configurable: true));
        prototype.DefineOwnProperty("count", PropertyDescriptor.Accessor(count, null, enumerable: true, configurable: true));

        var wrapper = new JsObject(prototype);
        WrapperToCounter.Add(wrapper, new Counter());
        runtime.SetGlobal("host", JsValue.Object(wrapper));
        return Check(RunEngine(runtime));
    }

    [Benchmark]
    public double EngineSubclass()
    {
        var runtime = new JsRuntime();
        var realm = runtime.Realm;
        var prototype = new JsObject(realm.ObjectPrototype);
        var add = new JsNativeFunction(realm, "add", 1, static (thisValue, args) =>
        {
            var counter = CounterObjectOf(thisValue);
            counter.Count = (counter.Count + (int)args[0].AsNumber) & 0xFFFF;
            return JsValue.Number(counter.Count);
        }, isConstructor: false);
        var count = new JsNativeFunction(realm, "get count", 0,
            static (thisValue, _) => JsValue.Number(CounterObjectOf(thisValue).Count), isConstructor: false);
        prototype.DefineOwnProperty("add",
            PropertyDescriptor.Data(JsValue.Object(add), writable: true, enumerable: true, configurable: true));
        prototype.DefineOwnProperty("count", PropertyDescriptor.Accessor(count, null, enumerable: true, configurable: true));

        runtime.SetGlobal("host", JsValue.Object(new CounterObject(prototype)));
        return Check(RunEngine(runtime));
    }

    [Benchmark]
    public double Kernel()
    {
        using var vm = new KernelVm();
        DefineHost(vm);
        return Check(vm.RunNumber(_chunk));
    }

    /// <summary>Defines the global <c>host</c> of the script in a kernel VM.</summary>
    internal static void DefineHost(KernelVm vm)
    {
        byte anchor = 0;
        using var scope = new HandleScope(vm, ref anchor);
        var prototype = scope.NewObject();
        scope.SetProperty(prototype, "add", scope.NewFunction<KernelAdd>());
        scope.DefineGetter(prototype, "count", scope.NewFunction<KernelCount>());
        scope.SetProperty(scope.Global(), "host", scope.Wrap(new KernelCounter(), prototype));
    }

    private double RunEngine(JsRuntime runtime)
    {
        var result = new JsVm(runtime) { JitMode = Jit ? JitMode.Tiered : JitMode.Off }.Run(_chunk);
        return result.IsNumber ? result.AsNumber : double.NaN;
    }

    private static double Check(double result) =>
        result == Expected
            ? result
            : throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                $"hostcall returned {result}, expected {Expected}."));

    private static Counter CounterOf(JsValue thisValue) =>
        thisValue.IsObject && WrapperToCounter.TryGetValue(thisValue.AsObject, out var counter)
            ? counter
            : throw new InvalidOperationException("The receiver is not the host object.");

    private static CounterObject CounterObjectOf(JsValue thisValue) =>
        thisValue.IsObject && thisValue.AsObject is CounterObject counter
            ? counter
            : throw new InvalidOperationException("The receiver is not the host object.");

    private readonly struct KernelAdd : IHostFunction
    {
        public static void Invoke(ref CallContext context)
        {
            var counter = context.Receiver<KernelCounter>();
            counter.Count = (counter.Count + (int)context.Argument(0).AsNumber()) & 0xFFFF;
            context.Return(counter.Count);
        }
    }

    private readonly struct KernelCount : IHostFunction
    {
        public static void Invoke(ref CallContext context) => context.Return(context.Receiver<KernelCounter>().Count);
    }

    private sealed class Counter
    {
        public int Count;
    }

    private sealed class CounterObject(JsObject prototype) : JsObject(prototype)
    {
        public int Count;
    }

    private sealed class KernelCounter : HostObject
    {
        public int Count;

        protected override void VisitMembers(ref MemberVisitor visitor)
        {
        }
    }
}
