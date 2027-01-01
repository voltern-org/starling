// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Starling.Common.Image;
using Starling.Css.Transforms;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint;
using Starling.Paint.DisplayList;
using Starling.Paint.Svg;

namespace Starling.Rendering.Vello;

internal static class GpuCommands
{
    // Dispatch is the push constant ABI. Other offsets index 32-bit words in draw.comp.
    internal enum Op { Unknown, Clear, Paint, Filter, BlurX, BlurY, Resolve, Tint, Shadow, Reduce, ShadowMask }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Dispatch(Op Operation, int Target, int Width, int Height, int Args);

    internal readonly record struct Batch(PlanBuffers Buffers, int Pixels, int Uploaded)
    {
        public ReadOnlySpan<Dispatch> Commands => CollectionsMarshal.AsSpan(Buffers.Commands);
        public ReadOnlySpan<int> Data => CollectionsMarshal.AsSpan(Buffers.Data);
    }

    internal sealed class PlanBuffers
    {
        public List<Dispatch> Commands { get; } = [];
        public List<int> Data { get; } = [];

        // A font snapshot identifies one generation. Do not keep its document alive through the cache.
        private readonly ConditionalWeakTable<FontFaceRegistry, object> _generations = new();
        private readonly Dictionary<(DrawText Run, object? Generation), int[]> _outlines = [];
        private int _words;

        public int Outline(DrawText text, FontFaceRegistry? fonts)
        {
            const int wordBudget = 4 * 1024 * 1024;
            var run = text with { X = 0, BaselineY = 0, Color = CssColor.Black };
            var key = (run, fonts is null ? null : _generations.GetOrCreateValue(fonts));
            var offset = Data.Count;
            if (_outlines.TryGetValue(key, out var words))
            {
                Data.AddRange(words.AsSpan());
                return offset;
            }

            WritePolygon(Data, TextGeometrySource.GetOutline(run, fonts));
            var length = Data.Count - offset;
            if (length <= wordBudget)
            {
                if (_words + length > wordBudget || _outlines.Count >= 8192)
                {
                    _outlines.Clear();
                    _words = 0;
                }

                _outlines.Add(key, CollectionsMarshal.AsSpan(Data)[offset..].ToArray());
                _words += length;
            }

            return offset;
        }
    }

    private static int F(double value) => float.IsFinite((float)value) ? BitConverter.SingleToInt32Bits((float)value)
        : throw new NotSupportedException("Non-finite geometry");

    private static void WritePolygon(List<int> data, ClipShape.Polygon polygon)
    {
        data.Add(4);
        data.Add(polygon.EvenOdd ? 1 : 0);
        data.Add(polygon.Contours.Count);
        foreach (var contour in polygon.Contours)
        {
            data.Add(contour.Count);
            foreach (var point in contour)
            {
                data.Add(F(point.X));
                data.Add(F(point.Y));
            }
        }
    }

    internal sealed class Encoder(CancellationToken cancellationToken, PlanBuffers buffers)
    {
        private readonly record struct Surface(int Descriptor, Rect Bounds, float Scale, int Width, int Height);

        // Distinct font snapshots can still produce byte-identical polygons.
        private sealed class GlyphPolygon : IEquatable<GlyphPolygon>
        {
            private readonly int _hash;
            public int[] Words { get; }

            public GlyphPolygon(ClipShape.Polygon outline)
            {
                var data = new List<int>();
                WritePolygon(data, outline);
                Words = data.ToArray();
                var hash = new HashCode();
                hash.AddBytes(MemoryMarshal.AsBytes(Words.AsSpan()));
                _hash = hash.ToHashCode();
            }

            public bool Equals(GlyphPolygon? other) => ReferenceEquals(this, other)
                || (other is not null && Words.AsSpan().SequenceEqual(other.Words));

            public override bool Equals(object? obj) => Equals(obj as GlyphPolygon);
            public override int GetHashCode() => _hash;
        }

        private static readonly ConditionalWeakTable<ClipShape.Polygon, GlyphPolygon> s_glyphs = new();
        private readonly Dictionary<GlyphPolygon, int> _glyphOffsets = [];

