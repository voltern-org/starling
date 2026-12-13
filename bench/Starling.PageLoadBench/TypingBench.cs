// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using System.Text;
using Starling.Engine;

namespace Starling.PageLoadBench;

/// <summary>
/// Types into a text control through a <see cref="PageSession"/>, rendering a frame after each key as a
/// browser would, and prints the mean time and allocation per key. Cases: <c>textarea</c> types into the
/// middle of a 10,000-line textarea; <c>form</c> types into a text input on a small form.
/// </summary>
internal static class TypingBench
{
    private const int Warmup = 20;
    private const int Keys = 100;

    public static async Task RunAsync(string dir)
    {
        await MeasureAsync(dir, "textarea", TextareaPage(), "#t").ConfigureAwait(false);
        await MeasureAsync(dir, "form", FormPage(), "#name").ConfigureAwait(false);
    }

    private static string TextareaPage()
    {
        var value = new StringBuilder();
        for (var i = 0; i < 10_000; i++)
        {
            value.Append("line ").Append(i).Append(" of the textarea with some words to wrap\n");
        }

        return "<!doctype html><body><h1>Notes</h1><textarea id=t cols=60 rows=20>" + value
            + "</textarea><p>Footer</p><script>var t = document.getElementById('t'); t.focus(); t.setSelectionRange(220000, 220000);</script>";
    }

    private static string FormPage()
        => """
            <!doctype html><body><h1>Sign up</h1>
            <form>
            <p><label>Name <input id=name></label></p>
            <p><label>Email <input type=email></label></p>
            <p><label>Password <input type=password></label></p>
            <p><label>About <textarea rows=4>Line one
            Line two</textarea></label></p>
            <p><button>Send</button></p>
            </form>
            <script>document.getElementById('name').focus();</script>
            """;

    private static async Task MeasureAsync(string dir, string name, string html, string selector)
    {
        var path = Path.Combine(dir, name + ".html");
        await File.WriteAllTextAsync(path, html).ConfigureAwait(false);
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
        await session.FocusAsync(selector).ConfigureAwait(false);
        (await session.BitmapOutput.AcquireAsync(CancellationToken.None).ConfigureAwait(false)).Dispose();
        await TimeAsync(session, name, "type", () => session.TypeTextAsync("x"), render: true).ConfigureAwait(false);
        await TimeAsync(session, name, "type", () => session.TypeTextAsync("x"), render: false).ConfigureAwait(false);
        await TimeAsync(session, name, "caret", () => session.PressKeyAsync("ArrowLeft"), render: true).ConfigureAwait(false);
        await TimeAsync(session, name, "caret", () => session.PressKeyAsync("ArrowLeft"), render: false).ConfigureAwait(false);
        await TimeAsync(session, name, "frame only", () => Task.CompletedTask, render: true).ConfigureAwait(false);
    }

    private static async Task TimeAsync(PageSession session, string name, string action, Func<Task> key, bool render)
    {
        for (var i = 0; i < Warmup; i++)
        {
            await key().ConfigureAwait(false);
            if (render)
            {
                (await session.BitmapOutput.AcquireAsync(CancellationToken.None).ConfigureAwait(false)).Dispose();
            }
        }

        GC.Collect();
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < Keys; i++)
        {
            await key().ConfigureAwait(false);
            if (render)
            {
                (await session.BitmapOutput.AcquireAsync(CancellationToken.None).ConfigureAwait(false)).Dispose();
            }
        }

        var ms = sw.Elapsed.TotalMilliseconds / Keys;
        var bytes = (GC.GetTotalAllocatedBytes(precise: true) - allocated) / Keys;
        Console.WriteLine($"{name} {action}: {ms:F2} ms and {bytes / 1024d / 1024d:F2} MB per key, {(render ? "with" : "without")} a frame");
    }
}
