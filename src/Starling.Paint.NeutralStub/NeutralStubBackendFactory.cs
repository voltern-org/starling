// SPDX-License-Identifier: Apache-2.0
using Starling.Layout.Text;
using Starling.Paint.Backend;

namespace Starling.Paint.NeutralStub;

/// <summary>
/// Uses <see cref="DefaultTextMeasurer"/> so the stub needs no font library.
/// Call <see cref="PaintBackendSelector.RegisterFactory"/> to make it selectable.
/// </summary>
internal sealed class NeutralStubBackendFactory : IPaintBackendFactory
{
    public PaintBackendKind Kind => PaintBackendKind.NeutralStub;

    public IPaintBackend CreateBackend(FontResolver fonts, FontFaceRegistry? webFonts, PaintCaches caches)
        => new NeutralStubPaintBackend();

    public ITextMeasurer CreateMeasurer(FontResolver fonts, FontFaceRegistry? webFonts)
        => DefaultTextMeasurer.Instance;
}