        private List<Dispatch> Commands => buffers.Commands;
        private List<int> Data => buffers.Data;
        private readonly Dictionary<ImageVersion, Surface> _versions = [];
        private readonly Dictionary<ImageVersion, int> _rasters = [];
        private readonly Dictionary<(SvgImage Image, int Width, int Height, float Scale), Surface> _vectors = [];
        private readonly Dictionary<ImageVersion, int> _planeLevels = [];
        private int _pixels;
        private int _uploaded;

        public Batch Encode(RenderPlan plan, bool transparent) => EncodeCore(plan, transparent, false);

        public Batch EncodeGlyphs(RenderPlan plan, bool transparent) => EncodeCore(plan, transparent, true);

        private Batch EncodeCore(RenderPlan plan, bool transparent, bool splitGlyphs)
        {
            Commands.Clear();
            Data.Clear();
            Data.Add(0); // Null offset.
            plan.Preflight(static pass => pass.Item is null or FillRect or StrokeRect or FillRoundedRect or StrokeRoundedRect
                or StrokeSegments or DrawText or DrawImage or DrawVectorImage { Image: DocumentImage or SvgImage } or DrawBackgroundLayer or DrawBorderImage
                or PushMask or PushFilter or DrawBackdropFilter or PushPlane or DrawBoxShadow or DrawTextShadow or DrawTextDecoration or DrawBorderSides
                or PushBlendGroup { Mode: <= BlendMode.PlusLighter });
            var root = Document(plan, transparent, splitGlyphs);
            Emit(Op.Resolve, root, 0);
            return new Batch(buffers, _pixels, _uploaded);
        }

