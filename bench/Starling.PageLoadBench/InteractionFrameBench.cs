// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using System.Text;
using Starling.Engine;

namespace Starling.PageLoadBench;

/// <summary>
/// Moves the hover and clicks on a list page of 1,000 and 10,000 items through a <see cref="PageSession"/>,
/// rendering a frame after each input as a browser would, and prints the mean time and allocation per input.
/// A click on an item toggles a class on it; a click on the fixed button toggles a class on <c>body</c>.
/// <c>frame only</c> renders without input, which is the share of each input spent painting.
/// </summary>
internal static class InteractionFrameBench
{
    private const int Warmup = 40;
    private static int s_inputs = 40;

    /// <summary>Runs every action at both sizes, or only <paramref name="only"/> at <paramref name="size"/>
    /// for <paramref name="inputs"/> inputs, which suits a profiler.</summary>
    public static async Task RunAsync(string dir, int? size = null, string? only = null, int inputs = 40)
    {
        s_inputs = inputs;
        foreach (var items in size is { } one ? [one] : (int[])[1_000, 10_000])
        {
            await MeasureAsync(dir, items, only).ConfigureAwait(false);
        }
    }

    private static string Page(int items)
    {
        var html = new StringBuilder("""
            <!doctype html><style>
            body { margin: 0; font: 16px/20px sans-serif } body.dark { background-color: #222 }
            ul { margin: 0; padding: 0 } li { display: block; height: 20px; color: rgb(1, 2, 3) }
            li:hover { background-color: #eef; color: blue } li.on { font-weight: bold } li.on > span { color: red }
            #b { position: fixed; top: 0; right: 0; width: 80px; height: 30px }
            </style><body><button id=b>dark</button><ul>
            """);
        for (var i = 0; i < items; i++)
        {
            html.Append("<li>item ").Append(i).Append(" <span>detail</span></li>");
        }

        return html.Append("""
            </ul><script>
            document.querySelector('ul').addEventListener('click', e => e.target.closest('li').classList.toggle('on'));
            document.getElementById('b').addEventListener('click', () => document.body.classList.toggle('dark'));
            </script>
            """).ToString();
    }

    private static async Task MeasureAsync(string dir, int items, string? only)
    {
        var name = $"{items} items";
        var path = Path.Combine(dir, $"interaction-{items}.html");
        await File.WriteAllTextAsync(path, Page(items)).ConfigureAwait(false);
        // A manual clock: the session runs the page only in its calls, so each measured call holds all of its work and
        // no real waiting.
        await using var session = new PageSession(new ManualPageClock(), new RenderOptions(new ViewportSize(1024, 768)));
        var result = await session.NavigateAsync(new Uri(path).AbsoluteUri).ConfigureAwait(false);
        if (!result.IsOk)
        {
            Console.WriteLine($"{name}: {result.Error.Message}");
            return;
        }

        await session.WhenLoadedAsync().ConfigureAwait(false);
        (await session.BitmapOutput.AcquireAsync(CancellationToken.None).ConfigureAwait(false)).Dispose();
        var flip = false;
        (string Name, Func<Task> Input)[] actions =
        [
            ("hover", () =>
            {
                flip = !flip;
                return session.MoveAsync(5, flip ? 50 : 90);
            }),
            ("item class", () => session.ClickAsync(5, 130)),
            ("body class", () => session.ClickAsync(1000, 10)),
            ("frame only", () => Task.CompletedTask),
        ];
        foreach (var (action, input) in actions)
        {
            if (only is null || only.Split(',').Contains(action))
            {
                await TimeAsync(session, name, action, input).ConfigureAwait(false);
            }
        }
    }

    private static async Task TimeAsync(PageSession session, string name, string action, Func<Task> input)
    {
        for (var i = 0; i < Warmup; i++)
        {
            await input().ConfigureAwait(false);
            (await session.BitmapOutput.AcquireAsync(CancellationToken.None).ConfigureAwait(false)).Dispose();
        }

        GC.Collect();
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < s_inputs; i++)
        {
            await input().ConfigureAwait(false);
            (await session.BitmapOutput.AcquireAsync(CancellationToken.None).ConfigureAwait(false)).Dispose();
        }

        var ms = sw.Elapsed.TotalMilliseconds / s_inputs;
        var bytes = (GC.GetTotalAllocatedBytes(precise: true) - allocated) / s_inputs;
        Console.WriteLine($"{name} {action}: {ms:F2} ms and {bytes / 1024d / 1024d:F2} MB per input, with a frame");
    }
}
