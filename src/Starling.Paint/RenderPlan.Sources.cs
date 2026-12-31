// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using Starling.Common.Image;
using Starling.Layout.Text;
using Starling.Paint.DisplayList;
using Starling.Paint.Svg;

namespace Starling.Paint;

public sealed partial class RenderPlan
{
    private sealed class Sources : IDisposable
    {
        private sealed class VectorIdentity
        {
            public long SourceId { get; } = ImageVersion.Create().SourceId;
        }

        private static readonly ConditionalWeakTable<VectorImage, VectorIdentity> VectorIds = new();
        private readonly Dictionary<ImageVersion, ImageSource> _inputs = [];
        private readonly List<IDisposable> _pins = [];
        private readonly Dictionary<FontSpec, FontSpec> _fonts = new(ReferenceEqualityComparer.Instance);

        public ReadOnlyDictionary<ImageVersion, ImageSource> Inputs => _inputs.AsReadOnly();

        public ImmutableArray<ImageVersion> ReadsFor(DisplayItem item, ImageVersion previous, ImageVersion? layer)
        {
            var tile = item switch
            {
                DrawBackgroundLayer background => background.Image,
                DrawBorderImage border => border.Image,
                PushMask { Source: MaskSource.Tiled tiled } => tiled.Image,
                _ => null,
            };
            if (tile is BackgroundTileImage.CrossFade fade)
            {
                var reads = ImmutableArray.CreateBuilder<ImageVersion>(fade.Parts.Count + 2);
                reads.Add(previous);
                if (layer is { } version)
                {
                    reads.Add(version);
                }
                AddTileInputs(fade, reads);
                return reads.ToImmutable();
            }
            ImageSource? source = item switch
            {
                DrawImage image => image.Source,
                DrawVectorImage vector => vector.Image,
                _ => tile is null ? null : TileSource(tile),
            };
            return (layer, source) switch
            {
                ({ } l, { } s) => [previous, l, InputFor(s)],
                ({ } l, null) => [previous, l],
                (null, { } s) => [previous, InputFor(s)],
                _ => [previous],
            };
        }

        private void AddTileInputs(BackgroundTileImage image, ImmutableArray<ImageVersion>.Builder reads)
        {
            if (image is BackgroundTileImage.CrossFade fade)
            {
                foreach (var part in fade.Parts)
                {
                    AddTileInputs(part.Image, reads);
                }
            }
            else if (TileSource(image) is { } source)
            {
                var version = InputFor(source);
                if (!reads.Contains(version))
                {
                    reads.Add(version);
                }
            }
        }

        private ImageVersion InputFor(ImageSource source)
        {
            var version = source switch
            {
                DecodedImage raster => raster.Version,
                VectorImage vector => VectorVersion(vector),
                _ => throw new NotSupportedException(source.GetType().Name),
            };
            if (_inputs.TryAdd(version, source) && source is DocumentImage document)
            {
                _pins.Add(document.Pin());
            }

            return version;
        }

        private DecodedImage Retain(DecodedImage source)
        {
            if (_inputs.TryGetValue(source.Version, out var pinned))
            {
                return (DecodedImage)pinned;
            }

            var handle = source.Retain();
            _pins.Add(handle);
            _inputs.Add(source.Version, handle);
            return handle;
        }

        private static ImageSource? TileSource(BackgroundTileImage image) => image switch
        {
            BackgroundTileImage.Raster raster => raster.Source,
            BackgroundTileImage.Vector vector => vector.Source,
            BackgroundTileImage.Gradient or BackgroundTileImage.Solid => null,
            _ => throw new NotSupportedException(image.GetType().Name),
        };

        private SvgImage Retain(SvgImage source)
        {
            if (_inputs.TryGetValue(source.Version, out var pinned))
            {
                return (SvgImage)pinned;
            }

            var snapshot = source.SnapshotForPaint();
            if (snapshot.Pin() is { } pin)
            {
                _pins.Add(pin);
            }

            _inputs.Add(snapshot.Version, snapshot);
            return snapshot;
        }

        private static ImageVersion VectorVersion(VectorImage vector) => vector switch
        {
            DocumentImage document => document.Plan.Passes[^1].Writes,
            SvgImage svg => svg.Version,
            _ => new ImageVersion(VectorIds.GetOrCreateValue(vector).SourceId, 1),
        };

        public void Validate(Func<RenderPass, bool> supports)
        {
            foreach (var input in _inputs.Values)
            {
                if (input is DocumentImage document)
                {
                    document.Plan.Preflight(supports);
                }
            }
        }

        public void Dispose()
        {
            foreach (var pin in _pins)
            {
                pin.Dispose();
            }
        }

