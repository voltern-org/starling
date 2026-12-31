// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom.Svg;

// The element interfaces of SVG 2 and CSS Masking. Each reflected attribute
// object is created on first access and kept, as [SameObject] requires. The
// initial values are those of the attribute or property definitions; "auto"
// sizes reflect as 0, except the svg element's width and height (100%).

/// <summary><c>SVGGraphicsElement</c> (SVG 2 §4.4.2).</summary>
public abstract class SvgGraphicsElement : SvgElement
{
    private SvgStringList? _requiredExtensions;
    private SvgStringList? _systemLanguage;

    private protected SvgGraphicsElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgStringList RequiredExtensions => _requiredExtensions ??= new SvgStringList(this, "requiredExtensions");

    public SvgStringList SystemLanguage => _systemLanguage ??= new SvgStringList(this, "systemLanguage");
}

public enum SvgGeometryQuery
{
    Unknown,
    LayoutBox,
    Graphics,
    Outline,
}

/// <summary><c>SVGGeometryElement</c> (SVG 2 §4.4.3).</summary>
public abstract class SvgGeometryElement : SvgGraphicsElement
{
    private SvgAnimatedNumber? _pathLength;

    private protected SvgGeometryElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedNumber PathLength => _pathLength ??= new SvgAnimatedNumber(this, "pathLength", 0, percentage: false);
}

/// <summary><c>SVGSVGElement</c> (SVG 2 §5.13.2).</summary>
public sealed class SvgSvgElement : SvgGraphicsElement
{
    private SvgAnimatedLength? _x;
    private SvgAnimatedLength? _y;
    private SvgAnimatedLength? _width;
    private SvgAnimatedLength? _height;
    private SvgAnimatedPreserveAspectRatio? _preserveAspectRatio;

    internal SvgSvgElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedLength X => _x ??= new(this, "x", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Y => _y ??= new(this, "y", SvgLengthDirection.Vertical, SvgLengthValue.Zero);

    public SvgAnimatedLength Width => _width ??= new(this, "width", SvgLengthDirection.Horizontal, SvgLengthValue.Percent(100));

    public SvgAnimatedLength Height => _height ??= new(this, "height", SvgLengthDirection.Vertical, SvgLengthValue.Percent(100));

    public SvgAnimatedPreserveAspectRatio PreserveAspectRatio => _preserveAspectRatio ??= new(this);

    public SvgNumber CreateSVGNumber() => new();

    public SvgLength CreateSVGLength() => new();

    public SvgAngle CreateSVGAngle() => new();

    /// <summary>The first descendant in tree order whose ID is
    /// <paramref name="elementId"/>, or null.</summary>
    public Element? GetElementById(string elementId)
    {
        ArgumentNullException.ThrowIfNull(elementId);
        if (elementId.Length == 0)
        {
            return null;
        }

        for (Node? node = FirstChild; node is not null; node = node.NextInSubtree(this))
        {
            if (node is Element element && element.GetAttributeNS(null, "id") == elementId)
            {
                return element;
            }
        }

        return null;
    }

    /// <summary>Deprecated; has no effect and returns 1 (SVG 2 §5.13.2).</summary>
    public int SuspendRedraw(int maxWaitMilliseconds) => 1;

    /// <summary>Deprecated; has no effect.</summary>
    public void UnsuspendRedraw(int suspendHandleID)
    {
    }

    /// <summary>Deprecated; has no effect.</summary>
    public void UnsuspendRedrawAll()
    {
    }

    /// <summary>Deprecated; has no effect.</summary>
    public void ForceRedraw()
    {
    }

    /// <summary>Removes all ranges from the selection of the element's document.</summary>
    public void DeselectAll() => OwnerDocument?.Selection.RemoveAllRanges();
}

/// <summary><c>SVGGElement</c>.</summary>
public sealed class SvgGElement : SvgGraphicsElement
{
    internal SvgGElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }
}

/// <summary><c>SVGDefsElement</c>.</summary>
public sealed class SvgDefsElement : SvgGraphicsElement
{
    internal SvgDefsElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }
}

/// <summary><c>SVGDescElement</c>.</summary>
public sealed class SvgDescElement : SvgElement
{
    internal SvgDescElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }
}

/// <summary><c>SVGMetadataElement</c>.</summary>
public sealed class SvgMetadataElement : SvgElement
{
    internal SvgMetadataElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }
}

