// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom.Events;

/// <summary>PointerEvent — [Pointer Events §4.1](https://w3c.github.io/pointerevents/#pointerevent-interface).</summary>
public class PointerEvent : MouseEvent
{
    /// <summary>The <c>pointerId</c> of the mouse.</summary>
    public const int MousePointerId = 1;

    /// <summary>The <c>pointerId</c> of a click that no pointing device caused.</summary>
    public const int NonPointerId = -1;

    public PointerEvent(string type, EventInit init = default) : base(type, init) { }

    public int PointerId { get; init; }

    public double Width { get; init; } = 1;
    public double Height { get; init; } = 1;
    public float Pressure { get; init; }
    public float TangentialPressure { get; init; }
    public PointerOrientation Orientation { get; init; } = PointerOrientation.Default;
    public int TiltX => Orientation.TiltX;
    public int TiltY => Orientation.TiltY;
    public double AltitudeAngle => Orientation.AltitudeAngle;
    public double AzimuthAngle => Orientation.AzimuthAngle;
    public int Twist { get; init; }
    public string PointerType { get; init; } = string.Empty;
    public bool IsPrimary { get; init; }
    public int PersistentDeviceId { get; init; }

    public IReadOnlyList<PointerEvent> CoalescedEvents { get; init; } = [];
    public IReadOnlyList<PointerEvent> PredictedEvents { get; init; } = [];

    public IReadOnlyList<PointerEvent> GetCoalescedEvents() => CoalescedEvents;

    public IReadOnlyList<PointerEvent> GetPredictedEvents() => PredictedEvents;
}

/// <summary>The pen orientation of a pointer event in both forms that
/// [Pointer Events §4.1.4](https://w3c.github.io/pointerevents/#converting-between-tiltx-tilty-and-altitudeangle-azimuthangle)
/// relates: tilt in integer degrees and spherical angles in radians.</summary>
public readonly record struct PointerOrientation(int TiltX, int TiltY, double AltitudeAngle, double AzimuthAngle)
{
    /// <summary>A pointer that reports no orientation: perpendicular to the surface.</summary>
    public static PointerOrientation Default => new(0, 0, Math.PI / 2, 0);

    /// <summary>Completes the orientation from whichever form an init dictionary
    /// supplied. Tilt wins when both forms are present; a missing member of the
    /// chosen form takes its default.</summary>
    public static PointerOrientation From(int? tiltX, int? tiltY, double? altitudeAngle, double? azimuthAngle)
    {
        if (tiltX is not null || tiltY is not null)
        {
            var (altitude, azimuth) = ToSpherical(tiltX ?? 0, tiltY ?? 0);
            return new(tiltX ?? 0, tiltY ?? 0, altitudeAngle ?? altitude, azimuthAngle ?? azimuth);
        }

        if (altitudeAngle is not null || azimuthAngle is not null)
        {
            var altitude = altitudeAngle ?? Math.PI / 2;
            var azimuth = azimuthAngle ?? 0;
            var (x, y) = ToTilt(altitude, azimuth);
            return new(x, y, altitude, azimuth);
        }

        return Default;
    }

    private static (double Altitude, double Azimuth) ToSpherical(int tiltX, int tiltY)
    {
        var tiltXRad = tiltX * Math.PI / 180;
        var tiltYRad = tiltY * Math.PI / 180;
        double azimuth = 0;
        if (tiltX == 0)
        {
            azimuth = tiltY > 0 ? Math.PI / 2 : tiltY < 0 ? 3 * Math.PI / 2 : 0;
        }
        else if (tiltY == 0)
        {
            azimuth = tiltX < 0 ? Math.PI : 0;
        }
        else if (Math.Abs(tiltX) != 90 && Math.Abs(tiltY) != 90)
        {
            azimuth = Math.Atan2(Math.Tan(tiltYRad), Math.Tan(tiltXRad));
            if (azimuth < 0)
            {
                azimuth += 2 * Math.PI;
            }
        }

        double altitude;
        if (Math.Abs(tiltX) == 90 || Math.Abs(tiltY) == 90)
        {
            altitude = 0;
        }
        else if (tiltX == 0)
        {
            altitude = Math.PI / 2 - Math.Abs(tiltYRad);
        }
        else if (tiltY == 0)
        {
            altitude = Math.PI / 2 - Math.Abs(tiltXRad);
        }
        else
        {
            altitude = Math.Atan(1 / Math.Sqrt(Math.Pow(Math.Tan(tiltXRad), 2) + Math.Pow(Math.Tan(tiltYRad), 2)));
        }

        return (altitude, azimuth);
    }

    private static (int TiltX, int TiltY) ToTilt(double altitude, double azimuth)
    {
        double tiltXRad = 0;
        double tiltYRad = 0;
        if (altitude == 0)
        {
            const double Half = Math.PI / 2;
            (tiltXRad, tiltYRad) = azimuth switch
            {
                0 or 2 * Math.PI => (Half, 0),
                Half => (0, Half),
                Math.PI => (-Half, 0),
                3 * Half => (0, -Half),
                > 0 and < Half => (Half, Half),
                > Half and < Math.PI => (-Half, Half),
                > Math.PI and < 3 * Half => (-Half, -Half),
                > 3 * Half and < 2 * Math.PI => (Half, -Half),
                _ => (0, 0),
            };
        }
        else
        {
            var tanAltitude = Math.Tan(altitude);
            tiltXRad = Math.Atan(Math.Cos(azimuth) / tanAltitude);
            tiltYRad = Math.Atan(Math.Sin(azimuth) / tanAltitude);
        }

        // JS Math.round rounds halves up.
        return ((int)Math.Floor(tiltXRad * 180 / Math.PI + 0.5), (int)Math.Floor(tiltYRad * 180 / Math.PI + 0.5));
    }
}

