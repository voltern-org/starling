// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom.Svg;

/// <summary>
/// What an <see cref="SvgLength"/>, <see cref="SvgNumber"/> or <see cref="SvgAngle"/>
/// reflects: an attribute of an element, or one item of a reflected list.
/// A value with no owner is detached.
/// </summary>
public abstract class SvgValueOwner
{
    protected SvgValueOwner(SvgElement element) => Element = element;

    public SvgElement Element { get; }

    /// <summary>Writes the value of the reflected attribute after an owned
    /// value changed.</summary>
    public abstract void Reserialize();
}

/// <summary>
/// <see href="https://svgwg.org/svg2-draft/types.html#InterfaceSVGLength">SVG 2 §4.5.2</see>
/// <c>SVGLength</c>.
/// </summary>
public sealed class SvgLength
{
    private SvgLengthValue _value;
    private SvgValueOwner? _owner;
    private SvgLengthDirection _direction;
    private bool _readOnly;

    /// <summary>A detached length whose value is the unitless number 0.</summary>
    public SvgLength() => _value = SvgLengthValue.Zero;

    internal SvgLength(SvgLengthValue value, SvgValueOwner owner, SvgLengthDirection direction, bool readOnly)
    {
        _value = value;
        Attach(owner, direction, readOnly);
    }

    internal SvgLengthValue Current
    {
        get => _value;
        set => _value = value;
    }

    internal bool IsDetached => _owner is null;

    internal void Attach(SvgValueOwner owner, SvgLengthDirection direction, bool readOnly)
    {
        _owner = owner;
        _direction = direction;
        _readOnly = readOnly;
    }

    internal void Detach()
    {
        _owner = null;
        _direction = SvgLengthDirection.Unspecified;
        _readOnly = false;
    }

    public ushort UnitType => (ushort)_value.Unit;

    /// <summary>The value in user units.</summary>
    /// <exception cref="DomException">NotSupportedError: the value is a percentage
    /// or a font-relative length and Starling cannot resolve its basis without layout.</exception>
    public float Value
    {
        get => (float)ToUserUnits(_value);
        set
        {
            ThrowIfReadOnly();
            _value = new SvgLengthValue(value, SvgLengthUnit.Number);
            _owner?.Reserialize();
        }
    }

    public float ValueInSpecifiedUnits
    {
        get => _value.Number;
        set
        {
            ThrowIfReadOnly();
            _value = _value with { Number = value };
            _owner?.Reserialize();
        }
    }

    public string ValueAsString
    {
        get => _value.Serialize();
        set
        {
            ThrowIfReadOnly();
            if (!SvgValueParser.TryParseLength(value, out var parsed))
            {
                throw DomException.Create("SyntaxError", $"'{value}' is not a number, length or percentage.");
            }

            _value = parsed;
            _owner?.Reserialize();
        }
    }

    public void NewValueSpecifiedUnits(int unitType, float valueInSpecifiedUnits)
    {
        ThrowIfReadOnly();
        var unit = RequireUnit(unitType);
        _value = new SvgLengthValue(valueInSpecifiedUnits, unit);
        _owner?.Reserialize();
    }

    public void ConvertToSpecifiedUnits(int unitType)
    {
        ThrowIfReadOnly();
        var unit = RequireUnit(unitType);
        double absolute = ToUserUnits(_value);
        double factor = unit == SvgLengthUnit.Number ? 1 : UserUnitsPer(unit);
        _value = new SvgLengthValue((float)(absolute / factor), unit);
        _owner?.Reserialize();
    }

    internal SvgLength Copy() => new() { _value = _value };

    private static SvgLengthUnit RequireUnit(int unitType) =>
        unitType is >= (int)SvgLengthUnit.Number and <= (int)SvgLengthUnit.Pc
            ? (SvgLengthUnit)unitType
            : throw DomException.Create("NotSupportedError", $"{unitType} is not a length unit type.");

    private void ThrowIfReadOnly()
    {
        if (_readOnly)
        {
            throw DomException.Create("NoModificationAllowedError", "The length is read only.");
        }
    }

    private double ToUserUnits(SvgLengthValue value) =>
        value.Unit == SvgLengthUnit.Number ? value.Number : value.Number * UserUnitsPer(value.Unit);

    private double UserUnitsPer(SvgLengthUnit unit)
    {
        if (SvgLengthValue.AbsoluteScale(unit) is { } scale)
        {
            return scale;
        }

        // SVG 2 §4.5.2: with no associated element, percentages resolve against
        // 100 and font sizes against the initial font-size, medium (16px).
        // CSS Values §6.1.1 lets ex be 0.5em when the x-height is unknown.
        if (_owner is null)
        {
            return unit switch
            {
                SvgLengthUnit.Percentage => 1,
                SvgLengthUnit.Ems => 16,
                _ => 8,
            };
        }

        var element = _owner.Element;
        var context = element.OwnerDocument?.SvgLengthContext?.Invoke(element);
        if (unit is SvgLengthUnit.Ems or SvgLengthUnit.Exs && context is { } font)
        {
            return unit == SvgLengthUnit.Ems ? font.FontSize : font.FontSize / 2;
        }

        var size = context is { } layout ? (layout.Width, layout.Height) : SvgViewport.Size(element);
        if (unit == SvgLengthUnit.Percentage && size is { } viewport)
        {
            return _direction switch
            {
                SvgLengthDirection.Horizontal => viewport.Width,
                SvgLengthDirection.Vertical => viewport.Height,
                _ => Math.Sqrt((viewport.Width * viewport.Width) + (viewport.Height * viewport.Height)) / Math.Sqrt(2),
            } / 100;
        }

        throw DomException.Create("NotSupportedError",
            unit == SvgLengthUnit.Percentage
                ? "The SVG viewport size of the element depends on layout."
                : "Font-relative lengths of an element need its computed font size.");
    }
}
