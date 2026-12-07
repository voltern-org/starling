using AwesomeAssertions;

namespace Starling.Codecs.Tests;

/// <summary>
/// Magic-byte sniffer tests. These are pure logic — no native codec — so they
/// run identically on every OS.
/// </summary>
[TestClass]
public sealed class ImageFormatSnifferTests
{
    [TestMethod]
    public void DetectsPng()
    {
        byte[] header = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00];
        ImageFormatSniffer.Detect(header).Should().Be(ImageFormat.Png);
    }

    [TestMethod]
    public void DetectsJpeg()
    {
        byte[] header = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
        ImageFormatSniffer.Detect(header).Should().Be(ImageFormat.Jpeg);
    }

    [TestMethod]
    public void DetectsWebp()
    {
        ImageFormatSniffer.Detect("RIFF\x24\0\0\0WEBPVP8L"u8).Should().Be(ImageFormat.Webp);
    }

    [TestMethod]
    public void RiffWithoutAVp8ChunkIsNotWebp()
    {
        // [Spec] MIME Sniffing §6.1: the WebP pattern includes "VP" after "WEBP".
        ImageFormatSniffer.Detect("RIFF\x24\0\0\0WEBPXXXX"u8).Should().Be(ImageFormat.Unknown);
    }

    [TestMethod]
    public void DetectsIcoAndCur()
    {
        // [Spec] MIME Sniffing §6.1: 00 00 01 00 and 00 00 02 00 are image/x-icon.
        ImageFormatSniffer.Detect([0, 0, 1, 0, 1, 0]).Should().Be(ImageFormat.Ico);
        ImageFormatSniffer.Detect([0, 0, 2, 0, 1, 0]).Should().Be(ImageFormat.Ico);
        ImageFormatSniffer.Detect([0, 0, 3, 0, 1, 0]).Should().Be(ImageFormat.Unknown);
    }

    [TestMethod]
    public void DetectsAvifByMajorBrand()
    {
        ImageFormatSniffer.Detect(TestImages.Fixture("quad.avif")).Should().Be(ImageFormat.Avif);
        ImageFormatSniffer.Detect(TestImages.Fixture("orange10.avif")).Should().Be(ImageFormat.Avif);
    }

    [TestMethod]
    public void DetectsAvifByCompatibleBrand()
    {
        ImageFormatSniffer.Detect(Ftyp("mif1", "miaf", "avif")).Should().Be(ImageFormat.Avif);
        ImageFormatSniffer.Detect(Ftyp("msf1", "avis")).Should().Be(ImageFormat.Avif);
    }

    [TestMethod]
    public void HeicAndMp4AreNotAvif()
    {
        ImageFormatSniffer.Detect(Ftyp("heic", "mif1", "heic")).Should().Be(ImageFormat.Unknown);
        ImageFormatSniffer.Detect(Ftyp("isom", "isom", "mp41")).Should().Be(ImageFormat.Unknown);
    }

    [TestMethod]
    public void FtypBoxLongerThanTheDataIsNotAvif()
    {
        var box = Ftyp("avif", "mif1");
        ImageFormatSniffer.Detect(box.AsSpan(0, box.Length - 4)).Should().Be(ImageFormat.Unknown);
    }

    /// <summary>An ISO base media file type box: major brand, minor version
    /// 0, then the compatible brands.</summary>
    private static byte[] Ftyp(string major, params string[] compatible)
    {
        var box = new byte[16 + (compatible.Length * 4)];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
        "ftyp"u8.CopyTo(box.AsSpan(4));
        System.Text.Encoding.ASCII.GetBytes(major).CopyTo(box, 8);
        for (var i = 0; i < compatible.Length; i++)
        {
            System.Text.Encoding.ASCII.GetBytes(compatible[i]).CopyTo(box, 16 + (i * 4));
        }

        return box;
    }

    [TestMethod]
    public void DetectsGif()
    {
        ImageFormatSniffer.Detect("GIF89a"u8).Should().Be(ImageFormat.Gif);
        ImageFormatSniffer.Detect("GIF87a"u8).Should().Be(ImageFormat.Gif);
    }

    [TestMethod]
    public void DetectsBmp()
    {
        ImageFormatSniffer.Detect("BM\x00\x00"u8).Should().Be(ImageFormat.Bmp);
    }

    [TestMethod]
    public void UnknownForGarbage()
    {
        byte[] garbage = [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B];
        ImageFormatSniffer.Detect(garbage).Should().Be(ImageFormat.Unknown);
    }

    [TestMethod]
    public void UnknownForEmpty()
    {
        ImageFormatSniffer.Detect(ReadOnlySpan<byte>.Empty).Should().Be(ImageFormat.Unknown);
    }

    [TestMethod]
    public void UnknownForTruncatedHeader()
    {
        // PNG signature is 8 bytes; 4 is not enough to match.
        byte[] partial = [0x89, 0x50, 0x4E, 0x47];
        ImageFormatSniffer.Detect(partial).Should().Be(ImageFormat.Unknown);
    }

    // --- SVG detection ------------------------------------------------------

    [TestMethod]
    public void DetectsSvgRootElement()
    {
        ImageFormatSniffer.LooksLikeSvg("<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>"u8)
            .Should().BeTrue();
    }

    [TestMethod]
    public void DetectsSvgWithXmlProlog()
    {
        ImageFormatSniffer.LooksLikeSvg("<?xml version=\"1.0\"?>\n<svg></svg>"u8)
            .Should().BeTrue();
    }

    [TestMethod]
    public void DetectsSvgWithLeadingWhitespaceAndBom()
    {
        // UTF-8 BOM (EF BB BF), then whitespace, then the root element.
        byte[] bytes = [0xEF, 0xBB, 0xBF, (byte)' ', (byte)'\n', (byte)'<', (byte)'s', (byte)'v', (byte)'g', (byte)'>'];
        ImageFormatSniffer.LooksLikeSvg(bytes).Should().BeTrue();
    }

    [TestMethod]
    public void DetectsSvgWithDoctype()
    {
        ImageFormatSniffer.LooksLikeSvg(
            "<!DOCTYPE svg PUBLIC \"-//W3C//DTD SVG 1.1//EN\" \"svg11.dtd\">\n<svg/>"u8)
            .Should().BeTrue();
    }

    [TestMethod]
    public void DetectsSvgWithLeadingComment()
    {
        ImageFormatSniffer.LooksLikeSvg("<!-- generator --><svg></svg>"u8)
            .Should().BeTrue();
    }

    [TestMethod]
    public void DetectsSvgWithLongIllustratorGeneratorCommentAndCrlf()
    {
        // Regression: Adobe Illustrator emits an XML declaration followed by a
        // long generator comment before the <svg> root, using CRLF line endings.
        // This is exactly what mcmaster.com serves (e.g. MastheadLogo.svg) — the
        // "<svg" token sits ~136 bytes in, past the original 64-byte sniff
        // window, so these real-world files were misclassified as Unknown and
        // failed to decode. Build the bytes in-code so git line-ending
        // normalization can't mask the CRLF that triggers the boundary.
        const string header =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
            "<!-- Generator: Adobe Illustrator 19.1.0, SVG Export Plug-In . SVG Version: 6.00 Build 0)  -->\r\n" +
            "<svg version=\"1.1\" xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 456.5 65.7\">" +
            "<rect width=\"10\" height=\"10\"/></svg>";
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(header);

        ImageFormatSniffer.LooksLikeSvg(bytes).Should().BeTrue();
    }

    [TestMethod]
    public void DoesNotDetectPlainXmlAsSvg()
    {
        // An XML document that is clearly not SVG must not sniff as SVG.
        ImageFormatSniffer.LooksLikeSvg("<?xml version=\"1.0\"?><note><to>x</to></note>"u8)
            .Should().BeFalse();
    }

    [TestMethod]
    public void DistinguishesSvgMarkupFromPng()
    {
        ImageFormatSniffer.LooksLikeSvg("<svg></svg>"u8).Should().BeTrue();
        // Raster signatures must not be mistaken for SVG.
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        ImageFormatSniffer.LooksLikeSvg(png).Should().BeFalse();
    }
}
