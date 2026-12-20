// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Starling.Common;
using Starling.Common.Diagnostics;
using Starling.Dom.Events;
using Starling.Engine;

namespace Starling.Samples;

/// <summary>Page-view input in viewport CSS pixels.</summary>
internal abstract record BrowserInput
{
    public sealed record Press(double X, double Y, EventModifiers Modifiers) : BrowserInput;
    public sealed record Release(double X, double Y, EventModifiers Modifiers) : BrowserInput;
    public sealed record Cancel : BrowserInput;
    public sealed record Move(double X, double Y) : BrowserInput;
    public sealed record Scroll(double X, double Y, double DeltaX, double DeltaY) : BrowserInput;
    public sealed record Key(string Value, bool Shift, bool Ctrl, bool Alt) : BrowserInput;
}

/// <summary>Accepts input on the UI thread and returns to it to publish each result.</summary>
internal sealed class BrowserInputQueue(PageSession session, Func<PageState, Task> publish, Action<string> failed, CancellationToken lifetime)
{
    private readonly List<BrowserInput> _pending = [];
    public Task Drained { get; private set; } = Task.CompletedTask;

    public void Send(BrowserInput input)
    {
        if (lifetime.IsCancellationRequested)
        {
            return;
        }

        // A press, release or key separates two runs of motion.
        switch (input, _pending.Count > 0 ? _pending[^1] : null)
        {
            case (BrowserInput.Move, BrowserInput.Move):
                _pending[^1] = input;
                break;
            case (BrowserInput.Scroll next, BrowserInput.Scroll previous):
                _pending[^1] = previous with { DeltaX = previous.DeltaX + next.DeltaX, DeltaY = previous.DeltaY + next.DeltaY };
                break;
            default:
                _pending.Add(input);
                break;
        }
        if (Drained.IsCompleted)
        {
            Drained = PumpAsync();
        }
    }

    private async Task PumpAsync()
    {
        while (_pending.Count > 0 && !lifetime.IsCancellationRequested)
        {
            var input = _pending[0];
            _pending.RemoveAt(0);
            try
            {
                var result = await Task.Run(() => DispatchAsync(input), lifetime);
                if (result.IsErr)
                {
                    failed(result.Error.Message);
                }
                else if (!lifetime.IsCancellationRequested)
                {
                    await publish(result.Value);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed(ex.Message);
            }
        }
    }

    private async Task<Result<PageState, RenderError>> DispatchAsync(BrowserInput input)
    {
        using var span = StarlingTelemetry.Span("input", input is BrowserInput.Release ? "release" : "dispatch");
        if (input is BrowserInput.Release(var x, var y, var mods))
        {
            return await session.MouseUpAsync(x, y, MouseButton.Primary, mods.HasFlag(EventModifiers.Shift),
                mods.HasFlag(EventModifiers.Control), mods.HasFlag(EventModifiers.Alt), mods.HasFlag(EventModifiers.Meta), lifetime);
        }

        var state = input switch
        {
            BrowserInput.Press(var px, var py, var held) => session.MouseDownAsync(px, py, MouseButton.Primary,
                held.HasFlag(EventModifiers.Shift), held.HasFlag(EventModifiers.Control), held.HasFlag(EventModifiers.Alt), held.HasFlag(EventModifiers.Meta), lifetime),
            BrowserInput.Cancel => session.CancelPointerAsync(lifetime),
            BrowserInput.Move m => session.MoveAsync(m.X, m.Y, lifetime),
            BrowserInput.Scroll w => session.ScrollAsync(w.X, w.Y, w.DeltaX, w.DeltaY, lifetime),
            BrowserInput.Key k => session.PressKeyAsync(k.Value, k.Shift, k.Ctrl, k.Alt, ct: lifetime),
            _ => throw new UnreachableException(),
        };
        return Result<PageState, RenderError>.Ok(await state);
    }
}
