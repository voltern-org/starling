// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using Starling.Common.Image;
using Starling.Css.Transforms;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint.DisplayList;

namespace Starling.Paint;

/// <summary>The transform is the one in effect when the clip opened, relative to the current target.</summary>
public sealed record RenderClip(ClipShape Shape, Matrix2D Transform, RenderClip? Parent);

/// <summary>
/// A null item initializes a target: white for the viewport, transparent for layers.
/// A group push composites the completed layer. Bounds are in target CSS coordinates.
/// Reads start with the previous target version, followed by any layer and image inputs.
/// Backdrops read additional enclosing surfaces from innermost to outermost.
/// </summary>
public sealed record RenderPass(
    DisplayItem? Item, Rect Bounds, Matrix2D Transform, RenderClip? Clip,
    ImmutableArray<ImageVersion> Reads, ImageVersion Writes);

/// <summary>Keep the plan alive through submission and release it after the device finishes reading it.</summary>
public sealed partial class RenderPlan : IDisposable
{
    private readonly Sources _sources;
    private readonly int? _fontVersion;
    private int _disposed;

    public DisplayList.DisplayList List { get; }
    public Rect Viewport { get; }
    public float Scale { get; }
    public FontFaceRegistry? WebFonts { get; }
    public Rect? Damage { get; }
    public ImageVersion? DamageBase { get; }
    public ImageExtent Extent { get; }
    public IReadOnlyList<RenderPass> Passes { get; }
    public IReadOnlyDictionary<ImageVersion, ImageSource> Inputs { get; }