        private Surface Document(RenderPlan plan, bool transparent, bool splitGlyphs)
        {
            var output = plan.Passes[^1].Writes;
            if (_versions.TryGetValue(output, out var complete))
            {
                return complete;
            }

            foreach (var input in plan.Inputs.Values)
            {
                if (input is DocumentImage document)
                {
                    Document(document.Plan, false, splitGlyphs);
                }
            }

            var toParent = new Dictionary<long, Matrix2D>();
            foreach (var pass in plan.Passes)
            {
                if (pass.Item is PushFilter or PushMask or PushBlendGroup)
                {
                    toParent.Add(pass.Reads[1].SourceId, pass.Transform);
                }
            }

            foreach (var pass in plan.Passes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (pass.Item is null)
                {
                    var surface = Allocate(pass.Bounds, plan.Scale);
                    Emit(Op.Clear, surface, Add(!transparent && pass == plan.Passes[0] ? -1 : 0));
                    _versions.Add(pass.Writes, surface);
                    continue;
                }

                // RenderPlan reads only the latest version of an open target. One
                // invocation owns each destination pixel until the dispatch barrier.
                var target = _versions[pass.Reads[0]];
                _versions.Add(pass.Writes, target);
                var transform = pass.Item is DrawText line
                    ? pass.Transform.Multiply(Matrix2D.Translate(line.X, line.BaselineY))
                    : pass.Transform;
                var inverse = Matrix(transform, true);
                var clip = Clips(pass.Clip);
                switch (pass.Item)
                {
                    case FillRect r:
                        Paint(Box(FillBounds(r, pass.Transform, target.Scale), default), Solid(r.Color));
                        break;
                    case StrokeRect r:
                        Paint(Box(r.Bounds, default, r.Width), Solid(r.Color));
                        break;
                    case FillRoundedRect r:
                        Paint(Box(r.Bounds, r.Radii), Solid(r.Color));
                        break;
                    case StrokeRoundedRect r:
                        Paint(Box(r.Bounds, r.Radii, r.Width), Solid(r.Color));
                        break;
                    case StrokeSegments s:
                        Paint(Add(2, F(s.Width / 2), F(s.X0), F(s.Y0), F(s.X1), F(s.Y1), F(s.X2), F(s.Y2)), Solid(s.Color));
                        break;
                    case DrawBoxShadow shadow:
                        Paint(shadow.Inset ? Box(shadow.Bounds, shadow.Radii) : 0, BoxShadow(shadow, plan.Scale));
                        break;
                    case PushPlane plane:
                        var map = TransformMatrix.FromAffine(pass.Transform).Multiply(plane.Matrix);
                        Paint(0, Plane(pass.Reads[1], map, plane.Clip));
                        break;
                    case DrawText text:
                        if (splitGlyphs)
                        {
                            var glyphs = TextGeometrySource.GetGlyphs(text, plan.WebFonts);
                            if (SeparatePixels(glyphs, transform, target))
                            {
                                var brush = Solid(text.Color);
                                foreach (var glyph in glyphs)
                                {
                                    var polygon = s_glyphs.GetValue(glyph.Outline, static p => new GlyphPolygon(p));
                                    if (!_glyphOffsets.TryGetValue(polygon, out var offset))
                                    {
                                        offset = Data.Count;
                                        Data.AddRange(polygon.Words.AsSpan());
                                        _glyphOffsets.Add(polygon, offset);
                                    }

                                    inverse = Matrix(transform.Multiply(Matrix2D.Translate(glyph.X, glyph.Y)), true);
                                    Paint(offset, brush);
                                }

                                break;
                            }
                        }

                        Paint(buffers.Outline(text, plan.WebFonts), Solid(text.Color));
                        break;
                    case DrawTextShadow s:
                        var shadowText = new DrawText
                        {
                            Text = s.Text,
                            X = s.X + s.OffsetX,
                            BaselineY = s.BaselineY + s.OffsetY,
                            FontSize = s.FontSize,
                            Font = s.Font,
                            Shaped = s.Shaped,
                            Color = s.Color,
                        };
                        var ink = TextGeometrySource.GetOutline(shadowText, plan.WebFonts);
                        if (ink.Contours.Count == 0)
                        {
                            break;
                        }

                        if (s.Blur <= 0)
                        {
                            Paint(Polygon(ink), Solid(s.Color));
                            break;
                        }

                        var bounds = ink.BoundingBox;
                        var pad = Math.Ceiling(s.Blur * 3) + 2;
                        var left = Math.Floor(bounds.X) - pad;
                        var top = Math.Floor(bounds.Y) - pad;
                        var layer = Allocate(new Rect(left, top, Math.Ceiling(bounds.Right) + pad - left,
                            Math.Ceiling(bounds.Bottom) + pad - top), plan.Scale);
                        Emit(Op.Clear, layer, Add(0));
                        Emit(Op.Paint, layer, Add(Matrix(Matrix2D.Identity, false), 0, Polygon(ink), Solid(s.Color), 0, 0, 0));
                        Blur(layer, s.Blur * plan.Scale, false);
                        Paint(0, Layer(layer));
                        break;
                    case DrawTextDecoration or DrawBorderSides:
                        var fills = pass.Item is DrawBorderSides sides
                            ? DecorationGeometrySource.GetFills(sides)
                            : DecorationGeometrySource.GetFills((DrawTextDecoration)pass.Item, plan.WebFonts);
                        foreach (var fill in fills)
                        {
                            Paint(Primitive(fill.Shape), Solid(fill.Color));
                        }

                        break;
                    case DrawImage image:
                        Paint(Box(image.Bounds, default), Tile(new BackgroundTileImage.Raster(image.Source), Single(image.Bounds), image.SourceRect, plan.Scale));
                        break;
                    case DrawVectorImage image:
                        Paint(Box(image.Bounds, default), Tile(new BackgroundTileImage.Vector(image.Image), Single(image.ImageRect), null, plan.Scale));
                        break;
                    case DrawBackgroundLayer background:
                        Paint(Box(background.PaintingArea, background.Radii), Tile(background.Image, background.Tiling, null, plan.Scale));
                        break;
                    case DrawBorderImage border:
                        foreach (var region in border.Regions)
                        {
                            if (border.Image is not BackgroundTileImage.Raster raster)
                            {
                                throw new NotSupportedException("Only raster border images are supported.");
                            }

                            var x = raster.Source.Width / border.ImageWidth;
                            var y = raster.Source.Height / border.ImageHeight;
                            var s = region.Slice;
                            var slice = new Rect(s.X * x, s.Y * y, s.Width * x, s.Height * y);
                            Paint(Box(region.Area, default), Tile(border.Image, region.Tiling, slice, plan.Scale));
                        }

                        break;
                    case PushMask { Source: MaskSource.Glyphs glyphs } m:
                        var maskLayer = Allocate(m.Bounds, plan.Scale);
                        Emit(Op.Clear, maskLayer, Add(0));
                        foreach (var run in glyphs.Runs)
                        {
                            var glyph = new DrawText
                            {
                                Text = run.Text,
                                X = run.X,
                                BaselineY = run.BaselineY,
                                FontSize = run.FontSize,
                                Font = run.Font,
                                Shaped = run.Shaped,
                                Color = new CssColor(255, 255, 255),
                            };
                            var outline = Polygon(TextGeometrySource.GetOutline(glyph, plan.WebFonts));
                            Emit(Op.Paint, maskLayer, Add(Matrix(Matrix2D.Identity, false), 0, outline, Solid(glyph.Color), 0, 0, 0));
                        }

                        Paint(Box(m.Bounds, m.Radii), Layer(_versions[pass.Reads[1]]), maskBrush: Layer(maskLayer));
                        break;
                    case PushMask { Source: MaskSource.Tiled mask } m:
                        Paint(Box(m.Bounds, m.Radii), Layer(_versions[pass.Reads[1]]), maskBrush: Tile(mask.Image, mask.Tiling, null, plan.Scale),
                            luminance: m.Mode == MaskModeKind.Luminance);
                        break;
                    case PushBlendGroup group:
                        Paint(0, Layer(_versions[pass.Reads[1]]), group.Mode);
                        break;
                    case PushFilter filter:
                        Paint(0, Layer(Filter(_versions[pass.Reads[1]], filter.Filters, false)));
                        break;
                    case DrawBackdropFilter backdrop:
                        var patch = Allocate(pass.Bounds, plan.Scale);
                        Emit(Op.Clear, patch, Add(0));
                        var mappings = new int[pass.Reads.Length];
                        var mapping = Matrix2D.Identity;
                        for (var i = 0; i < mappings.Length; i++)
                        {
                            mappings[i] = Matrix(mapping, false);
                            if (i + 1 < mappings.Length)
                            {
                                mapping = toParent[pass.Reads[i].SourceId].Multiply(mapping);
                            }
                        }

                        for (var i = mappings.Length - 1; i >= 0; i--)
                        {
                            Emit(Op.Paint, patch, Add(mappings[i], 0, 0, Layer(_versions[pass.Reads[i]]), 0, 0, 0));
                        }

                        Paint(Box(backdrop.Bounds, backdrop.Radii), Layer(Filter(patch, backdrop.Filters, true), true));
                        break;
                    default:
                        throw new NotSupportedException(pass.Item.GetType().Name);
                }

                void Paint(int shape, int brush, BlendMode mode = BlendMode.Normal, int maskBrush = 0, bool luminance = false) =>
                    Emit(Op.Paint, target, Add(inverse, clip, shape, brush, (int)mode, maskBrush, luminance ? 1 : 0));
            }

            return _versions[output];
        }

