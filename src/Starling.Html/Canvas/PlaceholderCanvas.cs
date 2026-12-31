// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Dom;

namespace Starling.Html.Canvas;

/// <summary>HTML §4.12.5.3. The last OffscreenCanvas frame displayed by a canvas element.</summary>
public sealed class PlaceholderCanvas : ICanvasElementContext
{
    private readonly Element _element;
    private readonly PixelScope _pixels;
    private readonly Action<Action> _post;
    private readonly Lock _gate = new();
    private Frame? _pending;
    private PixelLease<DecodedImage>? _image;

    private PlaceholderCanvas(Element element, PixelScope pixels, Action<Action> post, (int Width, int Height) size)
    {
        _element = element;
        _pixels = pixels;
        _post = post;
        OutputSize = size;
    }

    public bool IsPlaceholder => true;
    public bool OriginClean { get; private set; } = true;
    public (int Width, int Height)? OutputSize { get; private set; }
    public DecodedImage? Snapshot() => _image?.Pixels;

    // The placeholder's dimensions come only from the producer's bitmap.
    public void ResetToSizeAttributes()
    {
    }

    /// <summary>Replaces the element's unused context with a placeholder.</summary>
    public static OffscreenCanvas TransferControl(Element element, CanvasHost host, Action<Action> post)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(post);
        var size = CanvasRenderingContext2D.SizeOf(element);
        var context = new PlaceholderCanvas(element, host.Pixels, post, size);
        if (CanvasElements.Bind(element, context) != context)
        {
            throw DomException.Create("InvalidStateError", "The canvas already has a context or placeholder.");
        }

        var surface = new OffscreenCanvas(host, size.Width, size.Height)
        {
            FilterDocument = element.OwnerDocument,
            InheritedLanguage = LanguageOf(element),
            InheritedRightToLeft = HtmlDirectionality.IsRightToLeft(element),
        };
        surface.AttachPlaceholder(new WeakReference<ICanvasElementContext>(context), post);
        return surface;
    }

    private static string LanguageOf(Element element)
    {
        for (Element? node = element; node is not null; node = node.ParentNode is ShadowRoot shadow ? shadow.Host : node.ParentNode as Element)
        {
            if (node.GetAttribute("lang") is { } lang)
            {
                return lang;
            }
        }

        return "";
    }

    // The producer may run in a dedicated worker. Only the placeholder's
    // event loop touches the element, and a faster producer replaces the
    // pending frame instead of queueing one bitmap per draw.
    internal void Present((int Width, int Height) size, DecodedImage? image, bool originClean)
    {
        bool queue;
        lock (_gate)
        {
            queue = _pending is null;
            _pending = new Frame(size, image, originClean);
        }

        if (queue)
        {
            _post(Display);
        }
    }

    private void Display()
    {
        Frame frame;
        lock (_gate)
        {
            frame = _pending!;
            _pending = null;
        }

        _image?.Release();
        _image = frame.Image is { } image ? _pixels.TryLease(image, image.ByteSize) : null;
        OriginClean = frame.OriginClean;
        if (OutputSize != frame.Size)
        {
            OutputSize = frame.Size;
            CanvasElements.NoteOutputSizeChanged(_element);
        }

        CanvasElements.NoteContentChanged(_element);
    }

    private sealed record Frame((int Width, int Height) Size, DecodedImage? Image, bool OriginClean);
}