        public DisplayItem Freeze(DisplayItem item) => item switch
        {
            PushFilter filter => filter with { Filters = FreezeFilters(filter.Filters) },
            DrawBackdropFilter backdrop => backdrop with { Filters = FreezeFilters(backdrop.Filters) },
            PushBlendGroup blend when !Enum.IsDefined(blend.Mode) => throw new NotSupportedException(blend.Mode.ToString()),
            PushMask mask when !Enum.IsDefined(mask.Mode) => throw new NotSupportedException(mask.Mode.ToString()),
            PushMask mask => mask with
            {
                Source = mask.Source switch
                {
                    MaskSource.Tiled tiled => tiled with { Image = FreezeTile(tiled.Image) },
                    MaskSource.Glyphs glyphs => new MaskSource.Glyphs(glyphs.Runs.Select(run =>
                        run with { Font = FreezeFont(run.Font) }).ToImmutableArray()),
                    _ => throw new NotSupportedException(mask.Source.GetType().Name),
                },
            },
            PushClipPath path => new PushClipPath(FreezeShape(path.Shape)),
            PushPlane { Clip: { } clip } plane => plane with { Clip = new PlaneClip(clip.Vertices) },
            DrawImage image => image with { Source = Retain(image.Source) },
            DrawVectorImage { Image: SvgImage svg } vector => vector with { Image = Retain(svg) },
            DrawBackgroundLayer layer => layer with { Image = FreezeTile(layer.Image) },
            DrawBorderImage border => border with { Regions = border.Regions.ToImmutableArray(), Image = FreezeTile(border.Image) },
            DrawText text => text with { Font = FreezeFont(text.Font) },
            DrawTextDecoration decoration => FreezeDecoration(decoration),
            DrawTextShadow shadow => shadow with
            {
                Font = FreezeFont(shadow.Font),
                Decorations = shadow.Decorations.Count == 0 ? [] : shadow.Decorations.Select(FreezeDecoration).ToImmutableArray(),
            },
            _ => item,
        };

        private DrawTextDecoration FreezeDecoration(DrawTextDecoration decoration)
            => decoration with
            {
                Font = FreezeFont(decoration.Font),
                Ink = decoration.Ink is { } text ? text with { Font = FreezeFont(text.Font) } : null,
            };

        private FontSpec FreezeFont(FontSpec font)
        {
            if (!_fonts.TryGetValue(font, out var frozen))
            {
                frozen = font with { Families = font.Families.ToImmutableArray(), Variations = font.Variations.ToImmutableArray() };
                _fonts.Add(font, frozen);
            }

            return frozen;
        }

        private static ClipShape FreezeShape(ClipShape shape) => shape switch
        {
            ClipShape.Polygon polygon => polygon with
            {
                Contours = polygon.Contours.Select(static contour => (IReadOnlyList<(double, double)>)contour.ToImmutableArray()).ToImmutableArray(),
            },
            ClipShape.Union union => new ClipShape.Union(union.Parts.Select(FreezeShape).ToImmutableArray()),
            ClipShape.Intersection pair => new ClipShape.Intersection(FreezeShape(pair.First), FreezeShape(pair.Second)),
            _ => shape,
        };

        private BackgroundTileImage FreezeTile(BackgroundTileImage image) => image switch
        {
            BackgroundTileImage.CrossFade fade => new BackgroundTileImage.CrossFade(FreezeParts(fade.Parts)),
            BackgroundTileImage.Gradient gradient => new BackgroundTileImage.Gradient(
                gradient.Value with { Stops = gradient.Value.Stops.ToImmutableArray() }),
            BackgroundTileImage.Raster raster => new BackgroundTileImage.Raster(Retain(raster.Source)),
            BackgroundTileImage.Vector { Source: SvgImage svg } => new BackgroundTileImage.Vector(Retain(svg)),
            _ => image,
        };

        private ImmutableArray<BackgroundTileImage.Part> FreezeParts(IReadOnlyList<BackgroundTileImage.Part> parts)
        {
            var frozen = ImmutableArray.CreateBuilder<BackgroundTileImage.Part>(parts.Count);
            foreach (var part in parts)
            {
                frozen.Add(part with { Image = FreezeTile(part.Image) });
            }
            return frozen.MoveToImmutable();
        }

        private static ImmutableArray<FilterFunction> FreezeFilters(IReadOnlyList<FilterFunction> filters)
        {
            var frozen = filters.ToImmutableArray();
            foreach (var filter in frozen)
            {
                if (!Enum.IsDefined(filter.Kind))
                {
                    throw new NotSupportedException(filter.Kind.ToString());
                }
            }

            return frozen;
        }
    }
}
