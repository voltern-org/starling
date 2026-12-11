// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Js.Runtime.Regex;
using Starling.RegExp;

var runtime = new JsRuntime();
var timer = Stopwatch.StartNew();
runtime.RegisterGlobal("clockMs", _ => JsValue.Number(timer.Elapsed.TotalMilliseconds));
runtime.RegisterGlobal("allocatedBytes", _ => JsValue.Number(GC.GetAllocatedBytesForCurrentThread()));
runtime.RegisterGlobal("writeRow", args =>
{
    Console.WriteLine(JsValue.ToStringValue(args[0]));
    return JsValue.Undefined;
});
runtime.RegisterGlobal("prepareMatcher", args =>
{
    var matcher = RegexBackendSelector.Compile(JsValue.ToStringValue(args[0]), RegexFlags.None);
    var input = JsValue.ToStringValue(args[1]);
    var spans = new int[2 * (1 + matcher.CaptureCount)];
    runtime.RegisterGlobal("matchBatch", batch =>
    {
        int sum = 0;
        int count = (int)batch[0].AsNumber;
        for (int i = 0; i < count; i++)
        {
            sum += matcher.ExecSpans(input, 0, spans, out var start, out _) ? start : -1;
        }

        return JsValue.Number(sum);
    });
    return JsValue.Undefined;
});
var source = File.ReadAllText(args[0]);
new JsVm(runtime).Run(JsCompiler.CompileForEval(new JsParser(source).ParseProgram()));
if (GregsExRegexMatcher.ParseFallbacks + GregsExRegexMatcher.LimitFallbacks + GregsExRegexMatcher.OtherFallbacks + GregsExRegexMatcher.CapacityGrowths > 0)
{
    Console.WriteLine($"# parse={GregsExRegexMatcher.ParseFallbacks} limit={GregsExRegexMatcher.LimitFallbacks} other={GregsExRegexMatcher.OtherFallbacks} growths={GregsExRegexMatcher.CapacityGrowths}");
}
