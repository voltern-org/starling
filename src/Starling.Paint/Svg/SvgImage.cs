// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using System.Runtime.InteropServices;
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Dom.Svg;
using Starling.Paint.Vello;

namespace Starling.Paint.Svg;

/// <summary>
/// An SVG render tree used as an image. It keeps the tree and draws it at
/// the size and device scale each use asks for.
/// </summary>
public sealed class SvgImage : VectorImage
{
    private NaturalSize _natural;
    private long _byteSize;
    private SvgStyle _rootStyle = new();

    private SvgImage(SvgNode.OuterSvg root, ISvgReferences refs, CssColor? currentColor, PixelBudget? budget)
        : base(budget)
    {
        Root = root;
        Refs = refs;
        Measure(currentColor);
    }

    /// <inheritdoc/>
    public override NaturalSize Natural => _natural;

    /// <inheritdoc/>
    public override long ByteSize => _byteSize;

    internal SvgNode.OuterSvg Root { get; }

    internal ISvgReferences Refs { get; }

    internal CssColor? CurrentColor { get; private set; }

    /// <summary>The style the root inherits: the initial values with <c>currentColor</c>.</summary>
    internal SvgStyle RootStyle => _rootStyle;

    internal (double X, double Y, double Width, double Height)? ViewBox { get; private set; }

    /// <summary>True once a reference of this inline svg reached a node of another svg.</summary>
    internal bool ReachesOtherSvgs { get; set; }

    /// <summary>The <see cref="InlineSvgScene"/> version this image last drew from.</summary>
    internal int SceneVersion { get; private set; }

    /// <summary>An image over a retained tree that <see cref="InlineSvgScene"/> updates.</summary>
    internal static SvgImage FromTree(SvgNode.OuterSvg root, ISvgReferences refs, CssColor? currentColor, PixelBudget? budget, int sceneVersion)
        => new(root, refs, currentColor, budget) { SceneVersion = sceneVersion };

    /// <summary>
    /// Takes in a change to the retained tree: the image measures itself
    /// again and draws again. <paramref name="changed"/>, in the root's user
    /// space, bounds every pixel the change can touch; the cached rasters
    /// redraw that region alone. Null redraws everything on next use.
    /// </summary>
    internal void Refresh(CssColor? currentColor, int sceneVersion, RectangleF? changed)
    {
        var sameFrame = Equals(CurrentColor, currentColor);
        var (viewBox, natural) = (ViewBox, _natural);
        Measure(currentColor);
        SceneVersion = sceneVersion;
        if (changed is { } region && sameFrame && ViewBox == viewBox && _natural == natural)
        {
            _changed = region;
            RepaintRasters();
            _changed = null;
        }
        else
        {
            DropRasters();
        }
    }

    // The region of the change being drawn, during RepaintRasters.
    private RectangleF? _changed;

    protected override bool RenderChange(Span<byte> rgba, int width, int height, float scale)
        => _changed is { } region && RenderRegion(rgba, width, height, scale, region);

    private void Measure(CssColor? currentColor)
    {
        if (!Equals(CurrentColor, currentColor) || _natural == default)
        {
            _rootStyle = new SvgStyle { CurrentColor = ToColor(currentColor) };
        }

        CurrentColor = currentColor;
        ViewBox = Root.ViewBox;
        _natural = NaturalSize.Partial(Root.Width, Root.Height, ViewBox is { } box ? box.Width / box.Height : null);

        // The page's image budget charges the raster at the default size, the one most uses draw.
        var (width, height) = _natural.Concrete(300, 150);
        _byteSize = (long)Math.Ceiling(width) * (long)Math.Ceiling(height) * 4;
    }

    private static Color ToColor(CssColor? color)
    {
        if (color is not { } c)
        {
            return Color.Black;
        }

        var srgb = c.ToSrgb();
        return Color.FromPixel(new Rgba32(srgb.R, srgb.G, srgb.B, srgb.A));
    }

    /// <summary>
    /// Parses SVG <paramref name="utf8"/> bytes. <paramref name="currentColor"/>
    /// resolves <c>currentColor</c>, opaque black when null.
    /// <paramref name="budget"/> charges each raster the image caches; null
    /// for an image no page owns.
    /// </summary>
    /// <exception cref="SvgDecodeException">The bytes are not well-formed XML or have no <c>svg</c> root.</exception>
    public static SvgImage Parse(ReadOnlySpan<byte> utf8, CssColor? currentColor, PixelBudget? budget)
        => ParseText(SvgImageDecoder.DecodeUtf8(utf8), currentColor, budget);

    /// <inheritdoc cref="Parse(ReadOnlySpan{byte}, CssColor?, PixelBudget?)"/>
    public static SvgImage ParseText(string svg, CssColor? currentColor, PixelBudget? budget)
    {
        ArgumentNullException.ThrowIfNull(svg);
        var tree = SvgMarkupTree.Build(SvgImageDecoder.ParseRoot(svg));
        return new SvgImage((SvgNode.OuterSvg)tree.Root, tree, currentColor, budget);
    }