        // Separate source-over paints must not composite the same pixel twice.
        // Project ink boxes onto the dominant device axis of the baseline.
        private static bool SeparatePixels(ReadOnlySpan<TextGeometrySource.PositionedGlyph> glyphs, Matrix2D m, Surface target)
        {
            var (a, c, e) = Math.Abs(m.A) >= Math.Abs(m.B)
                ? (m.A, m.C, m.E - target.Bounds.X)
                : (m.B, m.D, m.F - target.Bounds.Y);
            var left = double.PositiveInfinity;
            var right = double.NegativeInfinity;
            foreach (var glyph in glyphs)
            {
                var b = glyph.Bounds;
                var start = a * (glyph.X + b.X) + c * (glyph.Y + b.Y) + e;
                var min = Math.Floor((start + Math.Min(0, a * b.Width) + Math.Min(0, c * b.Height)) * target.Scale);
                var max = Math.Ceiling((start + Math.Max(0, a * b.Width) + Math.Max(0, c * b.Height)) * target.Scale);
                if (min < right && max > left)
                {
                    return false;
                }

                left = Math.Min(left, min);
                right = Math.Max(right, max);
            }

            return true;
        }

        private int Plane(ImageVersion version, TransformMatrix m, PlaneClip? clip)
        {
            // Invert the homography of z=0, not the enclosing 3D transform.
            var flat = new TransformMatrix(m.M11, m.M12, 0, m.M14, m.M21, m.M22, 0, m.M24,
                0, 0, 1, 0, m.M41, m.M42, 0, m.M44);
            if (!flat.TryInvert(out var inv))
            {
                return Add(1, 0);
            }

            if (!_planeLevels.TryGetValue(version, out var chain))
            {
                var level = _versions[version];
                var levels = new List<int> { level.Descriptor };
                while (level.Width > 1 || level.Height > 1)
                {
                    var reduced = Allocate(new Rect(0, 0, (level.Width + 1) / 2, (level.Height + 1) / 2), 1);
                    Emit(Op.Reduce, reduced, level.Descriptor);
                    levels.Add(reduced.Descriptor);
                    level = reduced;
                }

                chain = Add(levels.Count);
                Data.AddRange(levels);
                _planeLevels.Add(version, chain);
            }

            var brush = Add(6, chain, F(inv.M11), F(inv.M12), F(inv.M14), F(inv.M21), F(inv.M22), F(inv.M24),
                F(inv.M41), F(inv.M42), F(inv.M44), clip?.Vertices.Count ?? 0);
            if (clip is null)
            {
                return brush;
            }

            var vertices = clip.Vertices;
            var area = 0d;
            for (var i = 0; i < vertices.Count; i++)
            {
                var a = vertices[i];
                var b = vertices[(i + 1) % vertices.Count];
                area += a.X * b.Y - a.Y * b.X;
            }

            // Transform each inward half-plane by the inverse transpose. Its
            // normalized value gives split distance in target CSS pixels.
            var winding = area < 0 ? -1 : 1;
            for (var i = 0; i < vertices.Count; i++)
            {
                var a = vertices[i];
                var b = vertices[(i + 1) % vertices.Count];
                var x = (a.Y - b.Y) * winding;
                var y = (b.X - a.X) * winding;
                var z = -x * a.X - y * a.Y;
                var u = x * inv.M11 + y * inv.M12 + z * inv.M14;
                var v = x * inv.M21 + y * inv.M22 + z * inv.M24;
                var w = x * inv.M41 + y * inv.M42 + z * inv.M44;
                var length = double.Hypot(u, v);
                if (length == 0)
                {
                    Add((int)PlaneEdge.Boundary, 0, 0, F(w));
                }
                else
                {
                    Add((int)a.EdgeToNext, F(u / length), F(v / length), F(w / length));
                }
            }

            return brush;
        }

