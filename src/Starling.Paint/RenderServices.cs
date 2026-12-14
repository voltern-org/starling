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
    /// <summary>Loads the default font tables and initializes text shaping without a page or bitmap device.</summary>
    public static void PrepareDefaultText(float fontSize)
    {
        if (PaintBackendSelector.Selected == PaintBackendKind.ImageSharp)
        {
            // Inline layout measures a space before breaking lines.
            using var measurer = new ImageSharpTextMeasurer();
            measurer.MeasureWidth(" ", fontSize, FontSpec.Default);
        }
    }

    internal static RenderServices Default(FontResolver fonts, Func<FontFaceRegistry?, PaintCaches> caches)
        => new(() => new BitmapRenderDevice(fonts, caches, useWebGpu: false),
            registry => PaintBackendSelector.CreateMeasurer(fonts, registry),
            static registry => new ImageSharpCanvasRasterizer(registry));
}
