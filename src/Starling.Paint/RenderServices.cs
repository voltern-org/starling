// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Canvas;
using Starling.Common.Image;
using Starling.Layout.Text;
using Starling.Paint.Backend;
using Starling.Paint.Canvas;

namespace Starling.Paint;

/// <summary>Factories bound together before script, layout and presentation. Each device belongs to one output.</summary>
public sealed record RenderServices(
    Func<IRenderDevice<BitmapView>> CreateBitmapDevice,
    Func<FontFaceRegistry?, ITextMeasurer> CreateMeasurer,
    Func<FontFaceRegistry, ICanvasRasterizer> CreateCanvas)
{
    internal static RenderServices Default(FontResolver fonts, Func<FontFaceRegistry?, PaintCaches> caches)
        => new(() => new BitmapRenderDevice(fonts, caches, useWebGpu: false),
            registry => PaintBackendSelector.CreateMeasurer(fonts, registry),
            static registry => new ImageSharpCanvasRasterizer(registry));
}