        private int BoxShadow(DrawBoxShadow shadow, float scale)
        {
            var b = shadow.Bounds;
            var spread = shadow.Inset ? -shadow.Spread : shadow.Spread;
            var silhouette = new Rect(b.X + shadow.OffsetX - spread, b.Y + shadow.OffsetY - spread,
                b.Width + 2 * spread, b.Height + 2 * spread);
            var region = shadow.Inset ? b : silhouette;
            if (region.Width <= 0 || region.Height <= 0)
            {
                return Add(1, 0);
            }

            var sigma = Math.Max(0, shadow.Blur) * scale / 2;
            var margin = (Math.Ceiling(3 * sigma) + 2) / scale;
            var layer = Allocate(new Rect(region.X - margin, region.Y - margin,
                region.Width + 2 * margin, region.Height + 2 * margin), scale);
            var r = shadow.Radii;
            double Grow(double radius) => radius <= 0 ? 0 : Math.Max(0, radius + spread);

            var shape = Box(silhouette, new CornerRadii(Grow(r.TopLeftX), Grow(r.TopLeftY), Grow(r.TopRightX), Grow(r.TopRightY),
                Grow(r.BottomRightX), Grow(r.BottomRightY), Grow(r.BottomLeftX), Grow(r.BottomLeftY)));
            Emit(Op.Clear, layer, Add(0));
            // Both shadow silhouettes need the same coverage rule as the box knockout.
            Emit(Op.ShadowMask, layer, Add(Matrix(Matrix2D.Identity, false), 0, shadow.Inset ? -shape : shape, Solid(shadow.Color), 0, 0, 0));
            Blur(layer, sigma, shadow.Inset);
            return Layer(layer);
        }

