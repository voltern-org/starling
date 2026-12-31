// SPDX-License-Identifier: Apache-2.0
using Starling.Codecs;
using Starling.Common.Image;
using Starling.Css.FontLoading;
using Starling.Dom;
using Starling.Net;
using Starling.Paint.Svg;
using Starling.Paint;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Engine;

/// <summary>The canvas host of one page: CPU rasterization with the page's
/// fonts, the page's fetched <c>&lt;img&gt;</c> images, and the pixel budget
/// they share.</summary>
internal static class EngineCanvasHost
{
    public static CanvasHost Create(RenderServices services, ImageFetcher images, FontFaceRegistry webFonts, Document document, FetchClient client)
    {
        var (documentUrl, documentOrigin, _, _, _) = client;
        return new CanvasHost(services.CreateCanvas(webFonts), element =>
            HtmlImageElements.HasRequests(element) ? RequestState(images, element)
            : images.TryResolve(element, out var resolved)
                ? new CanvasImageState.Available(new CanvasImage(
                    resolved.Source, element.OwnerDocument == document && IsSameOrigin(element, documentUrl, documentOrigin)))
                : images.HasFailed(element) ? new CanvasImageState.Broken() : new CanvasImageState.Pending(),
            new PixelScope(images.Pixels))
        {
            DecodeImage = DecodeOrNull,
            CreateWorkerRasterizer = worker =>
            {
                var fonts = new FontFaceRegistry();
                fonts.Track(worker.Fonts);
                return (services.CreateCanvas(fonts), fonts);
            },
        };
    }

    // HTML §4.12.5.1.15: the current request decides, and an opaque response taints.
    private static CanvasImageState RequestState(ImageFetcher images, Element image) =>
        HtmlImageElements.CurrentImage(image) is { } loaded
            ? new CanvasImageState.Available(new CanvasImage(loaded.Image, loaded.CorsSameOrigin))
            : HtmlImageElements.IsBroken(image) ? new CanvasImageState.Broken() : new CanvasImageState.Pending();

    private static DecodedImage? DecodeOrNull(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            return ImageFetcher.Decode(bytes, budget: null).PixelsAtConcreteSize(300, 150);
        }
        catch (Exception ex) when (ex is ImageDecodeException or SvgDecodeException)
        {
            return null;
        }
    }

    // An image of a document without image requests, such as a frame's:
    // it counts as same-origin only when it is in the page document, its src
    // is a data: URL or has the document's origin, and no srcset or <picture>
    // could have chosen another. Frames share this host but may have another origin.
    private static bool IsSameOrigin(Element image, StarlingUrl documentUrl, Origin documentOrigin)
    {
        if (image.HasAttribute("srcset") || image.ParentElement is { LocalName: "picture" } || image.GetAttribute("src") is not { } src)
        {
            return false;
        }

        if (UrlParser.Parse(src.Trim(), documentUrl) is not { IsOk: true } parsed)
        {
            return false;
        }

        return parsed.Value.IsData || Origin.Of(parsed.Value) == documentOrigin;
    }
}
