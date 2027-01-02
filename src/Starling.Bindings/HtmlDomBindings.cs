// SPDX-License-Identifier: Apache-2.0
using Starling.Css.TypedOm;
using Starling.Dom;
using Starling.Dom.Editing;
using Starling.Html.TreeBuilder;
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class HtmlDomBindings
{
    private static partial JsValue ElementSetAttributeNode(JsRealm realm, Element self, JsObject wrapper, AttrNode @attr)
    {
        TrustedTypeSinks.CheckAttributeNode(realm, self, @attr);
        return IdlMarshal.Wrap<AttrNode>(realm, self.SetAttributeNode(@attr));
    }

    private static partial JsValue ElementSetAttributeNodeNS(JsRealm realm, Element self, JsObject wrapper, AttrNode @attr)
    {
        TrustedTypeSinks.CheckAttributeNode(realm, self, @attr);
        return IdlMarshal.Wrap<AttrNode>(realm, self.SetAttributeNodeNS(@attr));
    }

    private static partial JsValue GetDocumentBody(JsRealm realm, Document self, JsObject wrapper) => IdlMarshal.Wrap(realm, self.HtmlBody);

    private static partial JsValue ShadowRootCustomElementRegistry(JsRealm realm, ShadowRoot self, JsObject wrapper) =>
        CustomElementsBinding.RegistryOf(self);
    private static partial void SetDocumentBody(JsRealm realm, Document self, JsObject wrapper, JsValue value) =>
        self.HtmlBody = IdlMarshal.ToInterface<Element>(realm, value, "HTMLElement");

    private static partial JsValue NodeBaseURI(JsRealm realm, Node self, JsObject wrapper) =>
        JsValue.String((self as Document ?? self.OwnerDocument) is { } document ? document.BaseUrl.ToString() : "");

    private static partial JsValue DocumentCreateElement(JsRealm realm, Document self, JsValue[] args)
    {
        var name = IdlMarshal.RequireString(realm, args, 0, "createElement", 1);
        var (isValue, registry) = CustomElementsBinding.CreationOptions(realm, self, args, 1);
        try
        {
            var element = self.CreateNamedElement(name);
            element.RegistryMode = registry;
            if (isValue is not null)
            {
                element.SetIsValue(isValue);
            }

            return CustomElementsBinding.CreateDefinedElement(self, element) ?? IdlMarshal.Wrap(realm, element);
        }
        catch (DomException ex)
        {
            throw IdlMarshal.Translate(IFrameBinding.RealmForDocument(realm, self) ?? realm, ex);
        }
    }

    private static partial JsValue DocumentCreateElementNS(JsRealm realm, Document self, JsValue[] args)
    {
        var ns = IdlMarshal.RequireNullableString(realm, args, 0, "createElementNS", 2);
        var name = IdlMarshal.RequireString(realm, args, 1, "createElementNS", 2);
        var (isValue, registry) = CustomElementsBinding.CreationOptions(realm, self, args, 2);
        try
        {
            var element = self.CreateQualifiedElement(ns, name);
            element.RegistryMode = registry;
            if (isValue is not null)
            {
                element.SetIsValue(isValue);
            }


            return CustomElementsBinding.CreateDefinedElement(self, element) ?? IdlMarshal.Wrap(realm, element);
        }
        catch (DomException ex)
        {
            throw IdlMarshal.Translate(IFrameBinding.RealmForDocument(realm, self) ?? realm, ex);
        }
    }

    private static partial JsValue DocumentCreateAttributeNS(JsRealm realm, Document self, JsObject wrapper, string? @namespace, string qualifiedName)
    {
        try
        {
            return IdlMarshal.Wrap(realm, self.CreateQualifiedAttribute(@namespace, qualifiedName));
        }
        catch (DomException ex)
        {
            throw IdlMarshal.Translate(IFrameBinding.RealmForDocument(realm, self) ?? realm, ex);
        }
    }

    private static partial JsValue DocumentImportNode(JsRealm realm, Document self, JsValue[] args)
    {
        var node = IdlMarshal.RequireInterface<Node>(realm, args, 0, "importNode", "Node", 1);
        var options = IdlMarshal.Argument(args, 1);
        var fallback = CustomElementRegistryMode.For(self.CustomElementHost);
        if (options.IsObject)
        {
            var registry = options.AsObject.Get("customElementRegistry");
            if (registry.IsNull)
            {
                throw new JsThrow(realm.NewTypeError("importNode requires a non-null CustomElementRegistry."));
            }

            fallback = CustomElementsBinding.RegistryOption(realm, self, registry);
        }

        var deep = options.IsObject ? !JsValue.ToBoolean(options.AsObject.Get("selfOnly")) : JsValue.ToBoolean(options);
        if (node is Document or ShadowRoot)
        {
            throw DomException.Create("NotSupportedError", "Documents and shadow roots cannot be imported.");
        }

        return IdlMarshal.Wrap(realm, NodeClone.Clone(node, self, deep, excludeDescendant: null, fallback));
    }

    private static partial JsValue DocumentCreateEvent(JsRealm realm, Document self, JsObject wrapper, string @interface) =>
        EventTargetBinding.CreateLegacyEvent(realm, @interface);

    private static partial JsValue DocumentURL(JsRealm realm, Document self, JsObject wrapper) => JsValue.String(WindowBinding.UrlFor(realm, self));
    private static partial JsValue DocumentDocumentURI(JsRealm realm, Document self, JsObject wrapper) => DocumentURL(realm, self, wrapper);

    private static partial JsValue GetDocumentDomain(JsRealm realm, Document self, JsObject wrapper) =>
        JsValue.String(EffectiveDomain(realm, self) ?? "");

    // Accepts the current domain. An origin-keyed agent cluster also accepts a parent domain and, as HTML step 6
    // says, leaves the origin as it is. Elsewhere a parent domain needs an origin whose domain can change, which
    // Starling does not have.
    private static partial void SetDocumentDomain(JsRealm realm, Document self, JsObject wrapper, JsValue value)
    {
        var given = IdlMarshal.ToUsvString(realm, value);
        if (self.ActiveSandboxingFlags.Has(SandboxingFlag.DocumentDomain))
        {
            throw DomExceptionBinding.Throw(IFrameBinding.RealmForDocument(realm, self) ?? realm, "SecurityError",
                "Failed to set document.domain: the document is sandboxed.");
        }

        if (EffectiveDomain(realm, self) is not { } domain
            || (!given.Equals(domain, StringComparison.OrdinalIgnoreCase)
                && !(WindowBinding.IsOriginKeyed(realm) && IsRegistrableDomainSuffix(given, domain))))
        {
            throw DomExceptionBinding.Throw(IFrameBinding.RealmForDocument(realm, self) ?? realm, "SecurityError",
                $"Failed to set document.domain to '{given}': it is not the domain of this document.");
        }
    }

    // [HTML] "is a registrable domain suffix of", for a hostSuffixString that is not equal to originalHost.
    private static bool IsRegistrableDomainSuffix(string hostSuffixString, string originalHost)
    {
        if (hostSuffixString.Length == 0 || hostSuffixString.AsSpan().IndexOfAny("/?#:\\") >= 0
            || Starling.Url.UrlParser.Parse("http://host/") is not { IsOk: true } blank
            || Starling.Url.UrlComponents.SetHostname(blank.Value, hostSuffixString)?.Host is not { } host)
        {
            return false;
        }

        if (host == originalHost)
        {
            return true;
        }

        return !System.Net.IPAddress.TryParse(host, out _) && originalHost.EndsWith("." + host, StringComparison.Ordinal)
            && Net.Http.Cookies.PublicSuffixList.Default.RegistrableDomain(originalHost) is { } registrable
            && (host == registrable || host.EndsWith("." + registrable, StringComparison.Ordinal));
    }

    private static string? EffectiveDomain(JsRealm realm, Document self) =>
        WindowBinding.DocumentHasBrowsingContext(realm, self) ? DocumentAddress.For(self)?.EffectiveDomain : null;

    private static partial JsValue DocumentReferrer(JsRealm realm, Document self, JsObject wrapper) =>
        JsValue.String(Js.Hosting.DocumentReferrers.ReferrerOf(self));

    private static partial JsValue DocumentScrollingElement(JsRealm realm, Document self, JsObject wrapper) =>
        IdlMarshal.Wrap(realm, CssomViewQueries.ScrollingElement(LayoutHostFor(realm, self), self));

    private static partial JsValue DocumentElementsFromPoint(JsRealm realm, Document self, JsObject wrapper, double x, double y) =>
        NodeBindings.MakeArray(realm, [.. CssomViewQueries.ElementsFromPoint(LayoutHostFor(realm, self), self, x, y).Select(e => JsValue.Object(DomWrappers.Wrap(realm, e)))]);

    private static partial JsValue DocumentElementFromPoint(JsRealm realm, Document self, JsObject wrapper, double x, double y) =>
        IdlMarshal.Wrap(realm, CssomViewQueries.ElementFromPoint(LayoutHostFor(realm, self), self, x, y));

    private static partial JsValue ElementCheckVisibility(JsRealm realm, Element self, JsObject wrapper, CheckVisibilityOptions options) =>
        JsValue.Boolean(CssomViewQueries.CheckVisibility(LayoutHostFor(realm, self.OwnerDocument), self, options));

    // The layout host lays out the realm's own document; any other document has no viewport.
    private static ILayoutHost? LayoutHostFor(JsRealm realm, Document? document) =>
        ReferenceEquals(document, WindowBinding.AssociatedDocument(realm)) ? WindowBinding.LayoutHostForRealm(realm) : null;

    private static partial JsValue DocumentLocation(JsRealm realm, Document self, JsObject wrapper) =>
        WindowBinding.DocumentHasBrowsingContext(realm, self) ? JsValue.Object(WindowBinding.LocationObjectFor(realm, self)) : JsValue.Null;

    private static partial JsValue DocumentDefaultView(JsRealm realm, Document self, JsObject wrapper) =>
        WindowBinding.IsAssociatedDocument(realm, self) ? JsValue.Object(realm.GlobalObject)
            : IFrameBinding.WindowForDocument(realm, self) is { } window ? JsValue.Object(window) : JsValue.Null;

    private static partial JsValue DocumentStyleSheets(JsRealm realm, Document self, JsObject wrapper) => CssomBinding.StyleSheetsAccessor(realm, JsValue.Object(wrapper));
    private static partial JsValue DocumentGetAnimations(JsRealm realm, Document self, JsObject wrapper) => WebAnimationsBinding.GetTreeAnimations(realm, self);
    private static partial JsValue DocumentGetElementsByName(JsRealm realm, Document self, JsObject wrapper, string elementName) =>
        NodeBindings.BuildNodeList(realm, () => self.GetElementsByName(elementName).ToList<Node>());

    private static partial JsValue HTMLIFrameElementContentDocument(JsRealm realm, Element self, JsObject wrapper) =>
        IFrameBinding.ContentDocument(realm, self);

    private static partial JsValue HTMLIFrameElementContentWindow(JsRealm realm, Element self, JsObject wrapper) =>
        IFrameBinding.ContentWindow(realm, self);

    private static partial JsValue HTMLFrameElementContentDocument(JsRealm realm, Element self, JsObject wrapper) =>
        HTMLIFrameElementContentDocument(realm, self, wrapper);

    private static partial JsValue HTMLFrameElementContentWindow(JsRealm realm, Element self, JsObject wrapper) =>
        HTMLIFrameElementContentWindow(realm, self, wrapper);

    private static partial JsValue HTMLObjectElementContentDocument(JsRealm realm, Element self, JsObject wrapper) => IFrameBinding.ContentDocument(realm, self);

    private static partial JsValue HTMLObjectElementContentWindow(JsRealm realm, Element self, JsObject wrapper) =>
        IFrameBinding.ContentWindow(realm, self);

    private static partial JsValue HTMLObjectElementGetSVGDocument(JsRealm realm, Element self, JsObject wrapper) =>
        IFrameBinding.SvgDocument(realm, self);

    private static partial JsValue HTMLIFrameElementGetSVGDocument(JsRealm realm, Element self, JsObject wrapper) =>
        IFrameBinding.SvgDocument(realm, self);

    private static partial JsValue HTMLEmbedElementGetSVGDocument(JsRealm realm, Element self, JsObject wrapper) =>
        IFrameBinding.SvgDocument(realm, self);

    private static partial JsValue HTMLElementFocus(JsRealm realm, Element self, JsValue[] args)
    {
        var preventScroll = false;
        bool? focusVisible = null;
        if (args.Length > 0 && args[0].IsObject)
        {
            // FocusOptions dictionary members, read in lexicographic order.
            var options = args[0].AsObject;
            var visible = options.Get("focusVisible");
            focusVisible = visible.IsUndefined ? null : JsValue.ToBoolean(visible);
            preventScroll = JsValue.ToBoolean(options.Get("preventScroll"));
        }

        // [HTML] focus(options) step 1: the allow focus steps for the element's node document.
        if (self.OwnerDocument is { } document && WindowBinding.AllowsFocus(document))
        {
            self.Focus(new FocusOptions(preventScroll, focusVisible));
        }

        return JsValue.Undefined;
    }

    private static partial JsValue SVGElementFocus(JsRealm realm, Starling.Dom.Svg.SvgElement self, JsValue[] args) => HTMLElementFocus(realm, self, args);
    private static partial JsValue MathMLElementFocus(JsRealm realm, Element self, JsValue[] args) => HTMLElementFocus(realm, self, args);

    private static partial JsValue GetHTMLElementInnerText(JsRealm realm, Element self, JsObject wrapper) =>
        JsValue.String(RenderedText.Get(LayoutHostFor(realm, self.OwnerDocument), self));

    private static partial void SetHTMLElementInnerText(JsRealm realm, Element self, JsObject wrapper, JsValue value) =>
        self.SetInnerText(self.LocalName == "script" && self.Namespace == Element.HtmlNamespace
            ? TrustedTypeSinks.ScriptText(realm, self, "innerText", value, nullAsEmpty: true)
            : LegacyNullToEmptyString(realm, value));

    private static partial JsValue GetHTMLElementOuterText(JsRealm realm, Element self, JsObject wrapper) =>
        GetHTMLElementInnerText(realm, self, wrapper);

    private static partial void SetHTMLElementOuterText(JsRealm realm, Element self, JsObject wrapper, JsValue value) =>
        self.SetOuterText(LegacyNullToEmptyString(realm, value));

    private static string LegacyNullToEmptyString(JsRealm realm, JsValue value) => value.IsNull ? "" : IdlMarshal.ToDomString(realm, value);

    private static partial JsValue HTMLElementDataset(JsRealm realm, Element self, JsObject wrapper) => IdlInterfaces.Wrap(realm, DomStringMap.For(self));
    private static partial JsValue SVGElementDataset(JsRealm realm, Starling.Dom.Svg.SvgElement self, JsObject wrapper) => HTMLElementDataset(realm, self, wrapper);
    private static partial JsValue MathMLElementDataset(JsRealm realm, Element self, JsObject wrapper) => HTMLElementDataset(realm, self, wrapper);
    private static partial JsValue SVGElementStyle(JsRealm realm, Starling.Dom.Svg.SvgElement self, JsObject wrapper) => HTMLElementStyle(realm, self, wrapper);
    private static partial JsValue MathMLElementStyle(JsRealm realm, Element self, JsObject wrapper) => HTMLElementStyle(realm, self, wrapper);

    private static partial JsValue HTMLElementStyle(JsRealm realm, Element self, JsObject wrapper)
    {
        var value = wrapper.Get("__style__");
        if (value.IsUndefined)
        {
            value = JsValue.Object(NodeBindings.BuildInlineStyleDecl(realm, self));
            wrapper.Set("__style__", value);
        }

        return value;
    }

    private static partial JsValue HTMLStyleElementSheet(JsRealm realm, Element self, JsObject wrapper) => CssomBinding.StyleElementSheetAccessor(realm, JsValue.Object(wrapper));

    private static partial JsValue GetHTMLStyleElementDisabled(JsRealm realm, Element self, JsObject wrapper) => CssomBinding.GetStyleElementDisabled(self);

    private static partial void SetHTMLStyleElementDisabled(JsRealm realm, Element self, JsObject wrapper, JsValue value) => CssomBinding.SetStyleElementDisabled(self, value);

    private static partial JsValue HTMLElementAccessKeyLabel(JsRealm realm, Element self, JsObject wrapper) => JsValue.String(HtmlAccessKeys.Label(self));
    private static partial JsValue HTMLLinkElementSheet(JsRealm realm, Element self, JsObject wrapper) => CssomBinding.StyleElementSheetAccessor(realm, JsValue.Object(wrapper));
    private static partial JsValue HTMLElementAttributeStyleMap(JsRealm realm, Element self, JsObject wrapper) =>
        IdlInterfaces.Wrap(realm, StylePropertyMapReadOnly.ForInlineStyle(self));
    private static partial JsValue SVGElementAttributeStyleMap(JsRealm realm, Starling.Dom.Svg.SvgElement self, JsObject wrapper) => HTMLElementAttributeStyleMap(realm, self, wrapper);
    private static partial JsValue MathMLElementAttributeStyleMap(JsRealm realm, Element self, JsObject wrapper) => HTMLElementAttributeStyleMap(realm, self, wrapper);

    // [SameObject]: one live map per element wrapper, reading the realm's layout host on each access.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsObject, StylePropertyMapReadOnly> ComputedStyleMaps = new();

    private static partial JsValue ElementComputedStyleMap(JsRealm realm, Element self, JsObject wrapper) =>
        IdlInterfaces.Wrap(realm, ComputedStyleMaps.GetValue(wrapper, _ => StylePropertyMapReadOnly.ForComputedStyle(
            WindowBinding.ComputedStyle(realm, self, pseudoElement: string.Empty, typed: true))));

    private static partial JsValue ElementAnimate(JsRealm realm, Element self, JsValue[] args) => WebAnimationsBinding.Animate(realm, self, args);
    private static partial JsValue ElementGetAnimations(JsRealm realm, Element self, JsValue[] args) => WebAnimationsBinding.GetElementAnimations(realm, self, args);

    private static OffsetMetrics Offsets(JsRealm realm, Element self) =>
        WindowBinding.LayoutHostForRealm(realm)?.TryGetOffsetMetrics(self, out var offsets) == true ? offsets : default;

    private static partial JsValue HTMLElementOffsetParent(JsRealm realm, Element self, JsObject wrapper) => IdlMarshal.Wrap(realm, Offsets(realm, self).OffsetParent);
    private static partial JsValue HTMLElementOffsetLeft(JsRealm realm, Element self, JsObject wrapper) => Long(Offsets(realm, self).OffsetLeft);
    private static partial JsValue HTMLElementOffsetTop(JsRealm realm, Element self, JsObject wrapper) => Long(Offsets(realm, self).OffsetTop);
    private static partial JsValue HTMLElementOffsetWidth(JsRealm realm, Element self, JsObject wrapper) => Long(Offsets(realm, self).OffsetWidth);
    private static partial JsValue HTMLElementOffsetHeight(JsRealm realm, Element self, JsObject wrapper) => Long(Offsets(realm, self).OffsetHeight);

    // The offset and client metrics are IDL longs; like Chromium and Firefox,
    // a fractional layout value rounds to the nearest pixel.
    private static JsValue Long(double value) => JsValue.Number(Math.Floor(value + 0.5));
    private static partial JsValue ElementClientTop(JsRealm realm, Element self, JsObject wrapper) => JsValue.Number(ClientEdge(realm, self, "top"));
    private static partial JsValue ElementClientLeft(JsRealm realm, Element self, JsObject wrapper) => JsValue.Number(ClientEdge(realm, self, "left"));

    // CSSOM View §7 clientTop and clientLeft: zero without a box or for an
    // inline box, else the border width. Scrollbars overlay the padding box,
    // so none sits between the border and padding edges.
    private static int ClientEdge(JsRealm realm, Element self, string side)
    {
        if (WindowBinding.LayoutHostForRealm(realm) is not { } host
            || !host.TryGetBoxSizes(self, out _)
            || host.GetComputedProperty(self, "display") == "inline")
        {
            return 0;
        }

        if (self.LocalName == "input" && host.TryGetScrollMetrics(self, out var input))
        {
            return (int)Math.Truncate(side == "top" ? input.ClientTop : input.ClientLeft);
        }

        var width = host.GetComputedProperty(self, $"border-{side}-width");
        return width.EndsWith("px", StringComparison.Ordinal)
            && double.TryParse(width.AsSpan(0, width.Length - 2), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var px)
            && double.IsFinite(px)
            ? (int)Math.Truncate(px)
            : 0;
    }

    private static partial JsValue ElementClientWidth(JsRealm realm, Element self, JsObject wrapper) => Long(ClientSize(realm, self, vertical: false));
    private static partial JsValue ElementClientHeight(JsRealm realm, Element self, JsObject wrapper) => Long(ClientSize(realm, self, vertical: true));

    // CSSOM View §7: the root element in no-quirks mode, or the body in quirks
    // mode, reports the viewport. Scrollbars overlay it, so none is excluded.
    private static double ClientSize(JsRealm realm, Element self, bool vertical)
    {
        if (self.OwnerDocument is { } document
            && (ReferenceEquals(self, document.DocumentElement)
                || document.Mode == QuirksMode.Quirks && ReferenceEquals(self, document.HtmlBody))
            && WindowBinding.LayoutHostForRealm(realm) is { } host)
        {
            var viewport = host.GetRootScrollMetrics();
            return vertical ? viewport.ClientHeight : viewport.ClientWidth;
        }

        if (self.LocalName == "input" && WindowBinding.LayoutHostForRealm(realm)?.TryGetScrollMetrics(self, out var input) == true)
        {
            return vertical ? input.ClientHeight : input.ClientWidth;
        }
        var offsets = Offsets(realm, self);
        return vertical ? offsets.ClientHeight : offsets.ClientWidth;
    }

    private static partial JsValue ElementGetBoundingClientRect(JsRealm realm, Element self, JsObject wrapper) =>
        GeometryBindings.WrapRect(realm, WindowBinding.LayoutHostForRealm(realm)?.TryGetBoundingClientRect(self, out var rect) == true ? rect : default);
    private static partial JsValue ElementGetClientRects(JsRealm realm, Element self, JsObject wrapper)
    {
        var rects = new List<ViewportRect>();
        WindowBinding.LayoutHostForRealm(realm)?.GetClientRects(self, rects);
        return GeometryBindings.WrapRectList(realm, rects);
    }

    // CSSOM View §8 GeometryUtils, included by Element, Text and Document.
    private static partial JsValue ElementConvertPointFromNode(JsRealm realm, Element self, JsValue[] args) => ConvertPointFromNode(realm, self, args);
    private static partial JsValue ElementConvertQuadFromNode(JsRealm realm, Element self, JsValue[] args) => ConvertQuadFromNode(realm, self, args);
    private static partial JsValue ElementConvertRectFromNode(JsRealm realm, Element self, JsValue[] args) => ConvertRectFromNode(realm, self, args);
    private static partial JsValue ElementGetBoxQuads(JsRealm realm, Element self, JsValue[] args) => GetBoxQuads(realm, self, args);
    private static partial JsValue TextConvertPointFromNode(JsRealm realm, Text self, JsValue[] args) => ConvertPointFromNode(realm, self, args);
    private static partial JsValue TextConvertQuadFromNode(JsRealm realm, Text self, JsValue[] args) => ConvertQuadFromNode(realm, self, args);
    private static partial JsValue TextConvertRectFromNode(JsRealm realm, Text self, JsValue[] args) => ConvertRectFromNode(realm, self, args);
    private static partial JsValue TextGetBoxQuads(JsRealm realm, Text self, JsValue[] args) => GetBoxQuads(realm, self, args);
    private static partial JsValue DocumentConvertPointFromNode(JsRealm realm, Document self, JsValue[] args) => ConvertPointFromNode(realm, self, args);
    private static partial JsValue DocumentConvertQuadFromNode(JsRealm realm, Document self, JsValue[] args) => ConvertQuadFromNode(realm, self, args);
    private static partial JsValue DocumentConvertRectFromNode(JsRealm realm, Document self, JsValue[] args) => ConvertRectFromNode(realm, self, args);
    private static partial JsValue DocumentGetBoxQuads(JsRealm realm, Document self, JsValue[] args) => GetBoxQuads(realm, self, args);

    private static JsValue ConvertPointFromNode(JsRealm realm, Node self, JsValue[] args)
    {
        var point = GeometryBindings.ToPointInit(realm, IdlMarshal.Argument(args, 0));
        var converter = new GeometryConverter(realm, self, args, "convertPointFromNode");
        var p = converter.Convert(point.X, point.Y);
        GeometryBindings.InstallWindow(realm);
        return IdlInterfaces.Wrap(realm, new Starling.Css.Geometry.DomPoint(p.X, p.Y, 0, 1));
    }

    private static JsValue ConvertQuadFromNode(JsRealm realm, Node self, JsValue[] args)
    {
        var quad = GeometryBindings.ToQuadInit(realm, IdlMarshal.Argument(args, 0));
        var converter = new GeometryConverter(realm, self, args, "convertQuadFromNode");
        return converter.Quad((quad.P1.X, quad.P1.Y), (quad.P2.X, quad.P2.Y), (quad.P3.X, quad.P3.Y), (quad.P4.X, quad.P4.Y));
    }

    private static JsValue ConvertRectFromNode(JsRealm realm, Node self, JsValue[] args)
    {
        var rect = IdlInterfaces.Unwrap<Starling.Css.Geometry.DomRectReadOnly>(IdlMarshal.Argument(args, 0))
            ?? throw new JsThrow(realm.NewTypeError("convertRectFromNode: rect must be a DOMRectReadOnly"));
        var converter = new GeometryConverter(realm, self, args, "convertRectFromNode");
        var (x, y, w, h) = (rect.X, rect.Y, rect.Width, rect.Height);
        return converter.Quad((x, y), (x + w, y), (x + w, y + h), (x, y + h));
    }

    /// <summary>The shared arguments of the GeometryUtils convert methods:
    /// the <c>from</c> node and the <c>fromBox</c> and <c>toBox</c> options.</summary>
    private readonly struct GeometryConverter
    {
        private readonly JsRealm _realm;
        private readonly Node _to;
        private readonly Node _from;
        private readonly QuadBox _fromBox;
        private readonly QuadBox _toBox;
        private readonly string _method;

        public GeometryConverter(JsRealm realm, Node to, JsValue[] args, string method)
        {
            _realm = realm;
            _to = to;
            _method = method;
            _from = DomWrappers.UnwrapNode(IdlMarshal.Argument(args, 1)) is { } node and (Element or Text or Document)
                ? node
                : throw new JsThrow(realm.NewTypeError($"{method}: from must be a Text, Element or Document"));
            _fromBox = QuadBox.Border;
            _toBox = QuadBox.Border;
            var options = IdlMarshal.Argument(args, 2);
            if (options.IsUndefined || options.IsNull)
            {
                return;
            }

            if (!options.IsObject)
            {
                throw new JsThrow(realm.NewTypeError($"{method}: options must be an object"));
            }

            _fromBox = BoxOption(realm, options.AsObject, "fromBox", method);
            _toBox = BoxOption(realm, options.AsObject, "toBox", method);
        }

        public GeometryPoint Convert(double x, double y)
        {
            var host = WindowBinding.LayoutHostForRealm(_realm);
            if (host is null || !host.TryConvertPoint(_from, _fromBox, _to, _toBox, x, y, out var point))
            {
                throw DomExceptionBinding.Throw(_realm, "NotFoundError", $"{_method}: a node has no box");
            }

            return point;
        }

        public JsValue Quad((double X, double Y) p1, (double X, double Y) p2, (double X, double Y) p3, (double X, double Y) p4)
        {
            var q1 = Convert(p1.X, p1.Y);
            var q2 = Convert(p2.X, p2.Y);
            var q3 = Convert(p3.X, p3.Y);
            var q4 = Convert(p4.X, p4.Y);
            GeometryBindings.InstallWindow(_realm);
            return IdlInterfaces.Wrap(_realm, Starling.Css.Geometry.DomQuad.FromPoints(Point(q1), Point(q2), Point(q3), Point(q4)));

            static Starling.Css.Geometry.DomPoint Point(GeometryPoint p) => new(p.X, p.Y, 0, 1);
        }
    }

    private static QuadBox BoxOption(JsRealm realm, JsObject options, string name, string method)
    {
        var value = AbstractOperations.Get(realm.ActiveVm, options, name);
        return value.IsUndefined ? QuadBox.Border : IdlMarshal.ToDomString(realm, value) switch
        {
            "margin" => QuadBox.Margin,
            "border" => QuadBox.Border,
            "padding" => QuadBox.Padding,
            "content" => QuadBox.Content,
            var other => throw new JsThrow(realm.NewTypeError($"{method}: '{other}' is not a valid CSSBoxType")),
        };
    }

    // One DOMQuad per box fragment, after transforms.
    private static JsValue GetBoxQuads(JsRealm realm, Node self, JsValue[] args)
    {
        var edge = QuadBox.Border;
        Node? relativeTo = null;
        var options = IdlMarshal.Argument(args, 0);
        if (!options.IsUndefined && !options.IsNull)
        {
            if (!options.IsObject)
            {
                throw new JsThrow(realm.NewTypeError("getBoxQuads: options must be an object"));
            }

            var box = AbstractOperations.Get(realm.ActiveVm, options.AsObject, "box");
            if (!box.IsUndefined)
            {
                edge = IdlMarshal.ToDomString(realm, box) switch
                {
                    "margin" => QuadBox.Margin,
                    "border" => QuadBox.Border,
                    "padding" => QuadBox.Padding,
                    "content" => QuadBox.Content,
                    var other => throw new JsThrow(realm.NewTypeError($"getBoxQuads: '{other}' is not a valid CSSBoxType")),
                };
            }

            var relative = AbstractOperations.Get(realm.ActiveVm, options.AsObject, "relativeTo");
            if (!relative.IsUndefined)
            {
                relativeTo = DomWrappers.UnwrapNode(relative) is { } node and (Element or Text or Document)
                    ? node
                    : throw new JsThrow(realm.NewTypeError("getBoxQuads: relativeTo must be a Text, Element or Document"));
            }
        }

        var quads = new List<GeometryQuad>();
        WindowBinding.LayoutHostForRealm(realm)?.GetBoxQuads(self, edge, relativeTo, quads);
        GeometryBindings.InstallWindow(realm);
        var items = new List<JsValue>(quads.Count);
        foreach (var q in quads)
        {
            items.Add(IdlInterfaces.Wrap(realm, Starling.Css.Geometry.DomQuad.FromPoints(Point(q.P1), Point(q.P2), Point(q.P3), Point(q.P4))));
        }

        return NodeBindings.MakeArray(realm, items);

        static Starling.Css.Geometry.DomPoint Point(GeometryPoint p) => new(p.X, p.Y, 0, 1);
    }

    private static partial JsValue ElementScrollWidth(JsRealm realm, Element self, JsObject wrapper) => Long(ElementScrolling.Size(WindowBinding.LayoutHostForRealm(realm), self, false));
    private static partial JsValue ElementScrollHeight(JsRealm realm, Element self, JsObject wrapper) => Long(ElementScrolling.Size(WindowBinding.LayoutHostForRealm(realm), self, true));
    private static partial JsValue GetElementScrollLeft(JsRealm realm, Element self, JsObject wrapper) => JsValue.Number(ElementScrolling.ReadOffset(WindowBinding.LayoutHostForRealm(realm), self, false));
    private static partial JsValue GetElementScrollTop(JsRealm realm, Element self, JsObject wrapper) => JsValue.Number(ElementScrolling.ReadOffset(WindowBinding.LayoutHostForRealm(realm), self, true));
    private static partial void SetElementScrollLeft(JsRealm realm, Element self, JsObject wrapper, JsValue value) => ElementScrolling.WriteOffset(WindowBinding.LayoutHostForRealm(realm), self, false, JsValue.ToNumber(value));
    private static partial void SetElementScrollTop(JsRealm realm, Element self, JsObject wrapper, JsValue value) => ElementScrolling.WriteOffset(WindowBinding.LayoutHostForRealm(realm), self, true, JsValue.ToNumber(value));

    private static partial JsValue ElementScroll(JsRealm realm, Element self, JsValue[] args) => NodeBindings.ScrollElementTo(realm, self, args, false);
    private static partial JsValue ElementScrollTo(JsRealm realm, Element self, JsValue[] args) => NodeBindings.ScrollElementTo(realm, self, args, false);
    private static partial JsValue ElementScrollBy(JsRealm realm, Element self, JsValue[] args) => NodeBindings.ScrollElementTo(realm, self, args, true);
    private static partial JsValue ElementScrollIntoView(JsRealm realm, Element self, JsValue[] args) => NodeBindings.ScrollIntoView(realm, self, args);

    private static partial JsValue DocumentAll(JsRealm realm, Document self, JsObject wrapper) => IdlInterfaces.Wrap(realm, self.All);

    // HTML §16.3.4: clear(), captureEvents() and releaseEvents() must do nothing.
    private static partial JsValue DocumentClear(JsRealm realm, Document self, JsObject wrapper) => JsValue.Undefined;
    private static partial JsValue DocumentCaptureEvents(JsRealm realm, Document self, JsObject wrapper) => JsValue.Undefined;
    private static partial JsValue DocumentReleaseEvents(JsRealm realm, Document self, JsObject wrapper) => JsValue.Undefined;

    // execCommand draft §"Methods to query and execute commands". The editor runs the command;
    // insertHTML markup is parsed here because Starling.Dom cannot reach the HTML parser. Script
    // listeners run inside this call, so events dispatch directly. [Trusted Types] the insertHTML
    // value is a TrustedHTML sink, so it is read before the string conversion.
    private static partial JsValue DocumentExecCommand(JsRealm realm, Document self, JsValue[] args)
    {
        var commandId = IdlMarshal.RequireString(realm, args, 0, "execCommand", 1);
        _ = JsValue.ToBoolean(IdlMarshal.Argument(args, 1));
        if (ClipboardCommand(commandId) is { } clipboardAction)
        {
            return JsValue.Boolean(ExecClipboardCommand(realm, self, clipboardAction));
        }

        var rawValue = IdlMarshal.Argument(args, 2);
        if (rawValue.IsUndefined)
        {
            rawValue = JsValue.String("");
        }

        var value = string.Equals(commandId, "insertHTML", StringComparison.OrdinalIgnoreCase)
            ? TrustedTypeSinks.Html(realm, rawValue, "Document execCommand")
            : IdlMarshal.ToDomString(realm, rawValue);
        return JsValue.Boolean(self.Editor.ExecCommand(commandId, value, ParseEditingFragment, static (target, @event) => target.DispatchEvent(@event)));
    }

    // copy and cut run with transient activation, as a user's copy and cut do. paste never runs for page
    // script, as in Chrome and Firefox.
    private static bool ExecClipboardCommand(JsRealm realm, Document document, ClipboardAction action)
    {
        if (action == ClipboardAction.Paste || !WindowBinding.HasTransientActivation(realm)
            || WindowBinding.NavigatorFor(realm) is not { } navigator)
        {
            return false;
        }

        EditingClipboard.Run(document, action, navigator.Clipboard.Store, EditOrigin.Script, static (target, @event) => target.DispatchEvent(@event));
        return true;
    }

    private static ClipboardAction? ClipboardCommand(string commandId) => commandId.ToLowerInvariant() switch
    {
        "copy" => ClipboardAction.Copy,
        "cut" => ClipboardAction.Cut,
        "paste" => ClipboardAction.Paste,
        _ => null,
    };

    internal static DocumentFragment ParseEditingFragment(Element context, string markup) =>
        HtmlTreeBuilder.ParseFragment(markup, context, context.OwnerDocument!, scriptingEnabled: false, allowDeclarativeShadowRoots: false, allowContentPatching: true);

    private static partial JsValue DocumentQueryCommandEnabled(JsRealm realm, Document self, JsObject wrapper, string commandId) =>
        JsValue.Boolean(self.Editor.QueryCommandEnabled(commandId));
    private static partial JsValue DocumentQueryCommandIndeterm(JsRealm realm, Document self, JsObject wrapper, string commandId) =>
        JsValue.Boolean(self.Editor.QueryCommandIndeterm(commandId));
    private static partial JsValue DocumentQueryCommandState(JsRealm realm, Document self, JsObject wrapper, string commandId) =>
        JsValue.Boolean(self.Editor.QueryCommandState(commandId));
    private static partial JsValue DocumentQueryCommandSupported(JsRealm realm, Document self, JsObject wrapper, string commandId) =>
        JsValue.Boolean(Editor.QueryCommandSupported(commandId) || ClipboardCommand(commandId) is not null);
    private static partial JsValue DocumentQueryCommandValue(JsRealm realm, Document self, JsObject wrapper, string commandId) =>
        JsValue.String(self.Editor.QueryCommandValue(commandId));
}
