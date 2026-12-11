// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using BenchmarkDotNet.Attributes;
using Starling.Js.Bytecode;
using Starling.Js.Kernel;
using Starling.Js.Parse;

namespace Starling.JsEngineBench;

/// <summary>
/// The scripts of <see cref="JsCallBench"/> on the kernel interpreter. A
/// script is compiled once. Each invocation makes a VM, runs the script and
/// frees the VM's heap, as <see cref="JsCallBench"/> makes a runtime per
/// invocation. Each run must return the value Node.js returns for the script.
/// </summary>
[MemoryDiagnoser]
public class KernelCallBench
{
    [Params("calls", "challenge", "closures", "fib", "forof", "globals", "literals", "objects", "sieve", "trycatch")]
    public string Name = "";

    private Chunk _chunk = null!;

    private double _expected;

    [GlobalSetup]
    public void Setup()
    {
        var script = JsCallBench.Scripts[Name];
        _chunk = JsCompiler.CompileForEval(new JsParser(script.Source).ParseProgram());
        _expected = script.Expected;
    }

    [Benchmark]
    public double Run()
    {
        using var vm = new KernelVm();
        var result = vm.RunNumber(_chunk);
        if (result != _expected)
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                $"{Name} returned {result}, expected {_expected}."));
        }

        return result;
    }
}