        private void Blur(Surface layer, double sigma, bool clamp)
        {
            if (sigma > 128)
            {
                throw new NotSupportedException("Blur sigma exceeds 128 device pixels.");
            }

            if (sigma > 0.001)
            {
                var scratch = Allocate(layer.Bounds, layer.Scale);
                Emit(Op.BlurX, scratch, Add(layer.Descriptor, F(sigma), clamp ? 1 : 0));
                Emit(Op.BlurY, layer, Add(scratch.Descriptor, F(sigma), clamp ? 1 : 0));
            }
        }

        private Surface Filter(Surface layer, IReadOnlyList<FilterFunction> filters, bool clamp)
        {
            foreach (var filter in filters)
            {
                if (filter.Kind is not (FilterFunctionKind.Blur or FilterFunctionKind.DropShadow))
                {
                    Emit(Op.Filter, layer, Add((int)filter.Kind, F(filter.Amount)));
                    continue;
                }

                var shadow = filter.Kind == FilterFunctionKind.DropShadow;
                var sigma = filter.Amount * layer.Scale / (shadow ? 2 : 1);
                var source = layer;
                if (shadow)
                {
                    source = Allocate(layer.Bounds, layer.Scale);
                    Emit(Op.Tint, source, Add(layer.Descriptor, Color(filter.Color ?? CssColor.Black)));
                }

                Blur(source, sigma, clamp && !shadow);
                if (shadow)
                {
                    Emit(Op.Shadow, layer, Add(source.Descriptor, checked((int)Math.Round(filter.OffsetX * layer.Scale)),
                        checked((int)Math.Round(filter.OffsetY * layer.Scale))));
                }
            }

            return layer;
        }

        private Surface Allocate(Rect bounds, float scale)
        {
            var width = Math.Max(1, checked((int)Math.Ceiling(bounds.Width * scale)));
            var height = Math.Max(1, checked((int)Math.Ceiling(bounds.Height * scale)));
            if (width > 65535 * 8 || height > 65535 * 8)
            {
                throw new NotSupportedException("Layer exceeds dispatch limits.");
            }

            var descriptor = Add(_pixels, width, height, F(bounds.X), F(bounds.Y), F(scale));
            _pixels = checked(_pixels + width * height);
            return new Surface(descriptor, bounds, scale, width, height);
        }

        private void Emit(Op op, Surface surface, int args) =>
            Commands.Add(new Dispatch(op, surface.Descriptor, surface.Width, surface.Height, args));

        private int Add(params ReadOnlySpan<int> words)
        {
            var index = Data.Count;
            Data.AddRange(words);
            return index;
        }

        private static int Color(CssColor color) => color.Space == ColorSpace.Srgb
            ? color.R | color.G << 8 | color.B << 16 | color.A << 24
            : throw new NotSupportedException("Expected sRGB");

        private int Matrix(Matrix2D m, bool inverse)
        {
            if (!inverse)
            {
                return Add(F(m.A), F(m.B), F(m.C), F(m.D), F(m.E), F(m.F));
            }

            var det = m.A * m.D - m.B * m.C;
            return Add(F(m.D / det), F(-m.B / det), F(-m.C / det), F(m.A / det),
                F((m.C * m.F - m.D * m.E) / det), F((m.B * m.E - m.A * m.F) / det));
        }

        private static Rect FillBounds(FillRect fill, Matrix2D m, float scale)
        {
            var b = fill.Bounds;
            if (fill.PixelAlignment != FillRectPixelAlignment.SnapToDevicePixels || m.B != 0 || m.C != 0)
            {
                return b;
            }

            double Snap(double edge, double stretch, double offset)
            {
                var edgeDevice = (edge * stretch + offset) * scale;
                if (fill.SnapTableCells)
                {
                    edgeDevice = Math.Round(Math.Floor((edgeDevice * 4d) + 0.5d) / 4d, MidpointRounding.AwayFromZero);
                }
                else
                {
                    edgeDevice = Math.Round(edgeDevice);
                }

                return (edgeDevice / scale - offset) / stretch;
            }

            var x = Snap(b.X, m.A, m.E);
            var y = Snap(b.Y, m.D, m.F);
            return new Rect(x, y, Snap(b.Right, m.A, m.E) - x, Snap(b.Bottom, m.D, m.F) - y);
        }

