// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using Starling.Paint.NeutralStub;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Paint.Tests.Architecture;

[TestClass]
public sealed class NeutralStubProofTests
{
    [TestMethod]
    public void Stub_backend_renders_a_display_list_via_the_neutral_seam()
    {
        var factory = new NeutralStubBackendFactory();
        PaintBackendSelector.RegisterFactory(factory);
        PaintBackendSelector.FactoryFor(PaintBackendKind.NeutralStub).Should().BeSameAs(factory);

        using var backend = factory.CreateBackend(FontResolver.Default, webFonts: null, new PaintCaches());
        var list = new PaintList();
        list.Add(new FillRect(new Rect(0, 0, 4, 4), CssColor.FromSrgb(1, 0, 0), FillRectPixelAlignment.Preserve));

        var bmp = backend.Render(list, new Rect(0, 0, 4, 4), 1f);

        bmp.Width.Should().Be(4);
        bmp.Height.Should().Be(4);
        var center = ((2 * 4) + 2) * 4;
        bmp.Rgba[center].Should().Be(255, "the red FillRect was consumed from the neutral display list");
        bmp.Rgba[center + 1].Should().Be(0);
        bmp.Rgba[center + 3].Should().Be(255);
    }

    [TestMethod]
    public void Stub_assembly_uses_only_renderer_neutral_types()
    {
        var asm = typeof(NeutralStubBackendFactory).Assembly;
        NeutralSeamTests.AssertNeutralSignatures(asm.GetTypes());
    }
}
