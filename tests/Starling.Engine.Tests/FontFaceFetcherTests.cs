// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;
using Starling.Css.FontFace;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Css.Media;
using Starling.Css.Parser;
using Starling.Layout.Text;
using Starling.Paint;
using Starling.Spec;
using Starling.Url;

namespace Starling.Engine.Tests;

/// <summary>
/// Which <c>src</c> entry an <c>@font-face</c> rule resolves to. Each test
/// serves two different bundled fonts from a temporary directory and checks
/// which one the declared family measures as.
/// </summary>
[TestClass]
[Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#font-face-src-parsing")]
public sealed class FontFaceFetcherTests
{
    private const string OpenSans = "open-sans.ttf";
    private const string Geist = "geist.ttf";
    private const string Probe = "Build and ship software";

    private string _directory = string.Empty;

    [TestInitialize]
    public void WriteFonts()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"starling-fontface-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        File.WriteAllBytes(Path.Combine(_directory, OpenSans), BundledFontBytes("OpenSans-Regular.ttf"));
        File.WriteAllBytes(Path.Combine(_directory, Geist), BundledFontBytes("Geist-Variable.ttf"));
    }

    [TestCleanup]
    public void DeleteFonts()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // best-effort
        }
    }

    [SpecFact]
    public async Task Legacy_variations_format_string_is_accepted()
    {
        using var registry = await FetchAsync(
            """@font-face { font-family: Face; src: url(geist.ttf) format("woff2-variations"); }""");

        ShouldResolveTo(registry, Geist);
    }

    [SpecFact]
    public async Task Every_legacy_variations_format_string_is_accepted()
    {
        foreach (var format in new[] { "woff-variations", "truetype-variations", "opentype-variations" })
        {
            using var registry = await FetchAsync(
                $$"""@font-face { font-family: Face; src: url(geist.ttf) format("{{format}}"); }""");

            ShouldResolveTo(registry, Geist);
        }
    }

    /// <summary>
    /// github.com's rule. A string that is not one of the format strings is an
    /// unsupported format, so the source is dropped and the next one is used.
    /// </summary>
    [SpecFact]
    public async Task String_with_supports_clause_is_an_unknown_format_and_the_next_source_is_used()
    {
        using var registry = await FetchAsync(
            """
            @font-face{font-family:Face;src:url(open-sans.ttf)format("woff2 supports variations"),url(geist.ttf)format("woff2-variations");font-weight:200 900}
            """);

        ShouldResolveTo(registry, Geist);
    }

    [SpecFact]
    public async Task Supports_clause_outside_the_format_string_is_accepted()
    {
        using var registry = await FetchAsync(
            """@font-face { font-family: Face; src: url(geist.ttf) format("woff2" supports variations); }""");

        ShouldResolveTo(registry, Geist);
    }

    [SpecFact]
    public async Task Unknown_format_is_skipped_for_the_next_source()
    {
        using var registry = await FetchAsync(
            """
            @font-face { font-family: Face; src: url(open-sans.ttf) format("no-such-format"), url(geist.ttf) format("truetype"); }
            """);

        ShouldResolveTo(registry, Geist);
    }

    [SpecFact]
    public async Task Format_directly_after_url_is_parsed()
    {
        using var registry = await FetchAsync(
            """@font-face{font-family:Face;src:url(open-sans.ttf)format("embedded-opentype"),url(geist.ttf)format("woff2")}""");

        ShouldResolveTo(registry, Geist);
    }

    [SpecFact]
    public async Task Format_this_engine_cannot_decode_is_skipped_for_the_next_source()
    {
        foreach (var format in new[] { "svg", "embedded-opentype", "collection" })
        {
            using var registry = await FetchAsync(
                $$"""@font-face { font-family: Face; src: url(open-sans.ttf) format({{format}}), url(geist.ttf) format(truetype); }""");

            ShouldResolveTo(registry, Geist);
        }
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#local-font-fallback")]
    public async Task Local_source_that_is_not_installed_falls_through_to_the_url_source()
    {
        using var registry = await FetchAsync(
            """@font-face { font-family: Face; src: local(sans-serif), local("Starling No Such Face 7f3a"), url(geist.ttf); }""");

        ShouldResolveTo(registry, Geist);
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#local-font-fallback")]
    public async Task Face_with_only_uninstalled_local_sources_resolves_to_no_source()
    {
        using var registry = await FetchAsync(
            """@font-face { font-family: Face; src: local("Starling No Such Face 7f3a"), local("Starling No Such Face 7f3b"); }""");

        ShouldFallBack(registry);
    }

    [SpecFact]
    public async Task Format_keyword_with_supported_tech_is_accepted()
    {
        using var registry = await FetchAsync(
            """@font-face { font-family: Face; src: url(geist.ttf) format(truetype) tech(variations, features-opentype); }""");

        ShouldResolveTo(registry, Geist);
    }

    [SpecFact]
    public async Task Unsupported_tech_is_skipped_for_the_next_source()
    {
        using var registry = await FetchAsync(
            """
            @font-face { font-family: Face; src: url(open-sans.ttf) format(truetype) tech(incremental), url(geist.ttf) format(truetype); }
            """);

        ShouldResolveTo(registry, Geist);
    }

    [SpecFact]
    public async Task Unknown_tech_is_skipped_for_the_next_source()
    {
        using var registry = await FetchAsync(
            """
            @font-face { font-family: Face; src: url(open-sans.ttf) tech(no-such-tech), url(geist.ttf); }
            """);

        ShouldResolveTo(registry, Geist);
    }

    [SpecFact]
    public async Task Face_with_only_unsupported_formats_resolves_to_no_source()
    {
        using var registry = await FetchAsync(
            """
            @font-face { font-family: Face; src: url(geist.ttf) format("woff2 supports variations"), url(geist.ttf) format("embedded-opentype"); }
            """);

        ShouldFallBack(registry);
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#src-desc")]
    public async Task Undecodable_font_falls_through_to_the_next_source()
    {
        File.WriteAllText(Path.Combine(_directory, "broken.woff2"), "not a font");

        using var registry = await FetchAsync(
            """@font-face { font-family: Face; src: url(broken.woff2) format("woff2"), url(geist.ttf); }""");

        ShouldResolveTo(registry, Geist);
    }

    private async Task<FontFaceRegistry> FetchAsync(string css)
    {
        var sheetUrl = UrlParser.Parse(new Uri(Path.Combine(_directory, "sheet.css")).AbsoluteUri).Value;
        var registry = new FontFaceRegistry();
        using var fetcher = new FontFaceFetcher(
            NullLoggerFactory.Instance,
            () => throw new InvalidOperationException("file: sources must not reach the HTTP client"),
            TestFetchClients.Create(sheetUrl, Origin.Of(sheetUrl)));

        await fetcher.FetchAllAsync([(CssParser.ParseStyleSheet(css), sheetUrl)], MediaContext.Default, registry, () => [new FontUse(FaceSpec, CodePoints: null)], CancellationToken.None);
        return registry;
    }

    private void ShouldResolveTo(FontFaceRegistry registry, string fontFile)
    {
        var expected = MeasureFont(fontFile);
        expected.Should().NotBe(FallbackWidth(), $"{fontFile} must measure apart from the fallback face");

        MeasureFace(registry).Should().Be(expected, $"the face resolves to {fontFile}");
    }

    /// <summary>
    /// Fallback tests name only Geist sources: the fallback face is bundled
    /// Open Sans, so a wrongly selected Open Sans source would measure the same.
    /// </summary>
    private void ShouldFallBack(FontFaceRegistry registry)
    {
        var fallback = FallbackWidth();
        fallback.Should().NotBe(MeasureFont(Geist), "a selected Geist source must measure apart from the fallback face");

        MeasureFace(registry).Should().Be(fallback, "no source is selected, so the family falls back");
    }

    private double MeasureFont(string fontFile)
    {
        using var registry = new FontFaceRegistry();
        registry.TryAdd(new WebFontFace("Face", default, UnicodeRange: null, FontDisplay.Auto), File.ReadAllBytes(Path.Combine(_directory, fontFile)))
            .Should().BeTrue();

        return MeasureFace(registry);
    }

    private static double FallbackWidth()
    {
        using var empty = new FontFaceRegistry();
        return MeasureFace(empty);
    }

    private static double MeasureFace(FontFaceRegistry registry)
    {
        using var measurer = new VelloTextMeasurer(webFonts: registry);
        return measurer.MeasureWidth(Probe, 32, FaceSpec);
    }

    private static readonly FontSpec FaceSpec = new(["Face"], FontSelection.Default, []);

    private static byte[] BundledFontBytes(string suffix)
    {
        var assembly = typeof(FontFaceRegistry).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .First(name => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