        private int Clips(RenderClip? clip)
        {
            var head = 0; // Zero accepts the point; -1 rejects it.
            for (; clip is not null; clip = clip.Parent)
            {
                head = ClipTest(clip.Shape, Matrix(clip.Transform, true), head, -1);
            }

            return head;
        }

        // Compile boolean clips to short-circuit branches, without a shader stack.
        private int ClipTest(ClipShape shape, int matrix, int inside, int outside)
        {
            switch (shape)
            {
                case ClipShape.Empty:
                    return outside;
                case ClipShape.Union union:
                    for (var i = union.Parts.Count - 1; i >= 0; i--)
                    {
                        outside = ClipTest(union.Parts[i], matrix, inside, outside);
                    }

                    return outside;
                case ClipShape.Intersection pair:
                    return ClipTest(pair.First, matrix, ClipTest(pair.Second, matrix, inside, outside), outside);
            }

            return Add(matrix, Primitive(shape), inside, outside);
        }

        private int Primitive(ClipShape shape) => shape switch
        {
            ClipShape.RoundedBox box => Box(box.Bounds, box.Radii),
            ClipShape.Ellipse e => Add(3, F(e.CenterX), F(e.CenterY), F(e.RadiusX), F(e.RadiusY)),
            ClipShape.Polygon polygon => Polygon(polygon),
            _ => throw new NotSupportedException(shape.GetType().Name),
        };

        private int Polygon(ClipShape.Polygon polygon)
        {
            var p = Data.Count;
            WritePolygon(Data, polygon);
            return p;
        }

        private int Box(Rect b, CornerRadii r, double stroke = 0) =>
            Add(1, F(stroke / 2), F(b.X), F(b.Y), F(b.Right), F(b.Bottom), F(r.TopLeftX), F(r.TopLeftY),
                F(r.TopRightX), F(r.TopRightY), F(r.BottomRightX), F(r.BottomRightY), F(r.BottomLeftX), F(r.BottomLeftY));

        private int Solid(CssColor color) => Add(1, Color(color));

        private int Layer(Surface surface, bool backdrop = false) => Add(2, surface.Descriptor, backdrop ? 1 : 0);

        private static BackgroundTiling Single(Rect bounds) =>
            new(BackgroundTileAxis.Single(bounds.X, bounds.Width), BackgroundTileAxis.Single(bounds.Y, bounds.Height));

        private int Tile(BackgroundTileImage image, BackgroundTiling tiling, Rect? slice, float scale)
        {
            var (x, y) = tiling;
            var tile = Add(F(x.Origin), F(y.Origin), F(x.Size), F(y.Size), F(x.Repeats ? x.Step : 0), F(y.Repeats ? y.Step : 0));
            switch (image)
            {
                case BackgroundTileImage.Vector { Source: DocumentImage document }:
                    return Add(3, tile, _versions[document.Plan.Passes[^1].Writes].Descriptor);
                case BackgroundTileImage.Vector { Source: SvgImage svg }:
                    var width = checked((int)Math.Ceiling(x.Size * scale));
                    var height = checked((int)Math.Ceiling(y.Size * scale));
                    var key = (svg, width, height, scale);
                    if (!_vectors.TryGetValue(key, out var surface))
                    {
                        surface = Allocate(new Rect(0, 0, width, height), 1);
                        Emit(Op.Clear, surface, Add(0));
                        foreach (var fill in SvgGeometrySource.GetFills(svg, width, height, scale))
                        {
                            Emit(Op.Paint, surface, Add(Matrix(fill.Transform, true), 0, Primitive(fill.Shape), Solid(fill.Color), 0, 0, 0));
                        }

                        _vectors.Add(key, surface);
                    }

                    return Add(3, tile, surface.Descriptor);
                case BackgroundTileImage.Raster { Source: var source }:
                    if (!_rasters.TryGetValue(source.Version, out var start))
                    {
                        using var borrow = source.BorrowPixels();
                        start = Add(MemoryMarshal.Cast<byte, int>(borrow.Pixels.Span));
                        _uploaded = checked(_uploaded + borrow.Pixels.Length);
                        _rasters.Add(source.Version, start);
                    }

                    var r = slice ?? new Rect(0, 0, source.Width, source.Height);
                    return Add(4, tile, start, source.Width, source.Height, F(r.X), F(r.Y), F(r.Width), F(r.Height));
                case BackgroundTileImage.Gradient gradient:
                    return Gradient(tile, gradient.Value, x.Size, y.Size, scale);
                default:
                    throw new NotSupportedException("Unsupported vector image");
            }
        }