    public static RenderPlan Create(DisplayList.DisplayList list, Rect viewport, float scale,
        FontFaceRegistry? webFonts, Rect? damage, ImageVersion? damageBase)
    {
        ArgumentNullException.ThrowIfNull(list);
        if (!float.IsFinite(scale) || scale <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scale));
        }

        if (!double.IsFinite(viewport.X) || !double.IsFinite(viewport.Y))
        {
            throw new ArgumentOutOfRangeException(nameof(viewport));
        }

        var sources = new Sources();
        try
        {
            return new RenderPlan(list, viewport, scale, webFonts, damage, damageBase, sources);
        }
        catch
        {
            sources.Dispose();
            throw;
        }
    }

    private RenderPlan(DisplayList.DisplayList list, Rect viewport, float scale,
        FontFaceRegistry? webFonts, Rect? damage, ImageVersion? damageBase, Sources sources)
    {
        Viewport = viewport;
        Scale = scale;
        Extent = new ImageExtent(checked((int)Math.Ceiling(viewport.Width * scale)),
            checked((int)Math.Ceiling(viewport.Height * scale)));
        WebFonts = webFonts?.SnapshotForPaint();
        _fontVersion = webFonts?.Version;
        _sources = sources;

        var items = new DisplayItem[list.Items.Count];
        var incremental = damage is { Width: >= 0, Height: >= 0 } region && damageBase.HasValue
            && double.IsFinite(region.X) && double.IsFinite(region.Y)
            && double.IsFinite(region.Right) && double.IsFinite(region.Bottom);
        var blocking = webFonts is { HasBlockingFaces: true } ? webFonts : null;
        var count = 0;
        for (var i = 0; i < list.Items.Count; i++)
        {
            // Freeze visibility with the plan, not at raster time: a load can
            // finish after submission, and the retained list must keep the ink.
            var item = list.Items[i];
            if (blocking is not null)
            {
                switch (item)
                {
                    case DrawText text when blocking.BlocksInk(text.Font, text.Text):
                    case DrawTextShadow shadow when blocking.BlocksInk(shadow.Font, shadow.Text):
                    case DrawTextDecoration decoration when blocking.BlocksInk(decoration.Font, null):
                        continue;
                    case PushMask { Source: MaskSource.Glyphs glyphs } mask:
                        var runs = new List<ClipGlyphRun>(glyphs.Runs.Count);
                        foreach (var run in glyphs.Runs)
                        {
                            if (!blocking.BlocksInk(run.Font, run.Text))
                            {
                                runs.Add(run);
                            }
                        }

                        item = mask with { Source = new MaskSource.Glyphs(runs) };
                        break;
                }
            }

            items[count++] = sources.Freeze(item);
            // A changed pixel can affect a backdrop or plane outside the damage rectangle.
            incremental &= item is not (DrawBackdropFilter or PushPlane);
        }

        Array.Resize(ref items, count);
        List = new DisplayList.DisplayList(items);
        Damage = incremental ? damage : null;
        DamageBase = incremental ? damageBase : null;
        Passes = Build(items);
        Inputs = sources.Inputs;
    }

    /// <summary>Check every pass before acquiring a write target. The predicate must not draw.</summary>
    public void Preflight(Func<RenderPass, bool> supports)
    {
        ArgumentNullException.ThrowIfNull(supports);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (WebFonts?.Version != _fontVersion)
        {
            throw new InvalidOperationException("The plan's font registry changed.");
        }

        _sources.Validate(supports);
        foreach (var pass in Passes)
        {
            if (!supports(pass))
            {
                throw new NotSupportedException($"Unsupported render pass: {pass.Item?.GetType().Name ?? "clear"}.");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _sources.Dispose();
        }
    }

    private sealed class Surface(DisplayItem? group, Rect bounds, int start)
    {
        public DisplayItem? Group { get; } = group;
        public Rect Bounds = bounds;
        public int Start { get; } = start;
        public ImageVersion Version = ImageVersion.Create();
    }

    private ReadOnlyCollection<RenderPass> Build(DisplayItem[] items)
    {
        var passes = new List<RenderPass>(items.Length + 1);
        var scopes = new Stack<(DisplayItem Open, Matrix2D Transform, RenderClip? Clip)>();
        var surfaces = new Stack<Surface>();
        var planes = new Dictionary<PlaneLayer, Surface>();
        var transform = Matrix2D.Identity;
        RenderClip? clip = null;
        Begin(null, Viewport);
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            switch (item)
            {
                case PushTransform push:
                    scopes.Push((item, transform, clip));
                    transform = transform.Multiply(push.Matrix);
                    break;
                case PushClip box:
                    scopes.Push((item, transform, clip));
                    clip = new RenderClip(new ClipShape.RoundedBox(box.Bounds, box.Radii), transform, clip);
                    break;
                case PushClipPath path:
                    scopes.Push((item, transform, clip));
                    clip = new RenderClip(path.Shape, transform, clip);
                    break;
                case PushMask or PushFilter or PushBlendGroup or PushPlane:
                    scopes.Push((item, transform, clip));
                    Begin(item, item switch
                    {
                        PushMask mask => mask.Bounds,
                        PushFilter effect => effect.Bounds,
                        PushBlendGroup blend => blend.Bounds,
                        PushPlane plane => plane.Bounds,
                        _ => throw new InvalidOperationException(),
                    });
                    break;
                case PopTransform or PopClip or PopClipPath or PopMask or PopFilter or PopBlendGroup or PopPlane:
                    if (!scopes.TryPop(out var scope) || !Matches(scope.Open, item))
                    {
                        throw new ArgumentException($"Unmatched {item.GetType().Name} at {i}.", nameof(items));
                    }

                    transform = scope.Transform;
                    clip = scope.Clip;
                    if (item is PopMask or PopFilter or PopBlendGroup or PopPlane)
                    {
                        var layer = surfaces.Pop();
                        if (scope.Open is PushFilter filter)
                        {
                            var pad = FilterFunction.HaloPadding(filter.Filters);
                            var b = layer.Bounds;
                            layer.Bounds = new Rect(b.X - pad, b.Y - pad, b.Width + 2 * pad, b.Height + 2 * pad);
                        }

                        if (scope.Open is PushPlane { Layer: { } key })
                        {
                            if (planes.TryGetValue(key, out var shared))
                            {
                                passes.RemoveRange(layer.Start, passes.Count - layer.Start);
                                layer = shared;
                            }
                            else
                            {
                                planes.Add(key, layer);
                            }
                        }

                        passes[layer.Start] = passes[layer.Start] with { Bounds = layer.Bounds };
                        Draw(scope.Open, layer.Bounds, layer.Version);
                    }

                    break;
                default:
                    if (!DisplayItemBounds.TryGet(item, out var bounds))
                    {
                        throw new NotSupportedException(item.GetType().Name);
                    }

                    Draw(item, bounds, null);
                    break;
            }
        }

        if (scopes.Count != 0)
        {
            throw new ArgumentException($"Unclosed {scopes.Peek().Open.GetType().Name}.", nameof(items));
        }

        return passes.AsReadOnly();

        void Begin(DisplayItem? group, Rect bounds)
        {
            var surface = new Surface(group, bounds, passes.Count);
            surfaces.Push(surface);
            transform = Matrix2D.Identity;
            clip = null;
            passes.Add(new RenderPass(null, bounds, transform, clip, [], surface.Version));
        }

        void Draw(DisplayItem item, Rect local, ImageVersion? layer)
        {
            var target = surfaces.Peek();
            var matrix = TransformMatrix.FromAffine(transform);
            if (item is PushPlane plane)
            {
                matrix = matrix.Multiply(plane.Matrix);
                if (plane.Clip is { Bounds: var piece })
                {
                    var x = Math.Max(local.X, piece.X);
                    var y = Math.Max(local.Y, piece.Y);
                    local = new Rect(x, y, Math.Max(0, Math.Min(local.Right, piece.Right) - x),
                        Math.Max(0, Math.Min(local.Bottom, piece.Bottom) - y));
                }
            }

            if (!DisplayItemBounds.TryProjectBounds(local, matrix, out var bounds))
            {
                bounds = Viewport;
            }

            if (target.Group is not (null or PushMask))
            {
                var b = target.Bounds;
                var x = Math.Min(bounds.X, b.X);
                var y = Math.Min(bounds.Y, b.Y);
                target.Bounds = new Rect(x, y, Math.Max(bounds.Right, b.Right) - x, Math.Max(bounds.Bottom, b.Bottom) - y);
            }

            var previous = target.Version;
            target.Version = previous.Next();
            var input = _sources.InputFor(item);
            ImmutableArray<ImageVersion> reads = (layer, input) switch
            {
                ({ } l, { } s) => [previous, l, s],
                ({ } l, null) => [previous, l],
                (null, { } s) => [previous, s],
                _ => [previous],
            };
            if (item is DrawBackdropFilter backdrop)
            {
                var skip = backdrop.EnclosingOwnGroups;
                var layers = ImmutableArray.CreateBuilder<ImageVersion>();
                foreach (var surface in surfaces)
                {
                    layers.Add(surface == target ? previous : surface.Version);
                    if (surface.Group is PushPlane || (skip-- <= 0 && surface.Group is not PushBlendGroup { Mode: BlendMode.Normal, BackdropRoot: false }))
                    {
                        break;
                    }
                }

                reads = layers.ToImmutable();
            }

            passes.Add(new RenderPass(item, bounds, transform, clip, reads, target.Version));
        }
    }

    private static bool Matches(DisplayItem open, DisplayItem close) => (open, close) is
        (PushTransform, PopTransform) or (PushClip, PopClip) or (PushClipPath, PopClipPath)
        or (PushMask, PopMask) or (PushFilter, PopFilter) or (PushBlendGroup, PopBlendGroup) or (PushPlane, PopPlane);
}
