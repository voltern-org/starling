// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint;
using Starling.Paint.DisplayList;

namespace Starling.Engine;

internal sealed partial class BrowserGpuCompiler(bool transparent, IRenderDevice<BitmapView> fallback) : IRenderDevice<BrowserGpuFrame>
{
    private readonly GlyphMaskSource _glyphs = new();
    private const int MaxBytes = 128 * 1024 * 1024;
    private const int MaxCommands = 65536;

    internal static void CheckSize(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (width > 16384 || height > 16384 || (long)width * height * 4 > MaxBytes)
        {
            throw new NotSupportedException("GPU texture exceeds 16384 pixels per axis or 128 MiB.");
        }
    }

    public ValueTask<IFrameLease<BrowserGpuFrame>> SubmitAsync(RenderPlan plan, IFrameLease<BrowserGpuFrame>? previous,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CheckSize(plan.Extent.Width, plan.Extent.Height);
        plan.Preflight(static _ => true);
        var frame = new BrowserGpuFrame(plan.Extent);
        var builder = new Builder(frame, _glyphs, cancellationToken);
        if (previous != null)
        {
            builder.Import(previous.View);
        }

        try
        {
            builder.Compile(plan, transparent);
        }
        catch (NotSupportedException)
        {
            return RasterizeAsync(plan, cancellationToken);
        }

        return ValueTask.FromResult<IFrameLease<BrowserGpuFrame>>(Lease(plan, frame));
    }

