// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Layout.Text;

namespace Starling.Paint.Backend;

/// <summary>
/// Pairs a paint backend with its matching text measurer so layout-time width
/// and raster-time glyphs always come from the same font stack. The registration
/// point a non-ImageSharp backend (e.g. Vello) plugs into — implement this and
/// add a <see cref="PaintBackendKind"/> arm in <see cref="PaintBackendSelector"/>.
/// </summary>
internal interface IPaintBackendFactory
{
    PaintBackendKind Kind { get; }

    IRenderDevice<BitmapView> CreateBitmapDevice(FontResolver fonts, Func<FontFaceRegistry?, PaintCaches> cachesFor);

    ITextMeasurer CreateMeasurer(FontResolver fonts, FontFaceRegistry? webFonts);
}