/// <summary>[Touch Events] <c>TouchType</c>.</summary>
public enum TouchType
{
    Direct,
    Stylus,
}

/// <summary>Touch — [Touch Events §4](https://w3c.github.io/touch-events/#touch-interface).</summary>
public sealed class Touch
{
    public Touch(int identifier, EventTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        Identifier = identifier;
        Target = target;
        OriginalTarget = target;
    }

    public int Identifier { get; }

    /// <summary>The target as seen from the tree of the listener running now. Outside a dispatch, the target
    /// the last dispatch left, retargeted out of every shadow tree it crossed.</summary>
    public EventTarget Target { get; internal set; }

    /// <summary>The target the touch was created with, which dispatch retargets from.</summary>
    internal EventTarget OriginalTarget { get; }
    public double ScreenX { get; init; }
    public double ScreenY { get; init; }
    public double ClientX { get; init; }
    public double ClientY { get; init; }
    public double PageX { get; init; }
    public double PageY { get; init; }
    public float RadiusX { get; init; }
    public float RadiusY { get; init; }
    public float RotationAngle { get; init; }
    public float Force { get; init; }
    public float AltitudeAngle { get; init; }
    public float AzimuthAngle { get; init; }
    public TouchType TouchType { get; init; }
}

/// <summary>TouchList — an immutable list of <see cref="Touch"/> objects.</summary>
public sealed class TouchList(IReadOnlyList<Touch> touches)
{
    public int Length => touches.Count;

    /// <summary>The touch at the <c>unsigned long</c> <paramref name="index"/>, or null
    /// past the end. The int holds all 32 bits, so a negative value is past the end.</summary>
    public Touch? Item(int index) => (uint)index < (uint)touches.Count ? touches[index] : null;

    internal IReadOnlyList<Touch> Items => touches;
}

/// <summary>TouchEvent — [Touch Events §5](https://w3c.github.io/touch-events/#touchevent-interface).</summary>
public class TouchEvent : UiEvent
{
    public TouchEvent(string type, EventInit init = default) : base(type, init) { }

    public TouchList Touches { get; init; } = new([]);
    public TouchList TargetTouches { get; init; } = new([]);
    public TouchList ChangedTouches { get; init; } = new([]);

    /// <summary>[Touch Events] the touch target list: every touch in the three lists, once each.</summary>
    internal override IReadOnlyList<Touch> TouchTargets
        => [.. Touches.Items.Concat(TargetTouches.Items).Concat(ChangedTouches.Items).Distinct()];

    public EventModifiers Modifiers { get; init; }
    public bool AltKey => (Modifiers & EventModifiers.Alt) != 0;
    public bool MetaKey => (Modifiers & EventModifiers.Meta) != 0;
    public bool CtrlKey => (Modifiers & EventModifiers.Control) != 0;
    public bool ShiftKey => (Modifiers & EventModifiers.Shift) != 0;

    public bool GetModifierState(string keyArg) => EventModifierKeys.IsActive(Modifiers, keyArg);
}
