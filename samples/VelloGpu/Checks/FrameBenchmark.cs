// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Starling.Common.Image;
using Starling.Engine;
using Starling.Paint;
using Starling.Rendering.Vello;

internal sealed class FrameBenchmark(VelloDevice gpu, string scene, int sweep) : IRenderDevice<BitmapView>
{
    private readonly IRenderDevice<BitmapView> _cpu = new Painter().CreateBitmapDevice();

    public static async Task RunAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STARLING_PAINT_BACKEND")) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STARLING_VELLO_TRACE")))
        {
            throw new InvalidOperationException("Unset STARLING_PAINT_BACKEND and STARLING_VELLO_TRACE before timing.");
        }

        var article = "<style>body{margin:32px auto;width:920px;font:18px/1.5 sans-serif;color:#123456}</style><h1>Regional operations</h1>" +
            string.Concat(Enumerable.Repeat("<p>Teams review the delivery schedule before each shift. The report includes arrival times, route changes and outstanding orders for every distribution center.</p>", 12));
        var cards = "<style>body{background:#eef2f8;margin:0}section{display:inline-block;width:270px;height:104px;margin:12px;background:white;border-radius:10px}b,i{display:block;background:#215188;height:15px;margin:16px;border-radius:6px}i{width:56%;background:#0e9488}</style>" +
            string.Concat(Enumerable.Repeat("<section><b></b><i></i></section>", 36));
        var effects = "<style>body{margin:0;background:linear-gradient(110deg,#123456,#77aacc)}div{position:absolute;left:12%;top:14%;width:65%;height:54%;background:linear-gradient(45deg,#ffa735,#b12566);filter:blur(2px) saturate(125%)}</style><div></div>";
        Console.WriteLine("sweep,scene,width,height,scale,passes,iteration,cpu_ms,gpu_ms");
        var sizes = new[] { (1280, 720, 1), (1920, 1080, 1), (1440, 900, 2) };
        // Sweep zero warms the runtime. Reverse the second measured sweep to expose order effects.
        for (var run = 0; run <= 2; run++)
        {
            foreach (var (width, height, scale) in run == 2 ? sizes.Reverse() : sizes.AsEnumerable())
            {
                using var device = new VelloDevice(new ImageExtent(width * scale, height * scale));
                foreach (var (name, html) in new[] { ("article", article), ("cards", cards), ("effects", effects) })
                {
                    await using var page = new PageSession(new ManualPageClock(), new RenderOptions(new ViewportSize(width, height)));
                    await page.SetDeviceScaleAsync(scale, cancellationToken);
                    using var output = page.CreateOutput(new FrameBenchmark(device, name, run), static (_, _) => ValueTask.FromResult(true));
                    var load = await page.NavigateAsync("data:text/html," + Uri.EscapeDataString(html), cancellationToken);
                    if (!load.IsOk)
                    {
                        throw new InvalidOperationException(name);
                    }

                    await page.WhenLoadedAsync(cancellationToken);
                    using var result = await output.AcquireAsync(cancellationToken);
                }
            }
        }
    }

    public async ValueTask<IFrameLease<BitmapView>> SubmitAsync(RenderPlan plan, IFrameLease<BitmapView>? previous, CancellationToken cancellationToken)
    {
        // Both devices replay the same frozen plan. No previous lease means no damage reuse.
        var samples = new (double Cpu, double Gpu)[40];
        for (var i = -6; i < samples.Length; i++)
        {
            var cpuFirst = i % 2 == 0;
            var first = cpuFirst ? await Time(_cpu, plan, cancellationToken) : await Time(gpu, plan, cancellationToken);
            var second = cpuFirst ? await Time(gpu, plan, cancellationToken) : await Time(_cpu, plan, cancellationToken);
            if (i >= 0)
            {
                samples[i] = cpuFirst ? (first, second) : (second, first);
            }
        }

        using var frame = await gpu.SubmitAsync(plan, null, cancellationToken);
        using var pixels = await frame.ExportAsync(cancellationToken);
        using var cpu = await _cpu.SubmitAsync(plan, null, cancellationToken);
        var expected = cpu.View.Rgba.Span;
        long error = 0;
        var changed = 0;
        for (var i = 0; i < expected.Length; i++)
        {
            error += Math.Abs(expected[i] - pixels.Rgba[i]);
            if (expected[i] != 255)
            {
                changed++;
            }
        }

        var prefix = $"{sweep},{scene},{plan.Extent.Width},{plan.Extent.Height},{plan.Scale},{plan.Passes.Count}";
        Console.Error.WriteLine($"{prefix}: nonwhite channels {changed}, mean absolute channel error {(double)error / expected.Length:F5}");
        if (changed == 0)
        {
            throw new InvalidOperationException("Empty reference frame.");
        }

        for (var i = 0; i < samples.Length; i++)
        {
            Console.WriteLine($"{prefix},{i},{samples[i].Cpu:F6},{samples[i].Gpu:F6}");
        }

        return cpu.Retain();
    }

    private static async ValueTask<double> Time<T>(IRenderDevice<T> device, RenderPlan plan, CancellationToken cancellationToken)
    {
        var start = Stopwatch.GetTimestamp();
        var frame = await device.SubmitAsync(plan, null, cancellationToken);
        frame.Dispose();

        return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }
}
