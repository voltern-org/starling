// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;

namespace Starling.Js.Hosting;

/// <summary>HTML "user activation data model": the activation state of one Window. <paramref name="nowMs"/>
/// is the current high resolution time of the window, in milliseconds.</summary>
public sealed class UserActivation(Func<double> nowMs)
{
    /// <summary>The transient activation duration. HTML leaves it to the user agent and
    /// expects at most a few seconds.</summary>
    public const double TransientActivationDurationMs = 5000;

    // HTML "last activation timestamp": positive infinity until the first activation.
    private double _lastActivation = double.PositiveInfinity;

    /// <summary>Sticky activation: the window has been activated at least once.</summary>
    public bool HasBeenActive => _lastActivation != double.PositiveInfinity;

    /// <summary>HTML "consume user activation": retain sticky activation, including the never-active state.</summary>
    public void Consume()
    {
        if (HasBeenActive)
        {
            _lastActivation = double.NegativeInfinity;
        }
    }

    /// <summary>Transient activation: the last activation is less than
    /// <see cref="TransientActivationDurationMs"/> old.</summary>
    public bool IsActive
    {
        get
        {
            double now = nowMs();
            return now >= _lastActivation && now < _lastActivation + TransientActivationDurationMs;
        }
    }

    /// <summary>HTML "activation notification", which runs before an activation
    /// triggering input event is dispatched. Returns false for any other event.</summary>
    public bool Notify(Event inputEvent)
    {
        ArgumentNullException.ThrowIfNull(inputEvent);
        bool triggering = inputEvent switch
        {
            KeyboardEvent { Type: "keydown" } key => key.Key != "Escape",
            // A host can activate an outline row directly, without a preceding key or pointer event.
            PointerEvent { Type: "click", IsTrusted: true, PointerId: PointerEvent.NonPointerId } => true,
            PointerEvent { Type: "pointerdown", PointerType: "mouse" } => true,
            PointerEvent { Type: "pointerup" } pointer => pointer.PointerType != "mouse",
            { Type: "mousedown" or "touchend" } => true,
            _ => false,
        };
        if (triggering)
        {
            _lastActivation = nowMs();
        }

        return triggering;
    }
}
