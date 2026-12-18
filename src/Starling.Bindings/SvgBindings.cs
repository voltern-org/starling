// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Geometry;
using Starling.Css.Svg;
using Starling.Dom.Svg;
using Starling.Js.Runtime;

namespace Starling.Bindings;

// The SVG members that take a DOMMatrix2DInit dictionary or a Trusted Types
// union, which the generator converts neither of, the style element's sheet,
// and the geometry members, which read the layout.
internal static partial class SvgBindings
{
    private static partial JsValue GetSVGAnimatedStringBaseVal(JsRealm realm, SvgAnimatedString self, JsObject wrapper) =>
        IdlMarshal.WrapString(self.BaseVal);

    // The value lands in an attribute, so it passes that attribute's Trusted Types check.
    private static partial void SetSVGAnimatedStringBaseVal(JsRealm realm, SvgAnimatedString self, JsObject wrapper, JsValue value) =>
        self.BaseVal = TrustedTypeSinks.AttributeValue(realm, self.Element, self.AttributeLocalName, self.AttributeNamespace,
            TrustedTypeSinks.ToScriptUrlInput(realm, value));

    private static partial JsValue SVGSVGElementCreateSVGTransformFromMatrix(JsRealm realm, SvgSvgElement self, JsValue[] args) =>
        IdlInterfaces.Wrap(realm, self.CreateSVGTransformFromMatrix(GeometryBindings.ToMatrix2D(realm, IdlMarshal.Argument(args, 0))));

    private static partial JsValue SVGTransformListCreateSVGTransformFromMatrix(JsRealm realm, SvgTransformList self, JsValue[] args) =>
        IdlInterfaces.Wrap(realm, SvgTransformList.CreateSVGTransformFromMatrix(GeometryBindings.ToMatrix2D(realm, IdlMarshal.Argument(args, 0))));

    private static partial JsValue SVGTransformSetMatrix(JsRealm realm, SvgTransform self, JsValue[] args)
    {
        self.SetMatrix(GeometryBindings.ToMatrix2D(realm, IdlMarshal.Argument(args, 0)));
        return JsValue.Undefined;
    }

    private static partial JsValue SVGStyleElementSheet(JsRealm realm, SvgStyleElement self, JsObject wrapper) =>
        CssomBinding.StyleElementSheetAccessor(realm, JsValue.Object(wrapper));

    private static partial JsValue GetSVGStyleElementDisabled(JsRealm realm, SvgStyleElement self, JsObject wrapper) =>
        CssomBinding.GetStyleElementDisabled(self);

    private static partial void SetSVGStyleElementDisabled(JsRealm realm, SvgStyleElement self, JsObject wrapper, JsValue value) =>
        CssomBinding.SetStyleElementDisabled(self, value);

    // SVG 2 §8.10: an element that is not rendered has an empty box.
    private static partial JsValue SVGGraphicsElementGetBBox(JsRealm realm, SvgGraphicsElement self, JsValue[] args)
    {
        var box = Geometry(realm, self)?.BoundingBox ?? default;
        GeometryBindings.InstallWindow(realm);
        return IdlInterfaces.Wrap(realm, new DomRect(box.X, box.Y, box.Width, box.Height));
    }

    private static partial JsValue SVGGraphicsElementGetCTM(JsRealm realm, SvgGraphicsElement self, JsObject wrapper) =>
        Geometry(realm, self) is { } geometry ? WrapMatrix(realm, geometry.Ctm) : JsValue.Null;

    private static partial JsValue SVGGraphicsElementGetScreenCTM(JsRealm realm, SvgGraphicsElement self, JsObject wrapper) =>
        Geometry(realm, self) is { } geometry ? WrapMatrix(realm, geometry.ScreenCtm) : JsValue.Null;

    private static partial JsValue SVGGeometryElementGetTotalLength(JsRealm realm, SvgGeometryElement self, JsObject wrapper) =>
        JsValue.Number((float)Outline(realm, self).TotalLength);

    private static partial JsValue SVGGeometryElementGetPointAtLength(JsRealm realm, SvgGeometryElement self, JsObject wrapper, float distance)
    {
        var (x, y) = Outline(realm, self).PointAtLength(distance)
            ?? throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The path has no point.");
        GeometryBindings.InstallWindow(realm);
        return IdlInterfaces.Wrap(realm, new DomPoint(x, y, 0, 1));
    }

    private static partial JsValue SVGGeometryElementIsPointInFill(JsRealm realm, SvgGeometryElement self, JsValue[] args)
    {
        var point = GeometryBindings.ToPointInit(realm, IdlMarshal.Argument(args, 0));
        return JsValue.Boolean(Outline(realm, self).IsPointInFill(point.X, point.Y));
    }

    private static partial JsValue SVGGeometryElementIsPointInStroke(JsRealm realm, SvgGeometryElement self, JsValue[] args)
    {
        var point = GeometryBindings.ToPointInit(realm, IdlMarshal.Argument(args, 0));
        return JsValue.Boolean(Outline(realm, self).IsPointInStroke(point.X, point.Y));
    }

    private static ISvgGeometry? Geometry(JsRealm realm, Starling.Dom.Element element) =>
        WindowBinding.LayoutHostForRealm(realm)?.GetSvgGeometry(element, SvgGeometryQuery.Graphics);

    private static ISvgGeometry Outline(JsRealm realm, SvgGeometryElement element) =>
        WindowBinding.LayoutHostForRealm(realm)?.GetSvgGeometry(element, SvgGeometryQuery.Outline)
        ?? throw DomExceptionBinding.Throw(realm, "InvalidStateError", "Cannot compute the element's geometry.");

    private static JsValue WrapMatrix(JsRealm realm, AffineMatrix m)
    {
        AbstractMatrix.TryFromSequence([m.A, m.B, m.C, m.D, m.E, m.F], out var matrix);
        GeometryBindings.InstallWindow(realm);
        return IdlInterfaces.Wrap(realm, new DomMatrix(matrix!));
    }
}
