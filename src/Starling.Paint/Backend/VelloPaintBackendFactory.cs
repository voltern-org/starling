// SPDX-License-Identifier: Apache-2.0
using Starling.Layout.Text;

namespace Starling.Paint.Backend;

internal sealed class VelloPaintBackendFactory : IPaintBackendFactory
{
    public PaintBackendKind Kind => PaintBackendKind.VelloCpu;

    public IPaintBackend CreateBackend(FontResolver fonts, FontFaceRegistry? webFonts, PaintCaches caches)
        => new VelloBackend(fonts, webFonts) { Caches = caches };

    public ITextMeasurer CreateMeasurer(FontResolver fonts, FontFaceRegistry? webFonts)
        => new VelloTextMeasurer(fonts, webFonts);
}