    private async ValueTask<IFrameLease<BrowserGpuFrame>> RasterizeAsync(RenderPlan plan, CancellationToken cancellationToken)
    {
        // Replay the same snapshot in full. Neither the last GPU output nor a partial compile is a damage base.
        using var bitmap = await fallback.SubmitAsync(plan, null, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var frame = new BrowserGpuFrame(plan.Extent);
        new Builder(frame, _glyphs, cancellationToken).CopyBitmap(bitmap.View);
        return Lease(plan, frame);
    }

    private static FrameLease<BrowserGpuFrame> Lease(RenderPlan plan, BrowserGpuFrame frame)
    {
        var descriptor = new ImageDescriptor(ImageVersion.Create(), plan.Extent, plan.Scale);
        return FrameLease<BrowserGpuFrame>.Create(frame, descriptor,
            static () => { }, static _ => throw new NotSupportedException("GPU commands have no bitmap storage."));
    }

    private readonly record struct Surface(int Slot, Rect Area);

    private sealed partial class Builder(BrowserGpuFrame frame, GlyphMaskSource glyphs, CancellationToken cancellationToken)
    {
        private FontFaceRegistry? fonts;
        private float _scale;
        private readonly Dictionary<ImageVersion, BrowserSource> _images = [];
        private readonly Dictionary<ReadOnlyMemory<float>, BrowserSource> _masks = [];
        private readonly Dictionary<BrowserSource, int> _slots = [];
        private readonly Dictionary<long, Surface> _layers = [];
        private readonly Dictionary<ImageExtent, Stack<int>> _available = [];
        private int _commands;
        private int _targetBytes;
        private int _sourceBytes;
        private Rect _clip;
        private float _clipRadius;

        public void CopyBitmap(BitmapView bitmap)
        {
            _scale = 1;
            var area = new Rect(0, 0, frame.Width, frame.Height);
            frame.Passes.Add(new(0, Vector4.Zero));
            // Source premultiplies straight RGBA in the shader. Bind it twice to avoid a second upload.
            int slot = Source(new BrowserSource(bitmap.Width, bitmap.Height, bitmap.Rgba.ToArray()));
            Draw(new Surface(0, area), area, Effect.Source, Vector4.One, first: slot, second: slot, intermediate: true);
        }

        public void Import(BrowserGpuFrame previous)
        {
            foreach (var source in previous.Sources)
            {
                if (source.Version is { } version)
                {
                    _images.Add(version, source);
                }
                else if (!source.Coverage.IsEmpty)
                {
                    _masks.Add(source.Coverage, source);
                }
            }
        }

        private void CheckSource(int width, int height)
        {
            CheckSize(width, height);
            if (_sourceBytes + width * height * 4 > MaxBytes || frame.Sources.Count >= 16384)
            {
                throw new NotSupportedException("GPU source budget exceeded.");
            }
        }

        private int Source(BrowserSource source)
        {
            if (!_slots.TryGetValue(source, out int slot))
            {
                CheckSource(source.Width, source.Height);
                _sourceBytes += source.Rgba.Length;
                slot = ~frame.Sources.Count;
                frame.Sources.Add(source);
                _slots.Add(source, slot);
            }

            return slot;
        }

        private int Image(DecodedImage image)
        {
            if (!_images.TryGetValue(image.Version, out var source))
            {
                CheckSource(image.Width, image.Height);
                source = new BrowserSource(image);
                _images.Add(image.Version, source);
            }

            return Source(source);
        }

        private int Glyph(PositionedMask glyph)
        {
            if (!_masks.TryGetValue(glyph.Coverage, out var source))
            {
                CheckSource(glyph.Width, glyph.Height);
                source = new BrowserSource(glyph);
                _masks.Add(glyph.Coverage, source);
            }

            return Source(source);
        }

        private Surface Scratch(Rect bounds)
        {
            var area = Pixels(bounds);
            var size = new ImageExtent(Math.Max(1, checked((int)Math.Round(area.Width * _scale))),
                Math.Max(1, checked((int)Math.Round(area.Height * _scale))));
            CheckSize(size.Width, size.Height);
            if (!_available.TryGetValue(size, out var pool))
            {
                pool = new Stack<int>();
                _available.Add(size, pool);
            }

            if (!pool.TryPop(out int slot))
            {
                _targetBytes += size.RgbaLength;
                if (_targetBytes > MaxBytes || frame.Targets.Count >= 128)
                {
                    throw new NotSupportedException("GPU temporary target budget exceeded.");
                }

                frame.Targets.Add(size);
                slot = frame.Targets.Count;
            }

            frame.Passes.Add(new(slot, Vector4.Zero));
            return new Surface(slot, area);
        }

        private void Retire(Surface surface) => _available[frame.Targets[surface.Slot - 1]].Push(surface.Slot);

        private Rect Pixels(Rect r)
        {
            if (!double.IsFinite(r.Right) || !double.IsFinite(r.Bottom) || Math.Abs(r.X) > 16777216 || Math.Abs(r.Y) > 16777216 ||
                r.Width > 16777216 || r.Height > 16777216)
            {
                throw new NotSupportedException("Invalid GPU bounds.");
            }

            double x = Math.Floor(r.X * _scale + 1e-8), y = Math.Floor(r.Y * _scale + 1e-8);
            return new Rect(x / _scale, y / _scale, (Math.Ceiling(r.Right * _scale - 1e-8) - x) / _scale,
                (Math.Ceiling(r.Bottom * _scale - 1e-8) - y) / _scale);
        }

        private static Rect Intersect(Rect a, Rect b)
        {
            double x = Math.Max(a.X, b.X), y = Math.Max(a.Y, b.Y);
            return new Rect(x, y, Math.Min(a.Right, b.Right) - x, Math.Min(a.Bottom, b.Bottom) - y);
        }

        private static Rect Move(Rect r, double x, double y) => new(r.X + x, r.Y + y, r.Width, r.Height);
        private static Rect Inflate(Rect r, double d) => new(r.X - d, r.Y - d, r.Width + 2 * d, r.Height + 2 * d);
        private static Vector4 Relative(Rect r, Rect origin) => new((float)(r.X - origin.X), (float)(r.Y - origin.Y), (float)r.Width, (float)r.Height);
        private static Vector4 Uv(Rect r, Rect source) => Relative(r, source) / new Vector4((float)source.Width, (float)source.Height, (float)source.Width, (float)source.Height);
        private static Vector4 Straight(CssColor c) => new Vector4(c.R, c.G, c.B, c.A) / 255;
        private static Vector4 Premultiplied(CssColor c) => Straight(c) * new Vector4(new Vector3(c.A / 255f), 1);

        // The tens digit selects the generated pipeline. The shader reads the full value in P5.x.
        private enum Effect
        {
            Source = 0, Layer = 2, Mask, Blur, Shadow, Project, InverseMask, Tint, SampleImage,
            ColorMatrix = 10, Replace, Blend, GaussianX, GaussianY,
            TileMask = 20, TileImage, LinearGradient, RadialGradient, ConicGradient,
            EllipticalBox = 30, Trapezoid, ResolveCoverage,
            PlaneReduce = 40, PlaneEdges, PlaneWarp,
        }

        private void Draw(Surface target, Rect bounds, Effect effect, Vector4 color, float radius = 0,
            int? first = null, int? second = null, Rect? source = null, Vector4 extra = default,
            Vector4 end = default, Rect? shape = null, Rect? mask = null, bool intermediate = false, float localPixel = 0)
        {
            var clip = intermediate ? target.Area : _clip;
            var visible = Intersect(Intersect(bounds, target.Area), clip);
            if (visible.Width <= 0 || visible.Height <= 0)
            {
                return;
            }

            if (++_commands > MaxCommands || first == target.Slot || second == target.Slot)
            {
                throw new NotSupportedException("GPU draw budget exceeded or render target feedback requested.");
            }

            var dst = Pixels(visible);
            if (frame.Passes[^1].Target != target.Slot)
            {
                frame.Passes.Add(new(target.Slot, null));
            }

            Vector4[] parameters = [Relative(dst, target.Area) * _scale, Uv(dst, source ?? bounds), color, end,
                Relative(clip, target.Area) * _scale, new((int)effect, radius * _scale, intermediate ? 0 : _clipRadius * _scale, localPixel),
                Relative(shape ?? bounds, target.Area) * _scale, mask is { } tile ? Uv(dst, tile) : extra];
            var pipeline = (BrowserGpuPipeline)((int)effect / 10);
            frame.Passes[^1].Draws.Add(new(pipeline, first ?? Source(BrowserSource.White), second ?? Source(BrowserSource.White), parameters));
        }

        private Surface Blur(Surface input, double sigma)
        {
            if (sigma < 0 || !double.IsFinite(sigma))
            {
                throw new NotSupportedException("Invalid GPU blur sigma.");
            }

            // Keep adjacent kernel samples at most one texel apart, even for large blurs.
            var area = input.Area;
            while ((input.Area.Width * _scale > 1.5 && sigma * input.Area.Width * _scale / area.Width > 2) ||
                (input.Area.Height * _scale > 1.5 && sigma * input.Area.Height * _scale / area.Height > 2))
            {
                var smaller = Scratch(new Rect(0, 0, input.Area.Width / 2, input.Area.Height / 2));
                Draw(smaller, smaller.Area, Effect.Layer, Vector4.One, first: input.Slot, intermediate: true);
                Retire(input);
                input = smaller;
            }

            var horizontal = Scratch(input.Area);
            Draw(horizontal, horizontal.Area, Effect.Blur, Vector4.One, first: input.Slot,
                extra: new Vector4((float)(sigma / (2 * area.Width)), 0, 0, 0), intermediate: true);
            Retire(input);
            var vertical = Scratch(horizontal.Area);
            Draw(vertical, vertical.Area, Effect.Blur, Vector4.One, first: horizontal.Slot,
                extra: new Vector4(0, (float)(sigma / (2 * area.Height)), 0, 0), intermediate: true);
            Retire(horizontal);
            return vertical with { Area = area };
        }

        private void Paint(RenderPass pass, Surface target, double x, double y)
        {
            switch (pass.Item)
            {
                case FillRect fill:
                    var rect = Move(fill.Bounds, x, y);
                    if (fill.PixelAlignment == FillRectPixelAlignment.SnapToDevicePixels)
                    {
                        double Snap(double v)
                        {
                            var device = v * _scale;
                            if (fill.SnapTableCells)
                            {
                                device = Math.Round(Math.Floor((device * 4d) + 0.5d) / 4d, MidpointRounding.AwayFromZero);
                            }
                            else
                            {
                                device = Math.Round(device);
                            }

                            return device / _scale;
                        }
                        rect = new Rect(Snap(rect.X), Snap(rect.Y), Snap(rect.Right) - Snap(rect.X), Snap(rect.Bottom) - Snap(rect.Y));
                    }

                    Draw(target, rect, Effect.Source, Straight(fill.Color));
                    break;
                case FillRoundedRect rounded:
                    Rounded(target, Move(rounded.Bounds, x, y), rounded.Radii, Straight(rounded.Color), false);
                    break;
                case DrawBackgroundLayer or DrawBorderImage or PushMask:
                    Tiles(pass, target, x, y);
                    break;
                case DrawBoxShadow or DrawTextShadow:
                    Shadow(target, pass.Item, x, y);
                    break;
                case PushBlendGroup or PushFilter or DrawBackdropFilter:
                    Composite(pass, target, x, y);
                    break;
                case DrawBorderSides or StrokeRect or StrokeRoundedRect or StrokeSegments or DrawTextDecoration:
                    Paths(target, pass.Item, x, y);
                    break;
                default:
                    throw new NotSupportedException($"Unsupported GPU operation: {pass.Item?.GetType().Name}.");
            }
        }
    }
}
