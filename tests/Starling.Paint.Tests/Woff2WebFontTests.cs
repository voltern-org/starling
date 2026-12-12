// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using AwesomeAssertions;
using Starling.Paint.Vello;
using Starling.Spec;

namespace Starling.Paint.Tests;

/// <summary>
/// WOFF2 web fonts registered through <see cref="FontFaceRegistry"/> keep
/// every glyph outline of the font they encode. The WOFF2 files are encoded
/// from the bundled fonts by <see cref="Woff2TestEncoder"/>.
/// </summary>
[TestClass]
public sealed class Woff2WebFontTests
{
    // Open Sans glyph indices: plusminus has simple components, Idieresis is a
    // composite of I and dieresis.
    private const int PlusMinus = 115;
    private const int Idieresis = 922;

    /// <summary>
    /// GitHub's Mona Sans has composite glyphs that reference a composite with
    /// a higher glyph index (Dcroat → Eth). Open Sans has none, so this test
    /// rewrites plusminus as a single reference to Idieresis.
    /// </summary>
    [SpecFact]
    [Spec("woff2", "https://www.w3.org/TR/WOFF2/", "#glyf_table_format")]
    public void Composite_glyph_that_references_a_later_composite_glyph_has_its_outline()
    {
        var ttf = BundledFont("OpenSans-Regular.ttf");
        var woff2 = Woff2TestEncoder.Encode(ttf, transformHmtx: false, new Dictionary<int, byte[]>
        {
            [PlusMinus] = SingleComponentGlyph(Woff2TestEncoder.Glyph(ttf, Idieresis), Idieresis),
        });

        using var registry = new FontFaceRegistry();
        registry.TryAdd(FontLookupTests.Face("Probe"), woff2).Should().BeTrue();
        var decoded = Woff2Decoder.Decode(woff2);

        Outline(LoadFont(decoded), PlusMinus).Should().Equal(
            Outline(LoadFont(ttf), Idieresis),
            "plusminus is now drawn as Idieresis");
        Outline(LoadFont(decoded), Idieresis + 1).Should().Equal(
            Outline(LoadFont(ttf), Idieresis + 1),
            "the glyphs after the forward reference keep their own outlines");
    }

    [SpecFact]
    [Spec("woff2", "https://www.w3.org/TR/WOFF2/", "#table_format")]
    [DataRow("OpenSans-Regular.ttf", false, 0f)]
    [DataRow("OpenSans-Regular.ttf", true, 0f)]
    [DataRow("Geist-Variable.ttf", true, 0f)]
    [DataRow("Geist-Variable.ttf", true, 800f)]
    [DataRow("GeistMono-Variable.ttf", true, 200f)]
    public void Woff2_encoded_bundled_font_decodes_to_the_same_glyphs_and_tables(string file, bool transformHmtx, float weight)
    {
        var ttf = BundledFont(file);
        using var registry = new FontFaceRegistry();
        var woff2 = Woff2TestEncoder.Encode(ttf, transformHmtx);
        registry.TryAdd(FontLookupTests.Face("Probe"), woff2).Should().BeTrue();
        var decoded = Woff2Decoder.Decode(woff2);

        var expectedFont = LoadFont(ttf, weight);
        var decodedFont = LoadFont(decoded, weight);
        for (var glyph = 0; glyph < Woff2TestEncoder.GlyphCount(ttf); glyph++)
        {
            Outline(decodedFont, glyph).Should().Equal(Outline(expectedFont, glyph), $"glyph {glyph} must keep its outline");
        }

        // glyf and loca are rebuilt and head carries a new checksum
        // adjustment. Every other table, hmtx included, is restored exactly.
        var expectedTables = Woff2TestEncoder.ReadTables(ttf);
        var decodedTables = Woff2TestEncoder.ReadTables(decoded);
        decodedTables.Keys.Should().BeEquivalentTo(expectedTables.Keys);
        foreach (var (tag, table) in expectedTables)
        {
            if (tag is "glyf" or "loca")
            {
                continue;
            }

            var expected = table.ToArray();
            var actual = decodedTables[tag].ToArray();
            if (tag == "head")
            {
                expected.AsSpan(8, 4).Clear();
                actual.AsSpan(8, 4).Clear();
            }

            actual.Should().Equal(expected, $"the {tag} table is not transformed");
        }
    }

    [TestMethod]
    public void Truncated_woff2_is_rejected_at_registration()
    {
        var woff2 = Woff2TestEncoder.Encode(BundledFont("OpenSans-Regular.ttf"), transformHmtx: true);
        using var registry = new FontFaceRegistry();

        registry.TryAdd(FontLookupTests.Face("Probe"), woff2.AsSpan(0, woff2.Length / 2))
            .Should().BeFalse("a truncated download must fall through to the next src entry");
    }

    private static byte[] SingleComponentGlyph(byte[] componentRecord, int componentIndex)
    {
        // The replacement must inherit the component's left bearing as well as its contours.
        const ushort ArgsAreWords = 0x0001, ArgsAreXyValues = 0x0002, UseMyMetrics = 0x0200;
        var record = new byte[18];
        BinaryPrimitives.WriteInt16BigEndian(record, -1);
        componentRecord.AsSpan(2, 8).CopyTo(record.AsSpan(2));
        BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(10), ArgsAreWords | ArgsAreXyValues | UseMyMetrics);
        BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(12), (ushort)componentIndex);
        return record;
    }

    private static Font LoadFont(byte[] bytes, float weight = 0)
    {
        return weight == 0
            ? Font.FromBytes(bytes, 1000)
            : new Font(FontSource.Decode(bytes), 1000, new Dictionary<string, float> { ["wght"] = weight });
    }

    private static double[] Outline(Font font, int glyph) =>
        TextPathRenderer.Outline(font, (ushort)glyph).Commands.ToArray();

    private static byte[] BundledFont(string file)
    {
        var assembly = typeof(FontFaceRegistry).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith(file, StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