/// <summary><c>SVGTitleElement</c>.</summary>
public sealed class SvgTitleElement : SvgElement
{
    internal SvgTitleElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }
}

/// <summary><c>SVGSymbolElement</c>.</summary>
public sealed class SvgSymbolElement : SvgGraphicsElement
{
    private SvgAnimatedPreserveAspectRatio? _preserveAspectRatio;

    internal SvgSymbolElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedPreserveAspectRatio PreserveAspectRatio => _preserveAspectRatio ??= new(this);
}

/// <summary><c>SVGUseElement</c>.</summary>
public sealed class SvgUseElement : SvgGraphicsElement
{
    private SvgAnimatedLength? _x;
    private SvgAnimatedLength? _y;
    private SvgAnimatedLength? _width;
    private SvgAnimatedLength? _height;
    private SvgAnimatedString? _href;

    internal SvgUseElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedLength X => _x ??= new(this, "x", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Y => _y ??= new(this, "y", SvgLengthDirection.Vertical, SvgLengthValue.Zero);

    public SvgAnimatedLength Width => _width ??= new(this, "width", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Height => _height ??= new(this, "height", SvgLengthDirection.Vertical, SvgLengthValue.Zero);

    public SvgAnimatedString Href => _href ??= new(this, "href", xlink: true);
}

/// <summary><c>SVGSwitchElement</c>.</summary>
public sealed class SvgSwitchElement : SvgGraphicsElement
{
    internal SvgSwitchElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }
}

/// <summary><c>SVGStyleElement</c>. Its string members reflect by the
/// generated declarative members.</summary>
public sealed class SvgStyleElement : SvgElement
{
    internal SvgStyleElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }
}

/// <summary><c>SVGPathElement</c>.</summary>
public sealed class SvgPathElement : SvgGeometryElement
{
    internal SvgPathElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }
}

/// <summary><c>SVGRectElement</c> (SVG 2 §10.8.1).</summary>
public sealed class SvgRectElement : SvgGeometryElement
{
    private SvgAnimatedLength? _x;
    private SvgAnimatedLength? _y;
    private SvgAnimatedLength? _width;
    private SvgAnimatedLength? _height;
    private SvgAnimatedLength? _rx;
    private SvgAnimatedLength? _ry;

