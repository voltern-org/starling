// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common.Image;
using Starling.Dom.Svg;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Dom;

// An image response to an object or embed request keeps its own destination,
// policy checks and lifetime. It is never an img request or a child navigable.
internal static class HtmlEmbeddedImages
{
    internal delegate ImageSource? Decode(Element element, StarlingUrl url, ReadOnlyMemory<byte> bytes);

    private static readonly ConditionalWeakTable<Document, Decode> Decoders = new();
    private static readonly ConditionalWeakTable<Element, ImageSource> Images = new();
    private static readonly ConditionalWeakTable<Element, SvgSize> Sizes = new();
    private static readonly ConditionalWeakTable<Document, SvgSize> ObjectViewports = new();

    private sealed record SvgSize(NaturalSize Natural);

    // The SVG remains a document. Expose only its intrinsic dimensions to
    // layout, never a reference to its potentially cross-origin root.
    internal static bool SetSvgSize(Element element, Document? document)
    {
        if (document is not { ContentType: "image/svg+xml", DocumentElement: { LocalName: "svg", Namespace: SvgElement.SvgNamespace } root })
        {
            return Sizes.Remove(element);
        }

        var viewBox = SvgViewport.ViewBox(root.GetAttributeNS(null, "viewBox"));
        var natural = NaturalSize.Partial(SvgViewport.AbsoluteLength(root.GetAttributeNS(null, "width")),
            SvgViewport.AbsoluteLength(root.GetAttributeNS(null, "height")),
            viewBox is { } rect ? rect.Width / rect.Height : null);
        var size = new SvgSize(natural);
        Sizes.AddOrUpdate(element, size);
        ObjectViewports.AddOrUpdate(document, size);
        return true;
    }

    internal static bool UsesObjectViewport(Document document) => ObjectViewports.TryGetValue(document, out _);

    internal static NaturalSize? SvgDimensions(Element element) =>
        element.ShowsEmbeddedDocument && Sizes.TryGetValue(element, out var size) ? size.Natural : null;

    internal static void Attach(Document document, Decode? decoder)
    {
        if (decoder is null)
        {
            Decoders.Remove(document);
        }
        else
        {
            Decoders.AddOrUpdate(document, decoder);
        }
    }

    internal static ImageSource? Current(Element element) =>
        element.LocalName is "object" or "embed" && Images.TryGetValue(element, out var image) ? image : null;

    internal static bool TryShow(Element element, StarlingUrl url, ReadOnlyMemory<byte> bytes)
    {
        if (element.OwnerDocument is not { } document || !Decoders.TryGetValue(document, out var decode)
            || decode(element, url, bytes) is not { } image)
        {
            return false;
        }
        Images.AddOrUpdate(element, image);
        element.EmbeddedContentChanged();
        return true;
    }

    internal static void Clear(Element element)
    {
        if (Images.Remove(element))
        {
            element.EmbeddedContentChanged();
        }
    }
}