        private int Gradient(int tile, CssGradient gradient, double width, double height, float scale)
        {
            var stops = gradient.Stops;
            if (stops.Count < 2 || gradient.Interpolation is { ColorSpace: not GradientColorSpace.Srgb }
                || gradient.Repeating || stops.Any(static stop => stop.IsHint))
            {
                throw new NotSupportedException("Expected a non-repeating sRGB gradient without hints.");
            }

            var x = width / 2;
            var y = height / 2;
            if (gradient.Position is { } position)
            {
                x = position.X.Resolve(width, 0);
                y = position.Y.Resolve(height, 0);
            }

            double length, a, b;
            switch (gradient.Kind)
            {
                case CssGradientKind.Linear:
                    var angle = (gradient.Line?.ToDegrees(height, width) ?? 180) * Math.PI / 180;
                    a = Math.Sin(angle);
                    b = -Math.Cos(angle);
                    length = Math.Abs(width * a) + Math.Abs(height * b);
                    a /= length;
                    b /= length;
                    break;
                case CssGradientKind.Radial:
                    var farX = Math.Max(Math.Abs(x), Math.Abs(width - x));
                    var farY = Math.Max(Math.Abs(y), Math.Abs(height - y));
                    (a, b) = gradient.Shape switch
                    {
                        CssRadialShape.Circle circle => (circle.Radius, circle.Radius),
                        CssRadialShape.CircleExtent { Extent: CssRadialExtent.FarthestCorner } => (double.Hypot(farX, farY), double.Hypot(farX, farY)),
                        CssRadialShape.EllipseExtent { Extent: CssRadialExtent.FarthestCorner } => (farX * Math.Sqrt(2), farY * Math.Sqrt(2)),
                        _ => throw new NotSupportedException("Unsupported radial extent"),
                    };
                    length = a;
                    a = 1 / a;
                    b = 1 / b;
                    break;
                case CssGradientKind.Conic:
                    length = 1;
                    a = (gradient.Line?.AngleDegrees ?? 0) / 360;
                    b = 0;
                    break;
                default:
                    throw new NotSupportedException("Unknown gradient");
            }

            var rampLength = gradient.Kind == CssGradientKind.Conic ? Math.PI * Math.Max(width, height) : length;
            var brush = Add(5, tile, (int)gradient.Kind, F(x), F(y), F(a), F(b), stops.Count, 0);
            var last = stops[0].Position?.ResolveFraction(length) ?? 0;
            var first = last;
            Add(F(last), Color(stops[0].Color));
            var previous = 0;
            for (var i = 1; i < stops.Count; i++)
            {
                if (stops[i].Position is null && i < stops.Count - 1)
                {
                    continue;
                }

                var next = Math.Max(last, stops[i].Position?.ResolveFraction(length) ?? 1);
                for (var j = previous + 1; j <= i; j++)
                {
                    Add(F(last + (next - last) * (j - previous) / (i - previous)), Color(stops[j].Color));
                }

                last = next;
                previous = i;
            }

            // Match the CPU ramp's spacing, but evaluate the stops on the device.
            Data[brush + 8] = F(Math.Clamp(Math.Ceiling((last - first) * rampLength * Math.Max(1, scale)), 1, 4095));
            return brush;
        }
    }
}
