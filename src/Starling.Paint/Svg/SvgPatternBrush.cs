// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;

namespace Starling.Paint.Svg;

/// <summary>
/// Fills a shape through the full affine map from pattern coordinates to
/// device pixels, wrapping at the tile size. The tile raster holds one tile
/// in pattern coordinates; each device pixel maps back into it through the
/// element transform and <c>patternTransform</c>.
/// </summary>
internal sealed class SvgPatternBrush : Brush
{
    private readonly Image<Rgba32> _tile;
    private readonly Matrix3x2 _patternToDevice;
    private readonly Vector2 _origin;
    private readonly Vector2 _size;

    public SvgPatternBrush(Image<Rgba32> tile, Matrix3x2 patternToDevice, Vector2 origin, Vector2 size)
    {
        _tile = tile;
        _patternToDevice = patternToDevice;
        _origin = origin;
        _size = size;
    }

    public override Brush Transform(Matrix4x4 matrix, Rectangle sourceInterest, Rectangle preparedInterest)
        => new SvgPatternBrush(_tile, _patternToDevice * To2D(matrix), _origin, _size);

    public override BrushRenderer<TPixel> CreateRenderer<TPixel>(Configuration configuration, GraphicsOptions options, int canvasWidth, RectangleF region)
        => new Renderer<TPixel>(configuration, options, canvasWidth, _tile, _patternToDevice, _origin, _size);

    public override bool Equals(Brush? other) => ReferenceEquals(this, other);

    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);

    private static Matrix3x2 To2D(Matrix4x4 matrix)
        => new(matrix.M11, matrix.M12, matrix.M21, matrix.M22, matrix.M41, matrix.M42);

    private sealed class Renderer<TPixel> : BrushRenderer<TPixel>
        where TPixel : unmanaged, IPixel<TPixel>
    {
        private readonly PixelBlender<TPixel> _blender;
        private readonly Image<Rgba32> _tile;
        private readonly bool _invertible;
        private readonly double _a;
        private readonly double _b;
        private readonly double _c;
        private readonly double _d;
        private readonly double _e;
        private readonly double _f;
        private readonly double _originX;
        private readonly double _originY;
        private readonly double _sizeX;
        private readonly double _sizeY;
        private readonly int _tileWidth;
        private readonly int _tileHeight;

        public Renderer(Configuration configuration, GraphicsOptions options, int canvasWidth, Image<Rgba32> tile,
            Matrix3x2 patternToDevice, Vector2 origin, Vector2 size)
            : base(configuration, options, canvasWidth)
        {
            _blender = PixelOperations<TPixel>.Instance.GetPixelBlender(options);
            _tile = tile;
            _tileWidth = tile.Width;
            _tileHeight = tile.Height;
            _originX = origin.X;
            _originY = origin.Y;
            _sizeX = size.X;
            _sizeY = size.Y;

            double m11 = patternToDevice.M11, m12 = patternToDevice.M12;
            double m21 = patternToDevice.M21, m22 = patternToDevice.M22;
            var det = (m11 * m22) - (m12 * m21);
            _invertible = Math.Abs(det) > 1e-12 && _sizeX > 0 && _sizeY > 0;
            if (_invertible)
            {
                _a = m22 / det;
                _b = -m12 / det;
                _c = -m21 / det;
                _d = m11 / det;
                _e = -((patternToDevice.M31 * _a) + (patternToDevice.M32 * _c));
                _f = -((patternToDevice.M31 * _b) + (patternToDevice.M32 * _d));
            }
        }

        public override void Apply(Span<TPixel> destinationRow, ReadOnlySpan<float> scanline, int x, int y, BrushWorkspace<TPixel> workspace)
        {
            var count = scanline.Length;
            var overlays = workspace.GetOverlays(count);
            var amounts = workspace.GetAmounts(count);
            if (!_invertible)
            {
                amounts.Clear();
                _blender.Blend(Configuration, destinationRow, destinationRow, overlays, amounts, workspace.GetBlendScratch(count, 3));
                return;
            }

            // Row-vector mapping of the device pixel centre back to pattern coordinates.
            var px = x + 0.5;
            var py = y + 0.5;
            var u = (px * _a) + (py * _c) + _e;
            var v = (px * _b) + (py * _d) + _f;
            for (var i = 0; i < count; i++, u += _a, v += _b)
            {
                var coverage = scanline[i];
                if (coverage <= 0)
                {
                    amounts[i] = 0;
                    overlays[i] = default;
                    continue;
                }

                var localX = u - _originX;
                localX -= Math.Floor(localX / _sizeX) * _sizeX;
                var localY = v - _originY;
                localY -= Math.Floor(localY / _sizeY) * _sizeY;
                var tileX = Math.Clamp((int)(localX / _sizeX * _tileWidth), 0, _tileWidth - 1);
                var tileY = Math.Clamp((int)(localY / _sizeY * _tileHeight), 0, _tileHeight - 1);
                var color = _tile[tileX, tileY];
                overlays[i] = TPixel.FromRgba32(color);
                amounts[i] = color.A == 0 ? 0 : coverage;
            }

            _blender.Blend(Configuration, destinationRow, destinationRow, overlays, amounts, workspace.GetBlendScratch(count, 3));
        }
    }
}