    /// <summary>
    /// The map from the root's user space to a <paramref name="width"/> x
    /// <paramref name="height"/> viewport, and the size percentages resolve
    /// against: the view box, or one made from the natural size, through
    /// <c>preserveAspectRatio</c>. Without either, a user unit is
    /// <paramref name="scale"/> viewport units.
    /// </summary>
    internal (Matrix3x2 Transform, Vector2 Viewport) ViewportOf(float width, float height, float scale)
    {
        var box = ViewBox ?? (_natural.Width is { } nw && _natural.Height is { } nh ? (0d, 0d, nw, nh) : null);
        if (box is { } b)
        {
            var (sx, sy, tx, ty) = SvgViewport.ViewBoxTransform(b, Root.PreserveAspectRatio, width, height);
            return (new Matrix3x2((float)sx, 0, 0, (float)sy, (float)tx, (float)ty), new Vector2((float)b.Width, (float)b.Height));
        }

        return (Matrix3x2.CreateScale(scale), new Vector2(width / scale, height / scale));
    }

    /// <summary>The root's user space size when it does not depend on the raster size, or null.</summary>
    internal Vector2? FixedViewport
        => ViewBox is { } box ? new Vector2((float)box.Width, (float)box.Height)
            : _natural.Width is { } nw && _natural.Height is { } nh ? new Vector2((float)nw, (float)nh)
            : null;

    /// <summary>
    /// Draws the image into a <paramref name="width"/> x <paramref name="height"/>
    /// straight-alpha RGBA buffer. The view box maps onto the whole buffer.
    /// </summary>
    protected override void Render(Span<byte> rgba, int width, int height, float scale)
    {
        var (viewportTransform, viewport) = ViewportOf(width, height, scale);
        var ctx = new SvgRenderContext(Refs, viewport)
        {
            DeviceWidth = width,
            DeviceHeight = height,
            HostScale = scale,
        };

        // The canvas's Save replaces its transform rather than composing it, so the renderer passes full matrices down.
        using var raster = new RasterSurface(width, height);
        raster.Paint(canvas => SvgRenderer.Draw(canvas, Root, _rootStyle, viewportTransform, ctx));
        raster.CopyPixelDataTo(rgba);
    }

    /// <summary>
    /// Draws the part of the image that <paramref name="changed"/>, in the
    /// root's user space, bounds into <paramref name="rgba"/>, which holds
    /// the image as <see cref="Render"/> drew it before the change. Every
    /// shape that reaches the region draws again from a transparent region,
    /// so the result equals a full draw. False, with <paramref name="rgba"/>
    /// unspecified, when the region is most of the raster or the content
    /// there draws outside its shapes' bounds.
    /// </summary>
    private bool RenderRegion(Span<byte> rgba, int width, int height, float scale, RectangleF changed)
    {
        var (viewportTransform, viewport) = ViewportOf(width, height, scale);
        var device = SvgRenderer.TransformBounds(changed, viewportTransform);
        var x0 = Math.Max(0, (int)MathF.Floor(device.Left) - 1);
        var y0 = Math.Max(0, (int)MathF.Floor(device.Top) - 1);
        var x1 = Math.Min(width, (int)MathF.Ceiling(device.Right) + 1);
        var y1 = Math.Min(height, (int)MathF.Ceiling(device.Bottom) + 1);
        if (x1 <= x0 || y1 <= y0)
        {
            return true;
        }

        var (regionWidth, regionHeight) = (x1 - x0, y1 - y0);
        if ((long)regionWidth * regionHeight * 2 > (long)width * height)
        {
            return false;
        }

        var transform = viewportTransform * Matrix3x2.CreateTranslation(-x0, -y0);
        var ctx = new SvgRenderContext(Refs, viewport)
        {
            DeviceWidth = regionWidth,
            DeviceHeight = regionHeight,
            HostScale = scale,
            Cull = new RectangleF(0, 0, regionWidth, regionHeight),
            RootToDevice = transform,
        };
        using var region = new RasterSurface(regionWidth, regionHeight);
        region.Paint(canvas => SvgRenderer.Draw(canvas, Root, _rootStyle, transform, ctx));
        if (ctx.NeedsFullDraw)
        {
            return false;
        }

        for (var y = 0; y < regionHeight; y++)
        {
            var offset = (((y0 + y) * width) + x0) * 4;
            MemoryMarshal.AsBytes(region.Row(y)).CopyTo(rgba[offset..]);
        }

        return true;
    }

    /// <summary>
    /// The bounds of <paramref name="node"/>'s outline in the root's user
    /// space, padded by <paramref name="pad"/> of its own user units; empty
    /// when it has no geometry. Null when the image has no fixed user space.
    /// </summary>
    internal RectangleF? RootBounds(SvgNode node, float pad)
    {
        if (FixedViewport is not { } viewport)
        {
            return null;
        }

        var transform = SvgRenderer.ChainTransform(node, Matrix3x2.Identity, viewport);
        return SvgRenderer.ObjectBoundingBox(node, viewport, depth: 0) is { } bounds
            ? SvgRenderer.TransformBounds(SvgRenderer.Pad(bounds, pad), transform)
            : RectangleF.Empty;
    }
}
