// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom.Svg;

/// <summary>
/// A content attribute that an SVG DOM object reflects: SVG 2 §4.3.4 and
/// §4.3.5. The owner synchronizes its value when the attribute changes,
/// unless the change is the text the owner wrote itself.
/// </summary>
public abstract class SvgReflectedAttribute : SvgValueOwner
{
    private string? _synchronizedText;

    protected SvgReflectedAttribute(SvgElement element, string name) : base(element)
    {
        Name = name;
    }

    /// <summary>The local name of the attribute, in no namespace.</summary>
    public string Name { get; }

    /// <summary>Reads the attribute and starts following its changes. Call
    /// once, when the owner has its initial state.</summary>
    protected void Observe()
    {
        _synchronizedText = Element.GetAttributeNS(null, Name);
        Synchronize(_synchronizedText);
        Element.ObserveAttribute(Name, OnAttributeChanged);
    }

    /// <summary>Updates the owner from the attribute text, which is null when
    /// the attribute is absent.</summary>
    protected abstract void Synchronize(string? text);

    /// <summary>Sets the attribute to <paramref name="text"/> without
    /// synchronizing this owner from it.</summary>
    protected void Write(string text)
    {
        _synchronizedText = text;
        Element.SetAttributeNS(null, Name, text);
    }

    private void OnAttributeChanged()
    {
        var text = Element.GetAttributeNS(null, Name);
        if (text == _synchronizedText)
        {
            return;
        }

        _synchronizedText = text;
        Synchronize(text);
    }
}

/// <summary>
/// <see href="https://svgwg.org/svg2-draft/types.html#InterfaceSVGAnimatedLength">SVG 2 §4.6.5</see>
/// <c>SVGAnimatedLength</c>. Starling runs no SMIL, so <see cref="AnimVal"/> is a read-only
/// object with the base value.
/// </summary>
public sealed class SvgAnimatedLength : SvgReflectedAttribute
{
    private readonly SvgLengthValue _initial;

    internal SvgAnimatedLength(SvgElement element, string name, SvgLengthDirection direction, SvgLengthValue initial)
        : base(element, name)
    {
        _initial = initial;
        BaseVal = new SvgLength(initial, this, direction, readOnly: false);
        AnimVal = new SvgLength(initial, this, direction, readOnly: true);
        Observe();
    }

    public SvgLength BaseVal { get; }

    public SvgLength AnimVal { get; }

    protected override void Synchronize(string? text) =>
        Reflect(SvgValueParser.TryParseLength(text, out var parsed) ? parsed : _initial);

    private void Reflect(SvgLengthValue value)
    {
        if (value.Number < 0 && Name is "width" or "height" or "r" or "rx" or "ry")
        {
            value = _initial;
        }

        BaseVal.Current = value;
        AnimVal.Current = value;
    }

    public override void Reserialize()
    {
        var value = BaseVal.Current;
        Reflect(value);
        Write(value.Serialize());
    }
}

/// <summary>
/// <see href="https://svgwg.org/svg2-draft/types.html#InterfaceSVGAnimatedNumber">SVG 2 §4.6.4</see>
/// <c>SVGAnimatedNumber</c> for an attribute that takes one number.
/// </summary>
public sealed class SvgAnimatedNumber
{
    private readonly SvgElement _element;
    private readonly string _name;
    private readonly float _initial;
    private readonly bool _percentage;

    // percentage: the attribute also takes a percentage, read as the number
    // divided by 100.
    internal SvgAnimatedNumber(SvgElement element, string name, float initial, bool percentage)
    {
        _element = element;
        _name = name;
        _initial = initial;
        _percentage = percentage;
    }

    public float BaseVal
    {
        get => AnimVal;
        set => _element.SetAttributeNS(null, _name, SvgValueParser.FormatNumber(value));
    }

    public float AnimVal
    {
        get
        {
            var text = _element.GetAttributeNS(null, _name);
            bool valid = _percentage
                ? SvgValueParser.TryParseNumberOrPercentage(text, out float value)
                : SvgValueParser.TryParseNumber(text, out value);
            return valid ? value : _initial;
        }
    }
}

/// <summary>
/// <see href="https://svgwg.org/svg2-draft/types.html#InterfaceSVGAnimatedInteger">SVG 2 §4.6.3</see>
/// <c>SVGAnimatedInteger</c> for an attribute that takes one integer.
/// </summary>
public sealed class SvgAnimatedInteger
{
    private readonly SvgElement _element;
    private readonly string _name;
    private readonly int _initial;

    internal SvgAnimatedInteger(SvgElement element, string name, int initial)
    {
        _element = element;
        _name = name;
        _initial = initial;
    }

