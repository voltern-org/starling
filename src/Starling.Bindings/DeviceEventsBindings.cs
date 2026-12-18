// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal sealed class DeviceOrientationEvent(string type, EventInit init) : Event(type, init)
{
    public bool Absolute { get; init; }
    public double? Alpha { get; init; }
    public double? Beta { get; init; }
    public double? Gamma { get; init; }
}

internal sealed record DeviceMotionEventAcceleration(double? X, double? Y, double? Z);
internal sealed record DeviceMotionEventRotationRate(double? Alpha, double? Beta, double? Gamma);

internal sealed class DeviceMotionEvent(string type, EventInit init) : Event(type, init)
{
    public DeviceMotionEventAcceleration? Acceleration { get; init; }
    public DeviceMotionEventAcceleration? AccelerationIncludingGravity { get; init; }
    public double Interval { get; init; }
    public DeviceMotionEventRotationRate? RotationRate { get; init; }
}

internal static partial class DeviceEventsBindings
{
    private static partial Func<DeviceOrientationEvent> ConstructDeviceOrientationEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = EventsBindings.Arguments(realm, args, "DeviceOrientationEvent", "DeviceOrientationEventInit");
        var flags = init.EventInit();
        var absolute = init.Boolean("absolute");
        var alpha = init.NullableDouble("alpha");
        var beta = init.NullableDouble("beta");
        var gamma = init.NullableDouble("gamma");
        return () => new DeviceOrientationEvent(type, flags) { Absolute = absolute, Alpha = alpha, Beta = beta, Gamma = gamma };
    }

    private static partial Func<DeviceMotionEvent> ConstructDeviceMotionEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = EventsBindings.Arguments(realm, args, "DeviceMotionEvent", "DeviceMotionEventInit");
        var flags = init.EventInit();
        var acceleration = Acceleration(init.Get("acceleration"));
        var gravity = Acceleration(init.Get("accelerationIncludingGravity"));
        var interval = init.Double("interval");
        DeviceMotionEventRotationRate? rotation = null;
        if (init.Get("rotationRate") is { IsUndefined: false } value)
        {
            var rate = new EventsBindings.InitReader(realm, value, "DeviceMotionEventRotationRateInit");
            rotation = new(rate.NullableDouble("alpha"), rate.NullableDouble("beta"), rate.NullableDouble("gamma"));
        }

        return () => new DeviceMotionEvent(type, flags)
        {
            Acceleration = acceleration,
            AccelerationIncludingGravity = gravity,
            Interval = interval,
            RotationRate = rotation,
        };

        DeviceMotionEventAcceleration? Acceleration(JsValue member)
        {
            if (member.IsUndefined)
            {
                return null;
            }

            var axes = new EventsBindings.InitReader(realm, member, "DeviceMotionEventAccelerationInit");
            return new(axes.NullableDouble("x"), axes.NullableDouble("y"), axes.NullableDouble("z"));
        }
    }
}
