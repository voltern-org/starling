// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Dom.Svg;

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
    private readonly PixelBudget? _pageBudget;
    private readonly Lock _drawLock = new();
    private readonly bool _embedded;
    private readonly bool _retained;
    private SvgImage? _imageElementView;
    private SvgImage? _snapshot;
    private int _pins;

    private SvgImage(SvgNode.OuterSvg root, ISvgReferences refs, CssColor? currentColor, PixelBudget? budget, bool retained = false)
        : base(budget)
    {
        Root = root;
        Refs = refs;
        _pageBudget = budget;
        _retained = retained;
        Measure(currentColor);
    }

    // SVG 2 §12.3: the image element already fitted the viewport. An HTML img
    // sharing the resource still needs the root's fit and its own raster cache.
    private SvgImage(SvgImage source) : this(source.Root, source.Refs, source.CurrentColor, source._pageBudget)
    {
        _drawLock = source._drawLock;
        _embedded = true;
    }

    internal SvgImage ForImageElement() => _imageElementView ??= new SvgImage(this);

    /// <inheritdoc/>
    public override NaturalSize Natural => _natural;

    /// <inheritdoc/>
    public override long ByteSize => _byteSize;

    internal SvgNode.OuterSvg Root { get; private set; }

    internal ISvgReferences Refs { get; private set; }

    internal CssColor? CurrentColor { get; private set; }

    /// <summary>The style the root inherits: the initial values with <c>currentColor</c>.</summary>
    internal SvgStyle RootStyle => _rootStyle;

    internal (double X, double Y, double Width, double Height)? ViewBox { get; private set; }

    /// <summary>True once a reference of this inline svg reached a node of another svg.</summary>
    internal bool ReachesOtherSvgs { get; set; }

    /// <summary>The <see cref="InlineSvgScene"/> version this image last drew from.</summary>
    internal int SceneVersion { get; private set; }

    internal ImageVersion Version { get; private set; } = ImageVersion.Create();

    internal SvgImage SnapshotForPaint()
    {
        if (Root.Element is null)
        {
            return this;
        }

        if (_snapshot is null)
        {
            var (root, references) = DrawReferences.Capture(Root, Refs);
            // The scene holds one pin while this revision is current.
            _snapshot = new SvgImage(root, references, CurrentColor, _pageBudget, _retained) { Version = Version, _pins = 1 };
        }

        return _snapshot;
    }

    internal IDisposable? Pin()
    {
        if (Refs is not DrawReferences)
        {
            return null;
        }

        Interlocked.Increment(ref _pins);
        return new PinLease(this);
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _pins) == 0)
        {
            DropRasters();
            ((DrawReferences)Refs).Dispose();
        }
    }

    private sealed class PinLease(SvgImage image) : IDisposable
    {
        public void Dispose() => image.Release();
    }

    private sealed class DrawReferences : ISvgReferences, IDisposable
    {
        private readonly Dictionary<string, SvgNode?> _targets = new(StringComparer.Ordinal);
        private readonly List<DecodedImage> _frames = [];

        public void Dispose()
        {
            foreach (var frame in _frames)
            {
                frame.Dispose();
            }
        }

        public SvgNode? ElementById(string id) => _targets.GetValueOrDefault(id);

        public SvgNode.PaintServer? PaintServerById(string id) => ElementById(id) as SvgNode.PaintServer;

        // Resolve through the document once, while the scene can still sync
        // unlaid roots and record dependencies. Preserve identity across cycles.
        public static (SvgNode.OuterSvg Root, DrawReferences References) Capture(SvgNode.OuterSvg root, ISvgReferences live)
        {
            var references = new DrawReferences();
            var copies = new Dictionary<SvgNode, SvgNode>();
            var pending = new Queue<SvgNode>();
            var result = (SvgNode.OuterSvg)Copy(root);
            while (pending.TryDequeue(out var node))
            {
                var copy = copies[node];
                foreach (var child in node.Children)
                {
                    copy.AddChild(Copy(child));
                }

                Resolve(node.ClipPathRef);
                Resolve(node.MaskRef);
                Resolve(node.FilterRef);
                Resolve(node.Declared.MarkerStart.Id);
                Resolve(node.Declared.MarkerMid.Id);
                Resolve(node.Declared.MarkerEnd.Id);
                Resolve((node.Declared.Fill as SvgPaintValue.Server)?.Id);
                Resolve((node.Declared.Stroke as SvgPaintValue.Server)?.Id);
                Resolve((node as SvgNode.Use)?.Href);
                Resolve((node as SvgNode.PaintServer.Gradient)?.Href);
            }

            return (result, references);

            SvgNode Copy(SvgNode node)
            {
                if (!copies.TryGetValue(node, out var copy))
                {
                    copy = node.CopyForDraw();
                    if (copy is SvgNode.Image { Source: DecodedImage raster } image)
                    {
                        // A queued frame must survive replacement of the document's current image.
                        var retained = raster.Retain();
                        references._frames.Add(retained);
                        image.Source = retained;
                    }

                    copies.Add(node, copy);
                    pending.Enqueue(node);
                }

                return copy;
            }

            void Resolve(string? id)
            {
                if (id is not null && references._targets.TryAdd(id, null) && live.ElementById(id) is { } target)
                {
                    references._targets[id] = Copy(target);
                }
            }
        }
    }

    /// <summary>An image over a retained tree that <see cref="InlineSvgScene"/> updates.</summary>
    internal static SvgImage FromTree(SvgNode.OuterSvg root, ISvgReferences refs, CssColor? currentColor, PixelBudget? budget, int sceneVersion)
        => new(root, refs, currentColor, budget, retained: true) { SceneVersion = sceneVersion };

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
        Version = Version.Next();
        if (_snapshot is { } snapshot)
        {
            // Only recycle a cache after all plans that can draw it have finished.
            if (changed is not null && Volatile.Read(ref snapshot._pins) == 1)
            {
                ((DrawReferences)snapshot.Refs).Dispose();
                (snapshot.Root, snapshot.Refs) = DrawReferences.Capture(Root, Refs);
                snapshot.Refresh(currentColor, sceneVersion, changed);
            }
            else
            {
                _snapshot = null;
                snapshot.Release();
            }
        }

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
            _rootStyle = new SvgStyle { CurrentColor = ToImageSharpColor(currentColor) };
        }

        CurrentColor = currentColor;
        ViewBox = Root.ViewBox;
        _natural = NaturalSize.Partial(Root.Width, Root.Height, ViewBox is { } box ? box.Width / box.Height : null);

        // The page's image budget charges the raster at the default size, the one most uses draw.
        var (width, height) = _natural.Concrete(300, 150);
        _byteSize = (long)Math.Ceiling(width) * (long)Math.Ceiling(height) * 4;
    }

    private static Color ToImageSharpColor(CssColor? color)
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
    /// against: the view box, or for image resources one made from the
    /// natural size, through <c>preserveAspectRatio</c>. Without either, a user unit is
    /// <paramref name="scale"/> viewport units.
    /// </summary>
    internal (Matrix3x2 Transform, Vector2 Viewport) ViewportOf(float width, float height, float scale)
    {
        // SVG 2 §8.4. Resizing a live SVG viewport without a viewBox
        // preserves one CSS pixel per user unit and changes percentages.
        var box = ViewBox ?? (!_retained && _natural.Width is { } nw && _natural.Height is { } nh ? (0d, 0d, nw, nh) : null);
        if (box is { } b)
        {
            var (sx, sy, tx, ty) = SvgViewport.ViewBoxTransform(b, _embedded ? "none" : Root.PreserveAspectRatio, width, height);
            return (new Matrix3x2((float)sx, 0, 0, (float)sy, (float)tx, (float)ty), new Vector2((float)b.Width, (float)b.Height));
        }

        return (Matrix3x2.CreateScale(scale), new Vector2(width / scale, height / scale));
    }

    /// <summary>The root's user space size when it does not depend on the raster size, or null.</summary>
    internal Vector2? FixedViewport
        => ViewBox is { } box ? new Vector2((float)box.Width, (float)box.Height)
            : !_retained && _natural.Width is { } nw && _natural.Height is { } nh ? new Vector2((float)nw, (float)nh)
            : null;

    /// <summary>Resolves paths and compositing operations in image device pixels, without a bitmap.</summary>
    public IReadOnlyList<SvgDrawing> GetDrawing(int width, int height, float scale, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (!(scale > 0) || !float.IsFinite(scale))
        {
            throw new ArgumentOutOfRangeException(nameof(scale));
        }

        lock (_drawLock)
        {
            var (transform, viewport) = ViewportOf(width, height, scale);
            var context = new SvgRenderContext(Refs, viewport) { DeviceWidth = width, DeviceHeight = height, HostScale = scale };
            return new SvgRenderer.DrawingBuilder(context, cancellationToken).Build(Root, _rootStyle, transform);
        }
    }

    /// <summary>
    /// Draws the image into a <paramref name="width"/> x <paramref name="height"/>
    /// straight-alpha RGBA buffer. The view box maps onto the whole buffer.
    /// </summary>
    protected override void Render(Span<byte> rgba, int width, int height, float scale)
    {
        // Concurrent size misses share the nodes' path and style caches.
        lock (_drawLock)
        {
            DrawRaster(rgba, width, height, scale);
        }
    }

    private void DrawRaster(Span<byte> rgba, int width, int height, float scale)
    {
        var (viewportTransform, viewport) = ViewportOf(width, height, scale);
        var ctx = new SvgRenderContext(Refs, viewport)
        {
            DeviceWidth = width,
            DeviceHeight = height,
            HostScale = scale,
        };

        // The canvas's Save replaces its transform rather than composing it, so the renderer passes full matrices down.
        using var raster = new Image<Rgba32>(width, height, new Rgba32(0, 0, 0, 0));
        raster.Mutate(imageCtx => imageCtx.Paint(canvas => SvgRenderer.Draw(canvas, Root, _rootStyle, viewportTransform, ctx)));
        foreach (var disposable in ctx.Pending)
        {
            disposable.Dispose();
        }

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
        using var region = new Image<Rgba32>(regionWidth, regionHeight, new Rgba32(0, 0, 0, 0));
        region.Mutate(imageCtx => imageCtx.Paint(canvas => SvgRenderer.Draw(canvas, Root, _rootStyle, transform, ctx)));
        foreach (var disposable in ctx.Pending)
        {
            disposable.Dispose();
        }

        if (ctx.NeedsFullDraw)
        {
            return false;
        }

        var pixels = new byte[regionWidth * regionHeight * 4];
        region.CopyPixelDataTo(pixels);
        var row = regionWidth * 4;
        for (var y = 0; y < regionHeight; y++)
        {
            pixels.AsSpan(y * row, row).CopyTo(rgba.Slice((((y0 + y) * width) + x0) * 4, row));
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

        var (transform, localSize) = SvgRenderer.ChainTransform(node, Matrix3x2.Identity, viewport);
        return SvgRenderer.ObjectBoundingBox(node, localSize, depth: 0) is { } bounds
            ? SvgRenderer.TransformBounds(SvgRenderer.Pad(bounds, pad), transform)
            : RectangleF.Empty;
    }
}