    public int BaseVal
    {
        get => AnimVal;
        set => _element.SetAttributeNS(null, _name, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public int AnimVal =>
        SvgValueParser.TryParseNumber(_element.GetAttributeNS(null, _name), out float value) && value == MathF.Truncate(value)
            && value is >= int.MinValue and <= int.MaxValue
            ? (int)value
            : _initial;
}

/// <summary>
/// <see href="https://svgwg.org/svg2-draft/types.html#InterfaceSVGAnimatedBoolean">SVG 2 §4.6.1</see>
/// <c>SVGAnimatedBoolean</c>.
/// </summary>
public sealed class SvgAnimatedBoolean
{
    private readonly SvgElement _element;
    private readonly string _name;
    private readonly bool _initial;

    internal SvgAnimatedBoolean(SvgElement element, string name, bool initial)
    {
        _element = element;
        _name = name;
        _initial = initial;
    }

    public bool BaseVal
    {
        get => AnimVal;
        set => _element.SetAttributeNS(null, _name, value ? "true" : "false");
    }

    public bool AnimVal => _element.GetAttributeNS(null, _name) switch
    {
        "true" => true,
        "false" => false,
        _ => _initial,
    };
}

/// <summary>
/// <see href="https://svgwg.org/svg2-draft/types.html#InterfaceSVGAnimatedString">SVG 2 §4.6.7</see>
/// <c>SVGAnimatedString</c>. The <c>href</c> of SVGURIReference also reflects the
/// deprecated <c>xlink:href</c>.
/// </summary>
public sealed class SvgAnimatedString
{
    internal const string XLinkNamespace = "http://www.w3.org/1999/xlink";

    private readonly SvgElement _element;
    private readonly string _name;
    private readonly bool _xlink;

    internal SvgAnimatedString(SvgElement element, string name, bool xlink)
    {
        _element = element;
        _name = name;
        _xlink = xlink;
    }

    public string BaseVal
    {
        get => AnimVal;
        set
        {
            if (WritesXLink)
            {
                _element.SetAttributeNS(XLinkNamespace, "xlink:" + _name, value);
                return;
            }

            _element.SetAttributeNS(null, _name, value);
        }
    }

    /// <summary>The element whose attribute this value reflects.</summary>
    public Element Element => _element;

    /// <summary>The local name of the attribute a <see cref="BaseVal"/> write changes.</summary>
    public string AttributeLocalName => _name;

    /// <summary>The namespace of the attribute a <see cref="BaseVal"/> write
    /// changes: the XLink namespace for an <c>xlink:href</c> that is present
    /// without a plain <c>href</c>, else null.</summary>
    public string? AttributeNamespace => WritesXLink ? XLinkNamespace : null;

    private bool WritesXLink => _xlink && !_element.HasAttributeNS(null, _name) && _element.HasAttributeNS(XLinkNamespace, _name);

    public string AnimVal =>
        _element.GetAttributeNS(null, _name)
        ?? (_xlink ? _element.GetAttributeNS(XLinkNamespace, _name) : null)
        ?? "";
}

/// <summary>
/// <see href="https://svgwg.org/svg2-draft/types.html#InterfaceSVGAnimatedEnumeration">SVG 2 §4.6.2</see>
/// <c>SVGAnimatedEnumeration</c> for an attribute that takes one keyword.
/// </summary>
public sealed class SvgAnimatedEnumeration
{
    private readonly SvgElement _element;
    private readonly string _name;
    private readonly SvgKeywords _keywords;

    internal SvgAnimatedEnumeration(SvgElement element, string name, SvgKeywords keywords)
    {
        _element = element;
        _name = name;
        _keywords = keywords;
    }

    /// <summary>The keyword number of the attribute. Setting 0 or a number
    /// with no keyword throws <see cref="WebIdlTypeError"/>.</summary>
    public int BaseVal
    {
        get => AnimVal;
        set => _element.SetAttributeNS(null, _name, _keywords.Keyword(value));
    }

    public int AnimVal => _keywords.Value(_element.GetAttributeNS(null, _name));
}

/// <summary>The keywords of an enumerated SVG attribute. The value of the
/// keyword at index i is i + 1, as in the IDL constants.</summary>
internal class SvgKeywords(string[] keywords, int initial)
{
    public static readonly SvgKeywords Units = new(["userSpaceOnUse", "objectBoundingBox"], 1);
    public static readonly SvgKeywords UnitsObjectBoundingBox = new(["userSpaceOnUse", "objectBoundingBox"], 2);
    public static readonly SvgKeywords SpreadMethod = new(["pad", "reflect", "repeat"], 1);
    public static readonly SvgKeywords MarkerUnits = new(["userSpaceOnUse", "strokeWidth"], 2);
    public static readonly SvgKeywords LengthAdjust = new(["spacing", "spacingAndGlyphs"], 1);
    public static readonly SvgKeywords TextPathMethod = new(["align", "stretch"], 1);
    public static readonly SvgKeywords TextPathSpacing = new(["auto", "exact"], 2);

    /// <summary>The type of a marker's <c>orient</c>: <c>auto</c>, an angle,
    /// or <c>auto-start-reverse</c>.</summary>
    public static readonly SvgKeywords OrientType = new OrientKeywords();

    /// <summary>The number of <paramref name="text"/>, or the initial value's
    /// for an absent or invalid attribute.</summary>
    public virtual int Value(string? text)
    {
        int index = text is null ? -1 : Array.IndexOf(keywords, text);
        return index >= 0 ? index + 1 : initial;
    }

    public virtual string Keyword(int value) =>
        value >= 1 && value <= keywords.Length
            ? keywords[value - 1]
            : throw new WebIdlTypeError($"{value} does not number a keyword of this attribute.");

    private sealed class OrientKeywords() : SvgKeywords([], 2)
    {
        public override int Value(string? text) => SvgMarkerElement.ParseOrient(text).Type;

        public override string Keyword(int value) => SvgMarkerElement.OrientKeyword(value);
    }
}
