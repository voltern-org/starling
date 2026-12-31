// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common.Canvas;
using Starling.Common.Image;

namespace Starling.Dom;

/// <summary>A decoded image that a canvas can draw.</summary>
/// <param name="Image">The raster or vector image.</param>
/// <param name="OriginClean">False when the image came from another origin,
/// which makes the canvas unreadable once it is drawn.</param>
public sealed record CanvasImage(ImageSource Image, bool OriginClean);

/// <summary>The state of an <c>&lt;img&gt;</c> as a canvas image source
/// (HTML §4.12.5.1.15 "check the usability of the image argument").</summary>
public abstract record CanvasImageState
{
    private CanvasImageState()
    {
    }

    /// <summary>The image is decoded and drawable.</summary>
    /// <param name="Image">The decoded image.</param>
    public sealed record Available(CanvasImage Image) : CanvasImageState;

    /// <summary>The image is still loading. Drawing it does nothing.</summary>
    public sealed record Pending : CanvasImageState;

    /// <summary>The image has no source or failed to load or decode. Drawing
    /// it throws <c>InvalidStateError</c>.</summary>
    public sealed record Broken : CanvasImageState;
}

/// <summary>The computed style of a canvas element that its context resolves
/// <c>currentcolor</c>, relative font sizes and <c>direction: inherit</c> against.</summary>
/// <param name="Color">The computed <c>color</c>.</param>
/// <param name="FontSizePx">The computed <c>font-size</c>.</param>
/// <param name="RootFontSizePx">The computed <c>font-size</c> of the root element.</param>
/// <param name="RightToLeft">True when the computed <c>direction</c> is <c>rtl</c>.</param>
public sealed record CanvasElementStyle(CanvasColor Color, double FontSizePx, double RootFontSizePx, bool RightToLeft)
{
    /// <summary>The CSS representation preserves primaries beyond 8-bit sRGB.</summary>
    internal string? ColorText { get; init; }

    internal bool UsesDarkColorScheme { get; init; }

    internal double FontWeight { get; init; } = 400;
}

/// <summary>Resolves live SVG references before each draw. A missing target disables the whole list.</summary>
public sealed record CanvasDocumentFilter(string Text, Func<Document, CanvasFilter?> Resolve) : CanvasFilter(Text);

/// <summary>What a page host gives its canvases: the rasterizer and a way to
/// find the decoded image of an <c>&lt;img&gt;</c> element.</summary>
/// <param name="Rasterizer">Draws every canvas of the page.</param>
/// <param name="ResolveImage">Gives the state of an <c>&lt;img&gt;</c> that has a source.</param>
/// <param name="Pixels">Charges every bitmap, image bitmap, pattern and image
/// data that script can reach to the page's pixel budget.</param>
public sealed record CanvasHost(ICanvasRasterizer Rasterizer, Func<Element, CanvasImageState> ResolveImage, PixelScope Pixels)
{
    /// <summary>Gives the computed style of a connected canvas element, or null
    /// when the host has none for it. Null for a host without styles: its
    /// canvases resolve like canvases that are not connected.</summary>
    public Func<Element, CanvasElementStyle?>? StyleOf { get; init; }

    internal Func<Element, string, double?>? LengthUnitOf { get; init; }

    // A worker has a separate font source even when its canvases draw
    // against the same pixel budget as its creator.
    internal Func<Document, (ICanvasRasterizer Rasterizer, IDisposable Lifetime)>? CreateWorkerRasterizer { get; init; }

    /// <summary>Decodes encoded image bytes, or gives null for bytes that are
    /// not a supported image. Null for a host that decodes nothing.</summary>
    public Func<ReadOnlyMemory<byte>, DecodedImage?>? DecodeImage { get; init; }

    /// <summary>True when ending the realm ends <see cref="Pixels"/>. False for a
    /// host that paints the document after its realm ends: that host ends
    /// <see cref="Pixels"/> itself, after the last paint.</summary>
    public bool PixelsEndWithRealm { get; init; } = true;
}

/// <summary>The rendering context bound to a <c>&lt;canvas&gt;</c> element,
/// as layout, paint and the DOM need it.</summary>
public interface ICanvasElementContext
{
    /// <summary>False for content that script may draw but cannot read back.</summary>
    bool OriginClean => true;

    /// <summary>Whether an OffscreenCanvas controls the element's bitmap.</summary>
    bool IsPlaceholder => false;

    /// <summary>Natural dimensions when they do not follow the content attributes.</summary>
    (int Width, int Height)? OutputSize => null;

    /// <summary>The bitmap to paint as the element's replaced content, or null
    /// while it is transparent black.</summary>
    DecodedImage? Snapshot();

    /// <summary>HTML §4.12.5: a write to the <c>width</c> or <c>height</c>
    /// content attribute resets the bitmap and the context state, even when the
    /// value does not change.</summary>
    void ResetToSizeAttributes();
}

/// <summary>
/// Binds <c>&lt;canvas&gt;</c> elements to their rendering contexts and counts
/// bitmap changes per document, so a host can tell when a frame is stale.
/// </summary>
public static class CanvasElements
{
    private static readonly ConditionalWeakTable<Element, ICanvasElementContext> Contexts = [];
    private static readonly ConditionalWeakTable<Document, StrongBox<int>> Versions = [];

    public static bool IsCanvas(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element.LocalName == "canvas" && element.Namespace == Element.HtmlNamespace;
    }

    /// <summary>HTML §4.12.5. The width and height attributes use the
    /// integer parsing rules even when they contain suffixes or units.</summary>
    public static (int Width, int Height) AttributeSize(Element element) =>
        ((int)ReflectedAttributes.GetUnsignedLong(element, "width", 300),
         (int)ReflectedAttributes.GetUnsignedLong(element, "height", 150));

    public static ICanvasElementContext? ContextOf(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return Contexts.TryGetValue(element, out var context) ? context : null;
    }

    /// <summary>Binds <paramref name="context"/> to the element. An element keeps
    /// its first context for life.</summary>
    public static ICanvasElementContext Bind(Element element, ICanvasElementContext context)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(context);
        return Contexts.GetValue(element, _ => context);
    }

    /// <summary>The bitmap of the element's context, or null when it has none
    /// or the bitmap is transparent black.</summary>
    public static DecodedImage? Snapshot(Element element) => ContextOf(element)?.Snapshot();

    /// <summary>Advances whenever a canvas bitmap of the document changes.</summary>
    public static int ContentVersion(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Versions.TryGetValue(document, out var version) ? version.Value : 0;
    }

    /// <summary>Records that the bitmap of <paramref name="element"/> changed.</summary>
    public static void NoteContentChanged(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (element.OwnerDocument is { } document)
        {
            Versions.GetValue(document, static _ => new StrongBox<int>()).Value++;
        }
    }

    /// <summary>Rebuilds the replaced box when the context supplies new
    /// natural dimensions without an attribute change.</summary>
    public static void NoteOutputSizeChanged(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (element.IsConnected && element.OwnerDocument is { } document)
        {
            document.BumpLayoutInvalidationVersion();
            document.RecordLayoutMutation(element, LayoutChangeKind.LayoutRelevantAttr);
        }
    }

    internal static void SizeAttributeChanged(Element element)
    {
        if (ContextOf(element) is { } context)
        {
            context.ResetToSizeAttributes();
            NoteContentChanged(element);
        }
    }
}