    internal SvgRectElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedLength X => _x ??= new(this, "x", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Y => _y ??= new(this, "y", SvgLengthDirection.Vertical, SvgLengthValue.Zero);

    public SvgAnimatedLength Width => _width ??= new(this, "width", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Height => _height ??= new(this, "height", SvgLengthDirection.Vertical, SvgLengthValue.Zero);

    public SvgAnimatedLength Rx => _rx ??= new(this, "rx", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Ry => _ry ??= new(this, "ry", SvgLengthDirection.Vertical, SvgLengthValue.Zero);
}

/// <summary><c>SVGCircleElement</c>.</summary>
public sealed class SvgCircleElement : SvgGeometryElement
{
    private SvgAnimatedLength? _cx;
    private SvgAnimatedLength? _cy;
    private SvgAnimatedLength? _r;

    internal SvgCircleElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedLength Cx => _cx ??= new(this, "cx", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Cy => _cy ??= new(this, "cy", SvgLengthDirection.Vertical, SvgLengthValue.Zero);

    public SvgAnimatedLength R => _r ??= new(this, "r", SvgLengthDirection.Unspecified, SvgLengthValue.Zero);
}

/// <summary><c>SVGEllipseElement</c>.</summary>
public sealed class SvgEllipseElement : SvgGeometryElement
{
    private SvgAnimatedLength? _cx;
    private SvgAnimatedLength? _cy;
    private SvgAnimatedLength? _rx;
    private SvgAnimatedLength? _ry;

    internal SvgEllipseElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedLength Cx => _cx ??= new(this, "cx", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Cy => _cy ??= new(this, "cy", SvgLengthDirection.Vertical, SvgLengthValue.Zero);

    public SvgAnimatedLength Rx => _rx ??= new(this, "rx", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Ry => _ry ??= new(this, "ry", SvgLengthDirection.Vertical, SvgLengthValue.Zero);
}

/// <summary><c>SVGLineElement</c>.</summary>
public sealed class SvgLineElement : SvgGeometryElement
{
    private SvgAnimatedLength? _x1;
    private SvgAnimatedLength? _y1;
    private SvgAnimatedLength? _x2;
    private SvgAnimatedLength? _y2;

    internal SvgLineElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedLength X1 => _x1 ??= new(this, "x1", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Y1 => _y1 ??= new(this, "y1", SvgLengthDirection.Vertical, SvgLengthValue.Zero);

    public SvgAnimatedLength X2 => _x2 ??= new(this, "x2", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Y2 => _y2 ??= new(this, "y2", SvgLengthDirection.Vertical, SvgLengthValue.Zero);
}

/// <summary><c>SVGPolylineElement</c>. Its points list is in Starling.Css.</summary>
public sealed class SvgPolylineElement : SvgGeometryElement
{
    internal SvgPolylineElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }
}

/// <summary><c>SVGPolygonElement</c>. Its points list is in Starling.Css.</summary>
public sealed class SvgPolygonElement : SvgGeometryElement
{
    internal SvgPolygonElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }
}

/// <summary><c>SVGTextContentElement</c> (SVG 2 §11.10.1).</summary>
public abstract class SvgTextContentElement : SvgGraphicsElement
{
    private SvgAnimatedLength? _textLength;
    private SvgAnimatedEnumeration? _lengthAdjust;

    private protected SvgTextContentElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedLength TextLength => _textLength ??= new(this, "textLength", SvgLengthDirection.Unspecified, SvgLengthValue.Zero);

    public SvgAnimatedEnumeration LengthAdjust => _lengthAdjust ??= new(this, "lengthAdjust", SvgKeywords.LengthAdjust);
}

/// <summary><c>SVGTextPositioningElement</c>.</summary>
public abstract class SvgTextPositioningElement : SvgTextContentElement
{
    private SvgAnimatedLengthList? _x;
    private SvgAnimatedLengthList? _y;
    private SvgAnimatedLengthList? _dx;
    private SvgAnimatedLengthList? _dy;
    private SvgAnimatedNumberList? _rotate;

    private protected SvgTextPositioningElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedLengthList X => _x ??= new(this, "x", SvgLengthDirection.Horizontal);

    public SvgAnimatedLengthList Y => _y ??= new(this, "y", SvgLengthDirection.Vertical);

    public SvgAnimatedLengthList Dx => _dx ??= new(this, "dx", SvgLengthDirection.Horizontal);

    public SvgAnimatedLengthList Dy => _dy ??= new(this, "dy", SvgLengthDirection.Vertical);

    public SvgAnimatedNumberList Rotate => _rotate ??= new(this, "rotate");
}

/// <summary><c>SVGTextElement</c>.</summary>
public sealed class SvgTextElement : SvgTextPositioningElement
{
    internal SvgTextElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }
}

/// <summary><c>SVGTSpanElement</c>.</summary>
public sealed class SvgTSpanElement : SvgTextPositioningElement
{
    internal SvgTSpanElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }
}

/// <summary><c>SVGTextPathElement</c>.</summary>
public sealed class SvgTextPathElement : SvgTextContentElement
{
    private SvgAnimatedLength? _startOffset;
    private SvgAnimatedEnumeration? _method;
    private SvgAnimatedEnumeration? _spacing;
    private SvgAnimatedString? _href;

    internal SvgTextPathElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedLength StartOffset => _startOffset ??= new(this, "startOffset", SvgLengthDirection.Unspecified, SvgLengthValue.Zero);

    public SvgAnimatedEnumeration Method => _method ??= new(this, "method", SvgKeywords.TextPathMethod);

    public SvgAnimatedEnumeration Spacing => _spacing ??= new(this, "spacing", SvgKeywords.TextPathSpacing);

    public SvgAnimatedString Href => _href ??= new(this, "href", xlink: true);
}

/// <summary><c>SVGImageElement</c>.</summary>
public sealed class SvgImageElement : SvgGraphicsElement
{
    private SvgAnimatedLength? _x;
    private SvgAnimatedLength? _y;
    private SvgAnimatedLength? _width;
    private SvgAnimatedLength? _height;
    private SvgAnimatedPreserveAspectRatio? _preserveAspectRatio;
    private SvgAnimatedString? _href;

    internal SvgImageElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedLength X => _x ??= new(this, "x", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Y => _y ??= new(this, "y", SvgLengthDirection.Vertical, SvgLengthValue.Zero);

    public SvgAnimatedLength Width => _width ??= new(this, "width", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Height => _height ??= new(this, "height", SvgLengthDirection.Vertical, SvgLengthValue.Zero);

    public SvgAnimatedPreserveAspectRatio PreserveAspectRatio => _preserveAspectRatio ??= new(this);

    public SvgAnimatedString Href => _href ??= new(this, "href", xlink: true);
}

/// <summary><c>SVGForeignObjectElement</c>.</summary>
public sealed class SvgForeignObjectElement : SvgGraphicsElement
{
    private SvgAnimatedLength? _x;
    private SvgAnimatedLength? _y;
    private SvgAnimatedLength? _width;
    private SvgAnimatedLength? _height;

    internal SvgForeignObjectElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedLength X => _x ??= new(this, "x", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Y => _y ??= new(this, "y", SvgLengthDirection.Vertical, SvgLengthValue.Zero);

    public SvgAnimatedLength Width => _width ??= new(this, "width", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Height => _height ??= new(this, "height", SvgLengthDirection.Vertical, SvgLengthValue.Zero);
}

/// <summary><c>SVGMarkerElement</c> (SVG 2 §11.6.6).</summary>
public sealed class SvgMarkerElement : SvgElement
{
    private const int OrientAuto = 1;
    private const int OrientTypeAngle = 2;
    private const int OrientAutoStartReverse = 3;

    private SvgAnimatedLength? _refX;
    private SvgAnimatedLength? _refY;
    private SvgAnimatedEnumeration? _markerUnits;
    private SvgAnimatedLength? _markerWidth;
    private SvgAnimatedLength? _markerHeight;
    private SvgAnimatedEnumeration? _orientType;
    private SvgAnimatedAngle? _orientAngle;
    private SvgAnimatedPreserveAspectRatio? _preserveAspectRatio;

    internal SvgMarkerElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedLength RefX => _refX ??= new(this, "refX", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength RefY => _refY ??= new(this, "refY", SvgLengthDirection.Vertical, SvgLengthValue.Zero);

    public SvgAnimatedEnumeration MarkerUnits => _markerUnits ??= new(this, "markerUnits", SvgKeywords.MarkerUnits);

    public SvgAnimatedLength MarkerWidth => _markerWidth ??= new(this, "markerWidth", SvgLengthDirection.Horizontal, new SvgLengthValue(3, SvgLengthUnit.Number));

    public SvgAnimatedLength MarkerHeight => _markerHeight ??= new(this, "markerHeight", SvgLengthDirection.Vertical, new SvgLengthValue(3, SvgLengthUnit.Number));

    public SvgAnimatedEnumeration OrientType => _orientType ??= new(this, "orient", SvgKeywords.OrientType);

    public SvgAnimatedAngle OrientAngle => _orientAngle ??= new(this);

    public SvgAnimatedPreserveAspectRatio PreserveAspectRatio => _preserveAspectRatio ??= new(this);

    /// <summary>Reflects the <c>orient</c> attribute; its initial value is 0.</summary>
    public string Orient
    {
        get => GetAttributeNS(null, "orient") ?? "0";
        set => SetAttributeNS(null, "orient", value);
    }

    public void SetOrientToAuto() => SetAttributeNS(null, "orient", "auto");

    public void SetOrientToAngle(SvgAngle angle)
    {
        ArgumentNullException.ThrowIfNull(angle);
        SetAttributeNS(null, "orient", angle.ValueAsString);
    }

    /// <summary>The orient type constant and angle of the attribute text. An
    /// absent or invalid attribute is the initial value, the angle 0.</summary>
    internal static (int Type, SvgAngleValue Angle) ParseOrient(string? text) => text switch
    {
        "auto" => (OrientAuto, SvgAngleValue.Zero),
        "auto-start-reverse" => (OrientAutoStartReverse, SvgAngleValue.Zero),
        _ => (OrientTypeAngle, SvgValueParser.TryParseAngle(text, out var angle) ? angle : SvgAngleValue.Zero),
    };

    internal static string OrientKeyword(int type) => type switch
    {
        OrientAuto => "auto",
        OrientTypeAngle => "0",
        OrientAutoStartReverse => "auto-start-reverse",
        _ => throw new WebIdlTypeError($"{type} is not a marker orientation type."),
    };
}

/// <summary><c>SVGAnimatedAngle</c>: the angle of a marker's <c>orient</c>
/// attribute (SVG 2 §4.6.6).</summary>
public sealed class SvgAnimatedAngle : SvgReflectedAttribute
{
    internal SvgAnimatedAngle(SvgMarkerElement marker) : base(marker, "orient")
    {
        BaseVal = new SvgAngle(this, readOnly: false);
        AnimVal = new SvgAngle(this, readOnly: true);
        Observe();
    }

    public SvgAngle BaseVal { get; }

    public SvgAngle AnimVal { get; }

    protected override void Synchronize(string? text)
    {
        var angle = SvgMarkerElement.ParseOrient(text).Angle;
        BaseVal.Current = angle;
        AnimVal.Current = angle;
    }

    public override void Reserialize()
    {
        AnimVal.Current = BaseVal.Current;
        Write(BaseVal.Current.Serialize());
    }
}

/// <summary><c>SVGGradientElement</c> (SVG 2 §14.2.4).</summary>
public abstract class SvgGradientElement : SvgElement
{
    private SvgAnimatedEnumeration? _gradientUnits;
    private SvgAnimatedEnumeration? _spreadMethod;
    private SvgAnimatedString? _href;

    private protected SvgGradientElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedEnumeration GradientUnits => _gradientUnits ??= new(this, "gradientUnits", SvgKeywords.UnitsObjectBoundingBox);

    public SvgAnimatedEnumeration SpreadMethod => _spreadMethod ??= new(this, "spreadMethod", SvgKeywords.SpreadMethod);

    public SvgAnimatedString Href => _href ??= new(this, "href", xlink: true);
}

/// <summary><c>SVGLinearGradientElement</c>.</summary>
public sealed class SvgLinearGradientElement : SvgGradientElement
{
    private SvgAnimatedLength? _x1;
    private SvgAnimatedLength? _y1;
    private SvgAnimatedLength? _x2;
    private SvgAnimatedLength? _y2;

    internal SvgLinearGradientElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedLength X1 => _x1 ??= new(this, "x1", SvgLengthDirection.Horizontal, SvgLengthValue.Percent(0));

    public SvgAnimatedLength Y1 => _y1 ??= new(this, "y1", SvgLengthDirection.Vertical, SvgLengthValue.Percent(0));

    public SvgAnimatedLength X2 => _x2 ??= new(this, "x2", SvgLengthDirection.Horizontal, SvgLengthValue.Percent(100));

    public SvgAnimatedLength Y2 => _y2 ??= new(this, "y2", SvgLengthDirection.Vertical, SvgLengthValue.Percent(0));
}

/// <summary><c>SVGRadialGradientElement</c>.</summary>
public sealed class SvgRadialGradientElement : SvgGradientElement
{
    private SvgAnimatedLength? _cx;
    private SvgAnimatedLength? _cy;
    private SvgAnimatedLength? _r;
    private SvgAnimatedLength? _fx;
    private SvgAnimatedLength? _fy;
    private SvgAnimatedLength? _fr;

    internal SvgRadialGradientElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedLength Cx => _cx ??= new(this, "cx", SvgLengthDirection.Horizontal, SvgLengthValue.Percent(50));

    public SvgAnimatedLength Cy => _cy ??= new(this, "cy", SvgLengthDirection.Vertical, SvgLengthValue.Percent(50));

    public SvgAnimatedLength R => _r ??= new(this, "r", SvgLengthDirection.Unspecified, SvgLengthValue.Percent(50));

    public SvgAnimatedLength Fx => _fx ??= new(this, "fx", SvgLengthDirection.Horizontal, SvgLengthValue.Percent(50));

    public SvgAnimatedLength Fy => _fy ??= new(this, "fy", SvgLengthDirection.Vertical, SvgLengthValue.Percent(50));

    public SvgAnimatedLength Fr => _fr ??= new(this, "fr", SvgLengthDirection.Unspecified, SvgLengthValue.Percent(0));
}

/// <summary><c>SVGStopElement</c>.</summary>
public sealed class SvgStopElement : SvgElement
{
    private SvgAnimatedNumber? _offset;

    internal SvgStopElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedNumber Offset => _offset ??= new(this, "offset", 0, percentage: true);
}

/// <summary><c>SVGPatternElement</c>.</summary>
public sealed class SvgPatternElement : SvgElement
{
    private SvgAnimatedEnumeration? _patternUnits;
    private SvgAnimatedEnumeration? _patternContentUnits;
    private SvgAnimatedLength? _x;
    private SvgAnimatedLength? _y;
    private SvgAnimatedLength? _width;
    private SvgAnimatedLength? _height;
    private SvgAnimatedPreserveAspectRatio? _preserveAspectRatio;
    private SvgAnimatedString? _href;

    internal SvgPatternElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedEnumeration PatternUnits => _patternUnits ??= new(this, "patternUnits", SvgKeywords.UnitsObjectBoundingBox);

    public SvgAnimatedEnumeration PatternContentUnits => _patternContentUnits ??= new(this, "patternContentUnits", SvgKeywords.Units);

    public SvgAnimatedLength X => _x ??= new(this, "x", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Y => _y ??= new(this, "y", SvgLengthDirection.Vertical, SvgLengthValue.Zero);

    public SvgAnimatedLength Width => _width ??= new(this, "width", SvgLengthDirection.Horizontal, SvgLengthValue.Zero);

    public SvgAnimatedLength Height => _height ??= new(this, "height", SvgLengthDirection.Vertical, SvgLengthValue.Zero);

    public SvgAnimatedPreserveAspectRatio PreserveAspectRatio => _preserveAspectRatio ??= new(this);

    public SvgAnimatedString Href => _href ??= new(this, "href", xlink: true);
}

/// <summary><c>SVGScriptElement</c>.</summary>
public sealed class SvgScriptElement : SvgElement
{
    private SvgAnimatedString? _href;

    internal SvgScriptElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedString Href => _href ??= new(this, "href", xlink: true);
}

/// <summary><c>SVGAElement</c>. Its string members reflect by the generated
/// declarative members.</summary>
public sealed class SvgAElement : SvgGraphicsElement
{
    private SvgAnimatedString? _target;
    private SvgAnimatedString? _href;

    internal SvgAElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedString Target => _target ??= new(this, "target", xlink: false);

    public SvgAnimatedString Href => _href ??= new(this, "href", xlink: true);
}

/// <summary><c>SVGViewElement</c>.</summary>
public sealed class SvgViewElement : SvgElement
{
    private SvgAnimatedPreserveAspectRatio? _preserveAspectRatio;

    internal SvgViewElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedPreserveAspectRatio PreserveAspectRatio => _preserveAspectRatio ??= new(this);
}

/// <summary><c>SVGClipPathElement</c> (CSS Masking §14.1). Its transform list
/// is in Starling.Css.</summary>
public sealed class SvgClipPathElement : SvgElement
{
    private SvgAnimatedEnumeration? _clipPathUnits;

    internal SvgClipPathElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedEnumeration ClipPathUnits => _clipPathUnits ??= new(this, "clipPathUnits", SvgKeywords.Units);
}

/// <summary><c>SVGMaskElement</c> (CSS Masking §14.2).</summary>
public sealed class SvgMaskElement : SvgElement
{
    private SvgAnimatedEnumeration? _maskUnits;
    private SvgAnimatedEnumeration? _maskContentUnits;
    private SvgAnimatedLength? _x;
    private SvgAnimatedLength? _y;
    private SvgAnimatedLength? _width;
    private SvgAnimatedLength? _height;

    internal SvgMaskElement(string qualifiedName, string localName, string? prefix) : base(qualifiedName, localName, prefix)
    {
    }

    public SvgAnimatedEnumeration MaskUnits => _maskUnits ??= new(this, "maskUnits", SvgKeywords.UnitsObjectBoundingBox);

    public SvgAnimatedEnumeration MaskContentUnits => _maskContentUnits ??= new(this, "maskContentUnits", SvgKeywords.Units);

    public SvgAnimatedLength X => _x ??= new(this, "x", SvgLengthDirection.Horizontal, SvgLengthValue.Percent(-10));

    public SvgAnimatedLength Y => _y ??= new(this, "y", SvgLengthDirection.Vertical, SvgLengthValue.Percent(-10));

    public SvgAnimatedLength Width => _width ??= new(this, "width", SvgLengthDirection.Horizontal, SvgLengthValue.Percent(120));

    public SvgAnimatedLength Height => _height ??= new(this, "height", SvgLengthDirection.Vertical, SvgLengthValue.Percent(120));
}
