// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Html;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class RangeBindings
{
    // The tentative interface is not in the WebRef snapshot used by IdlGen.
    internal static void InstallOpaqueRange(JsRealm realm)
    {
        if (!IdlInterfaces.TryBeginGroup(realm, "OpaqueRange"))
        {
            return;
        }

        var prototype = IdlInterfaces.Define<OpaqueRange>(realm, "OpaqueRange", "AbstractRange");
        IdlInterfaces.Operation(realm, prototype, "disconnect", 0, (receiver, _) =>
        {
            IdlMarshal.Receiver<OpaqueRange>(realm, receiver, "OpaqueRange", "disconnect").Disconnect();
            return JsValue.Undefined;
        });
        IdlInterfaces.Operation(realm, prototype, "getClientRects", 0, (receiver, _) =>
        {
            var range = IdlMarshal.Receiver<OpaqueRange>(realm, receiver, "OpaqueRange", "getClientRects");
            return GeometryBindings.WrapRectList(realm, range.Collapsed ? [] : ValueRects(realm, range));
        });
        IdlInterfaces.Operation(realm, prototype, "getBoundingClientRect", 0, (receiver, _) =>
        {
            var range = IdlMarshal.Receiver<OpaqueRange>(realm, receiver, "OpaqueRange", "getBoundingClientRect");
            return Bounds(realm, ValueRects(realm, range));
        });

        foreach (var name in new[] { "HTMLInputElement", "HTMLTextAreaElement" })
        {
            IdlInterfaces.Operation(realm, IdlInterfaces.ExistingPrototype(realm, name), "createValueRange", 2, (receiver, args) =>
            {
                var element = IdlMarshal.ElementReceiver(realm, receiver, name, "createValueRange");
                IdlMarshal.RequireArguments(realm, args, 2, name, "createValueRange");
                var start = AbstractOperations.ToUint32(realm, args[0]);
                var end = AbstractOperations.ToUint32(realm, args[1]);
                return IdlInterfaces.Wrap(realm, OpaqueRange.Create(element, start, end));
            });
        }
    }

    private static List<ViewportRect> ValueRects(JsRealm realm, OpaqueRange range)
    {
        var rects = new List<ViewportRect>();
        if (range.Control is { IsConnected: true } control)
        {
            WindowBinding.LayoutHostForRealm(realm)?.GetValueClientRects(control, range.StartOffset, range.EndOffset, rects);
        }

        return rects;
    }

    // HTML §8.5.8: the options that the method makes run scripts, and a
    // Trusted Types default policy can change them.
    private static partial JsValue RangeCreateContextualFragment(JsRealm realm, DomRange self, JsValue[] args)
    {
        var start = self.StartContainer;
        var markup = TrustedParserOptions.CompliantLegacyInput(realm, TrustedTypeSinks.ToHtmlInput(realm, args[0]),
            start as Document ?? start.OwnerDocument, runScripts: true, "Range createContextualFragment");
        return IdlMarshal.Wrap<DocumentFragment>(realm, self.CreateContextualFragment(markup.Html, markup.Sanitizer, markup.RunScripts));
    }

    private static partial JsValue RangeGetClientRects(JsRealm realm, DomRange self, JsObject wrapper) =>
        GeometryBindings.WrapRectList(realm, ClientRects(WindowBinding.LayoutHostForRealm(realm), self));

    // CSSOM View §9: the union skips rects with a zero width or height unless
    // every rect has one, in which case the first rect is the answer.
    private static partial JsValue RangeGetBoundingClientRect(JsRealm realm, DomRange self, JsObject wrapper) =>
        Bounds(realm, ClientRects(WindowBinding.LayoutHostForRealm(realm), self));

    private static JsValue Bounds(JsRealm realm, List<ViewportRect> rects)
    {
        ViewportRect? union = null;
        foreach (var rect in rects)
        {
            if (rect.Width == 0 || rect.Height == 0)
            {
                continue;
            }

            union = union is { } u
                ? FromEdges(Math.Min(u.Left, rect.Left), Math.Min(u.Top, rect.Top), Math.Max(u.Right, rect.Right), Math.Max(u.Bottom, rect.Bottom))
                : rect;
        }

        var bounds = union ?? (rects.Count > 0 ? rects[0] : default);
        return GeometryBindings.WrapRect(realm, bounds);
    }

    private static ViewportRect FromEdges(double left, double top, double right, double bottom) =>
        new(left, top, right - left, bottom - top);

    /// <summary>CSSOM View §9 <c>Range.getClientRects</c>: in content order,
    /// the client rects of each selected element whose parent is not selected,
    /// and the line rects of the selected characters of each text node.</summary>
    private static List<ViewportRect> ClientRects(ILayoutHost? host, DomRange range)
    {
        var rects = new List<ViewportRect>();
        if (host is null || !range.StartContainer.IsConnected)
        {
            return rects;
        }

        var ancestor = range.CommonAncestorContainer;
        if (ancestor is Text text)
        {
            host.GetTextClientRects(text, range.StartOffset, range.EndOffset, rects);
        }
        else
        {
            Collect(host, range, ancestor, selected: false, rects);
        }

        return rects;
    }

    private static void Collect(ILayoutHost host, DomRange range, Node parent, bool selected, List<ViewportRect> rects)
    {
        for (var child = parent.FirstChild; child is not null; child = child.NextSibling)
        {
            var childSelected = selected || range.IsContainedInRange(child);
            if (child is Text text)
            {
                if (childSelected || ReferenceEquals(text, range.StartContainer) || ReferenceEquals(text, range.EndContainer))
                {
                    var start = ReferenceEquals(text, range.StartContainer) ? range.StartOffset : 0;
                    var end = ReferenceEquals(text, range.EndContainer) ? range.EndOffset : text.Data.Length;
                    host.GetTextClientRects(text, start, end, rects);
                }

                continue;
            }

            if (childSelected && !selected && child is Element element)
            {
                host.GetClientRects(element, rects);
            }

            // Only a selected node or an ancestor of a boundary can hold selected nodes.
            if (childSelected || child.Contains(range.StartContainer) || child.Contains(range.EndContainer))
            {
                Collect(host, range, child, childSelected, rects);
            }
        }
    }
}
