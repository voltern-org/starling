using System.Buffers.Binary;
using AwesomeAssertions;
using Starling.Common.Text;
using Starling.Css.FontFace;
using Starling.Css.FontLoading;
using Starling.Layout.Text;
using Starling.Paint.Vello;
using Starling.Spec;
namespace Starling.Paint.Tests;

/// <summary>
/// Font resolution through <see cref="FontSelector"/>: installed and bundled
/// families, CSS generic families, web font faces and their fallback.
/// </summary>
[TestClass]
public sealed class FontLookupTests
{
    private const float Size = 16f;

    /// <summary>Bundled OpenSans-Regular guarantees a font always resolves.</summary>
    [TestMethod]
    public void Bundled_open_sans_is_an_installed_family()
    {
        FontFaceRegistry.IsInstalledFamily("Open Sans").Should().BeTrue(
            "OpenSans is the deterministic fallback face the engine ships with");
    }

    /// <summary>
    /// Skip on platforms where the host has no installed sans-serif (sandboxed
    /// CI without any system fonts). The probe consults
    /// <see cref="InstalledFonts.SystemFaces"/> directly so a regression that prevents the
    /// lookup from consulting system fonts fails the test rather than
    /// skipping it.
    /// </summary>
    [TestMethod]
    public void Generic_sans_serif_resolves_to_a_system_family_when_available()
    {
        if (!(HostHasInstalledSansSerif())) { Assert.Inconclusive("no major system sans-serif installed on this host; nothing to assert"); return; }

        var font = Resolve(Spec(["sans-serif"]));

        // sans-serif must expand to a non-OpenSans system family when one is
        // present. Resolving to OpenSans on a host that has Helvetica/Arial
        // is the regression this test guards against.
        font.FamilyName.Should().NotContain("Open Sans",
            "sans-serif should expand to a system family on a host that has one — the regression collapsed it back to bundled OpenSans");
    }

    /// <summary>
    /// The regression: h1 elements rendered as OpenSans Regular because no
    /// Bold face was registered. Verifies that a Bold request lands on a
    /// real Bold face (whichever family resolves on this host).
    /// </summary>
    [TestMethod]
    public void Bold_request_resolves_to_a_bold_face_when_one_exists()
    {
        if (!SansSerifFamilyHasStyle("Bold")) { Assert.Inconclusive("the host's sans-serif family has no Bold face; can't verify Bold selection"); return; }

        var font = Resolve(Spec(["sans-serif"], weight: 700));

        font.SyntheticBold.Should().BeFalse();
        font.Variations.GetValueOrDefault("wght", font.Source.Description.Traits.Weight.Min).Should().Be(700f,
            "a CSS Bold spec must round-trip to a real Bold face — synthesised bold doesn't fix the regression");
    }

    /// <summary>
    /// Some system families also carry width variants of a style. macOS
    /// HelveticaNeue.ttc files "Condensed Bold" under the "Helvetica Neue"
    /// family as a second Bold face. With <c>font-stretch: normal</c>, a Bold request must land
    /// on the normal-width Bold face.
    /// </summary>
    [TestMethod]
    [Spec("css-fonts-4", "https://www.w3.org/TR/css-fonts-4/#font-style-matching", section: "5.2")]
    public void Bold_request_skips_width_variant_faces_in_the_same_family()
    {
        var families = SystemFamiliesWithNormalAndWidthVariantBold();
        if (families.Count == 0) { Assert.Inconclusive("no system family with both a normal and a width-variant Bold face on this host"); return; }

        foreach (var family in families)
        {
            var font = Resolve(Spec([family], weight: 700));

            font.Source.Description.Names.Subfamily.Should().Be("Bold",
                $"a Bold request for {family} must resolve to its normal-width Bold face, not {font.Source.Description.Names.FullName}");
        }
    }

    /// <summary>
    /// Installed families are matched on the weights their OS/2 tables
    /// declare, so a request for 300 or 500 lands on the Light or Medium face
    /// rather than on Regular. macOS Helvetica Neue ships both.
    /// </summary>
    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#font-style-matching")]
    [DataRow(300f, "Light")]
    [DataRow(500f, "Medium")]
    [DataRow(700f, "Bold")]
    public void Installed_family_weight_selects_the_face_with_that_weight(float weight, string subfamily)
    {
        if (!HostHasFace("Helvetica Neue", subfamily)) { Assert.Inconclusive($"Helvetica Neue {subfamily} is not installed on this host"); return; }

        Resolve(Spec(["Helvetica Neue"], weight)).Source.Description.Names.Subfamily.Should().Be(subfamily);
    }

    private static bool HostHasFace(string family, string subfamily) =>
        InstalledFonts.SystemFaces.Any(entry => entry.Names.Family == family && entry.Names.Subfamily == subfamily);

    /// <summary>Same regression, italic variant.</summary>
    [TestMethod]
    public void Italic_request_resolves_to_an_italic_face_when_one_exists()
    {
        if (!SansSerifFamilyHasStyle("Italic")) { Assert.Inconclusive("the host's sans-serif family has no Italic face; can't verify Italic selection"); return; }

        var font = Resolve(Spec(["sans-serif"], style: FontStyleRequest.Italic));

        font.SyntheticOblique.Should().BeFalse();
        font.Source.Description.Traits.Slope.Kind.Should().Be(FontStyleKind.Italic,
            "a CSS Italic spec must round-trip to a real Italic face");
    }

    /// <summary>
    /// Unknown family names are expected to fall through to the bundled
    /// OpenSans rather than throwing — keeps obscure or platform-specific
    /// families from blowing up the renderer.
    /// </summary>
    [TestMethod]
    public void Unknown_family_falls_back_to_bundled_open_sans()
    {
        var font = Resolve(Spec(["This Family Definitely Does Not Exist 12345"]));

        font.FamilyName.Should().Contain("Open Sans",
            "the bundled OpenSans is the documented terminal fallback");
    }

    /// <summary>
    /// Two specs that differ only in weight must produce
    /// fonts with different advance widths — proof that the lookup is
    /// actually pulling a different face, not synthesising weight via stroke
    /// width. This is the failure mode the regression bisects on: without the
    /// fix, both renders measured to the same width because both resolved to
    /// OpenSans Regular.
    /// </summary>
    [TestMethod]
    public void Bold_and_regular_measure_different_widths()
    {
        if (!SansSerifFamilyHasStyle("Bold")) { Assert.Inconclusive("the host's sans-serif family has no Bold face; can't compare Regular vs Bold metrics"); return; }

        const string Probe = "The quick brown fox jumps over the lazy dog";
        var regularFont = Resolve(Spec(["sans-serif"]));
        var boldFont = Resolve(Spec(["sans-serif"], weight: 700));

        var regularWidth = VelloTextMeasurer.ShapeRun(Probe, regularFont, false, 0).Advance;
        var boldWidth = VelloTextMeasurer.ShapeRun(Probe, boldFont, false, 0).Advance;

        boldWidth.Should().NotBe(regularWidth,
            "bold and regular faces must produce different advance widths; identical means we fell back to the same Regular face");
    }

    /// <summary>
    /// Probes the host's installed font collection directly (independent of
    /// <see cref="FontSelector"/>), so a regression that ignores
    /// system fonts fails the dependent test rather than skipping it.
    /// </summary>
    private static bool HostHasInstalledSansSerif() => InstalledFonts.SystemFaces.Any(entry =>
        entry.Names.Family is "Helvetica Neue" or "Helvetica" or "Arial" or "Segoe UI" or "DejaVu Sans" or "Liberation Sans" or "Inter");

    private static List<string> SystemFamiliesWithNormalAndWidthVariantBold()
    {
        return InstalledFonts.SystemFaces.Where(entry => entry.Handle.Traits.Weight.Min == 700
                && entry.Handle.Traits.Slope.Kind == FontStyleKind.Normal)
            .GroupBy(entry => entry.Names.Family, StringComparer.Ordinal)
            .Where(group => group.Any(entry => entry.Names.Subfamily == "Bold")
                && group.Any(entry => entry.Names.Subfamily.Contains("Condensed", StringComparison.OrdinalIgnoreCase)
                    || entry.Names.Subfamily.Contains("Narrow", StringComparison.OrdinalIgnoreCase)))
            .Select(group => group.Key).ToList();
    }

    // CSS Fonts 4 §5.2 picks a style within the family that sans-serif resolves to, and does not move to another
    // family that has the style. The probe reads the first installed family of the generic list from the host's
    // font collection, not through FontSelector, so a selector regression fails the dependent test.
    private static bool SansSerifFamilyHasStyle(string style)
    {
        foreach (var name in FontLookup.ExpandGeneric("sans-serif"))
        {
            if (InstalledFonts.SystemFaces.Any(entry => entry.Names.Family == name))
            {
                return HostHasFace(name, style) || (style == "Italic" && HostHasFace(name, "Oblique"));
            }
        }

        return false;
    }
    /// <summary>
    /// Font bytes registered through the per-document registry resolve for
    /// the family the <c>@font-face</c> rule names. The bytes are the bundled
    /// Open Sans.
    /// </summary>
    [TestMethod]
    public void Registered_web_font_resolves_for_its_css_family()
    {
        using var registry = new FontFaceRegistry();
        registry.TryAdd(Face("WebProbe"), BundledOpenSansBytes()).Should().BeTrue(
            "the bundled OpenSans is valid font data and should register cleanly");

        Resolve(Spec(["WebProbe", "Geist"]), registry).FamilyName.Should().Contain("Open Sans");
    }

    /// <summary>
    /// Google Fonts splits a family into one <c>@font-face</c> per script
    /// subset, each with a <c>unicode-range</c>. The first available font is
    /// the first face whose range holds the space (CSS Fonts 4 §5.2), so a
    /// subset that cannot serve Basic Latin never becomes the primary font
    /// and ASCII text does not render as .notdef boxes.
    /// </summary>
    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#first-available-font")]
    public void Subset_face_without_the_space_is_not_the_primary_font()
    {
        using var registry = new FontFaceRegistry();
        registry.TryAdd(Face("Probe", new UnicodeRangeSet([(0x0400, 0x04FF)])), BundledOpenSansBytes())
            .Should().BeTrue("the bytes are valid OpenSans; the subset face registers");

        Resolve(Spec(["Probe", "Geist"]), registry).FamilyName.Should().Be("Geist");
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#font-matching-algorithm")]
    public void Earlier_subset_supplies_glyphs_missing_from_the_primary_face()
    {
        using var registry = new FontFaceRegistry();
        registry.TryAdd(Face("Greek", new UnicodeRangeSet([(0x0370, 0x03FF)])), BundledOpenSansBytes())
            .Should().BeTrue();
        var font = Resolve(Spec(["Greek", "Geist"]), registry);

        // Geist covers Latin and lacks Greek capital gamma. The Greek subset
        // precedes Geist but cannot be primary because it omits the space.
        var run = VelloTextMeasurer.ShapeRun("AΓ", font, false, 0);
        var glyphs = run.PaintGlyphs;
        glyphs.Length.Should().Be(2);
        run.Faces[glyphs[0].Face].FamilyName.Should().Be("Geist");
        run.Faces[glyphs[1].Face].FamilyName.Should().Be("Open Sans");
        glyphs[1].GlyphId.Should().NotBe(0);
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#first-available-font")]
    public void Subset_face_that_covers_basic_latin_is_the_primary_font()
    {
        using var registry = new FontFaceRegistry();
        registry.TryAdd(Face("Probe", new UnicodeRangeSet([(0x0000, 0x00FF)])), BundledOpenSansBytes()).Should().BeTrue();

        Resolve(Spec(["Probe", "Geist"]), registry).FamilyName.Should().Contain("Open Sans");
    }

    [TestMethod]
    [Spec("css-fonts-4", "https://www.w3.org/TR/css-fonts-4/#font-matching-algorithm", section: "5")]
    public void Installed_families_supply_missing_glyphs_without_a_native_matcher()
    {
        var geist = Resolve(Spec(["Geist"]));
        var openSans = Resolve(Spec(["Open Sans"]));
        var font = WithFallback(geist, [Entry(geist), Entry(openSans)]);
        var run = VelloTextMeasurer.ShapeRun("AΓ", font, false, 0);
        var glyphs = run.PaintGlyphs;

        glyphs.Length.Should().Be(2);
        run.Faces[glyphs[0].Face].Data.Should().BeSameAs(geist.Data);
        run.Faces[glyphs[1].Face].Data.Should().BeSameAs(openSans.Data);
        glyphs[1].GlyphId.Should().NotBe(0);
    }

    [TestMethod]
    [Spec("css-fonts-4", "https://www.w3.org/TR/css-fonts-4/#font-matching-algorithm", section: "5")]
    [Spec("opentype-cmap", "https://learn.microsoft.com/en-us/typography/opentype/spec/cmap", "#windows-platform-platform-id--3")]
    public void Fallback_checks_symbol_fonts_when_the_primary_face_lacks_the_glyph()
    {
        var geist = Resolve(Spec(["Geist"]));

        // Mark Open Sans's only cmap record as Windows Symbol. Its ranges alone
        // cannot rule out a glyph because symbol fonts can remap characters.
        var bytes = BundledOpenSansBytes();
        var record = bytes.AsSpan().IndexOf("cmap"u8);
        var cmap = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(record + 8));
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(cmap + 6), 0);
        var symbol = Font.FromBytes(bytes, Size);
        var font = WithFallback(geist, [Entry(geist), Entry(symbol)]);
        font.Resolve('Γ').Data.Should().BeSameAs(symbol.Data);
        font.Resolve('A').Data.Should().BeSameAs(geist.Data);
        font.Resolve(0x1F4C8).Source.HasGlyph(0x1F4C8).Should().BeFalse();
    }

    [TestMethod]
    [Spec("opentype-cmap", "https://learn.microsoft.com/en-us/typography/opentype/spec/cmap", "#format-12-segmented-coverage")]
    public void Fallback_finds_supplementary_ideographs_in_a_font_collection()
    {
        var chinese = InstalledFonts.SystemFaces.Where(entry => entry.Names.Family == "Noto Sans CJK SC").ToArray();
        if (chinese.Length == 0)
        {
            Assert.Inconclusive("Requires Noto Sans CJK SC.");
        }

        var geist = Resolve(Spec(["Geist"]));
        var font = WithFallback(geist, [Entry(geist), .. chinese]);
        font.Resolve(0x2000B).FamilyName.Should().Be("Noto Sans CJK SC");
    }

    private static InstalledFonts.Entry Entry(Font font) => new(font.Source.Description.Names,
        FontFaceHandle.FromSource(font.Source.Description.Traits, null, font.Source));

    private static Font WithFallback(Font primary, InstalledFonts.Entry[] entries)
    {
        var selector = new FontSelector(null, new Dictionary<string, FontFaceHandle[]>(), new(() => new SystemFontFallback(entries)));
        return selector.Resolve(Spec([primary.FamilyName]), Size);
    }

    [TestMethod]
    [Spec("css-fonts-4", "https://www.w3.org/TR/css-fonts-4/#font-matching-algorithm", section: "5")]
    public void Mac_Catalyst_font_files_cover_Arabic_and_simplified_Chinese()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsMacCatalyst())
        {
            Assert.Inconclusive("Requires the Mac system fonts.");
        }

        var font = WithFallback(Resolve(Spec(["Open Sans"])), InstalledFonts.Discover(MacCatalystFonts.Files()));
        foreach (var text in new[]
        {
            "هذا النطاق مُخصص للاستخدام في أمثلة التوثيق دون الحاجة إلى إذن. هذه ليست خدمة، يُرجى تجنب الاعتماد عليها لأغراض الاختبار والمراقبة.",
            "该域名仅用于文档示例，无需获得许可。这并非一项服务，请勿将其用于测试和监控目的。",
        })
        {
            var glyphs = VelloTextMeasurer.ShapeRun(text, font, false, 0).PaintGlyphs;
            glyphs.Length.Should().BeGreaterThan(0);
            foreach (var glyph in glyphs)
            {
                glyph.GlyphId.Should().NotBe(0, $"the font must cover {text}");
            }
        }
    }

    /// <summary>
    /// Mirrors Google Fonts' document order — non-Latin subsets first, the Latin
    /// subset last. ASCII must shape to real glyphs from the Latin face.
    /// </summary>
    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#composite-fonts")]
    public void Latin_subset_serves_ascii_when_a_non_latin_subset_is_registered_first()
    {
        var bytes = BundledOpenSansBytes();
        using var registry = new FontFaceRegistry();
        registry.TryAdd(Face("Probe", new UnicodeRangeSet([(0x0400, 0x04FF)])), bytes);
        registry.TryAdd(Face("Probe", new UnicodeRangeSet([(0x0000, 0x00FF)])), bytes);

        var font = Resolve(Spec(["Probe", "Geist"]), registry);

        font.FamilyName.Should().Contain("Open Sans");
        VelloTextMeasurer.ShapeRun("netclaw init", font, false, 0).Advance
            .Should().BeGreaterThan(0, "ASCII must shape to real glyphs from the Latin face");
    }

    /// <summary>
    /// A family the font library lists but cannot load is unavailable, so
    /// matching moves on to the next family. The broken family is Open Sans
    /// with its <c>loca</c> table directory entry renamed; the collection
    /// lists it by name and the face throws only when its tables load.
    /// </summary>
    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#font-style-matching")]
    public void Family_whose_face_cannot_load_is_skipped_for_the_next_family()
    {
        var broken = FontFaceHandle.FromBytes(FontFaceTraits.Default, unicodeRange: null, BundledOpenSansWithRenamedTable("loca"u8));
        var selector = new FontSelector(registry: null, new Dictionary<string, FontFaceHandle[]> { ["Broken"] = [broken] }, SystemFontFallback.Default);

        FontSpec[] specs = [Spec(["Broken", "Geist"]), Spec(["Broken", "Geist"], weight: 700)];
        foreach (var spec in specs)
        {
            var font = selector.Resolve(spec, Size);

            font.FamilyName.Should().Be("Geist");
            VelloTextMeasurer.ShapeRun("Hello", font, false, 0).Advance
                .Should().BeGreaterThan(0);
        }
    }

    /// <summary>
    /// When macOS lists an unreadable PingFang SC face, use the next family.
    /// </summary>
    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#font-style-matching")]
    public void Installed_family_that_cannot_load_measures_as_the_next_family()
    {
        if (!InstalledFamilyFailsToLoad("PingFang SC")) { Assert.Inconclusive("PingFang SC is not installed, or it loads on this host"); return; }

        using var measurer = new VelloTextMeasurer();
        const string Text = "你好，世界 Hello";

        measurer.MeasureWidth(Text, Size, Spec(["PingFang SC", "Geist"]))
            .Should().Be(measurer.MeasureWidth(Text, Size, Spec(["Geist"])));
    }

    internal static bool InstalledFamilyFailsToLoad(string name) =>
        InstalledFonts.TryGetFaces(name, out var faces) && faces.All(face => face.Source is null);

    private static byte[] BundledOpenSansWithRenamedTable(ReadOnlySpan<byte> table)
    {
        var bytes = BundledOpenSansBytes();
        var tableCount = (bytes[4] << 8) | bytes[5];
        for (var i = 0; i < tableCount; i++)
        {
            var tag = bytes.AsSpan(12 + (16 * i), 4);
            if (tag.SequenceEqual(table))
            {
                "zzzz"u8.CopyTo(tag);
            }
        }

        return bytes;
    }

    private static byte[] BundledOpenSansBytes() => BundledFontBytes("OpenSans-Regular.ttf");

    private static byte[] BundledFontBytes(string fileName)
    {
        var asm = typeof(FontLookup).Assembly;
        var res = asm.GetManifestResourceNames()
            .First(n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));
        using var stream = asm.GetManifestResourceStream(res)!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>
    /// Invalid downloaded font data must fail during registration so the
    /// <c>@font-face</c> loader can keep trying later <c>src</c> entries.
    /// </summary>
    [TestMethod]
    public void Registry_rejects_unreadable_font_bytes()
    {
        using var registry = new FontFaceRegistry();

        registry.TryAdd(Face("BrokenWebFont"), [0x77, 0x4F, 0x46, 0x46])
            .Should().BeFalse("unreadable font data must not claim a CSS src slot");
    }

    /// <summary>
    /// A font with unreadable glyph tables must fail at registration,
    /// where the loader can still try the next
    /// <c>src</c> entry. The bytes are Open Sans with its <c>glyf</c> table
    /// directory entry renamed.
    /// </summary>
    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#src-desc")]
    public void Registry_rejects_font_whose_glyph_tables_cannot_be_read()
    {
        var bytes = BundledOpenSansWithRenamedTable("glyf"u8);

        using var registry = new FontFaceRegistry();

        registry.TryAdd(Face("BrokenWebFont"), bytes)
            .Should().BeFalse("a font with no readable glyph table must not claim a CSS src slot");
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#font-style-matching")]
    public void Variable_font_is_measured_at_the_requested_weight()
    {
        using var measurer = new VelloTextMeasurer();

        var light = measurer.MeasureWidth(StemText, Size, GeistAtWeight(200));
        var black = measurer.MeasureWidth(StemText, Size, GeistAtWeight(900));

        black.Should().BeGreaterThan(light, "the bundled Geist has a wght axis from 100 to 900");
    }

    /// <summary>
    /// An <c>@font-face</c> rule with no <c>font-weight</c> descriptor is
    /// <c>auto</c>: the face covers the weights its own <c>fvar</c> axis
    /// declares, so a variable web font draws bold text at the bold instance.
    /// </summary>
    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#font-prop-desc")]
    public void Variable_web_font_without_a_weight_descriptor_covers_its_axis()
    {
        using var registry = new FontFaceRegistry();
        registry.TryAdd(Face("Alias"), BundledFontBytes("Geist-Variable.ttf")).Should().BeTrue();
        using var measurer = new VelloTextMeasurer(webFonts: registry);

        measurer.MeasureWidth(StemText, Size, Spec(["Alias"], 900))
            .Should().Be(measurer.MeasureWidth(StemText, Size, GeistAtWeight(900)))
            .And.BeGreaterThan(measurer.MeasureWidth(StemText, Size, Spec(["Alias"], 400)));
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#font-optical-sizing-def")]
    public void Opsz_variation_leaves_a_font_without_the_axis_unchanged()
    {
        using var measurer = new VelloTextMeasurer();
        var withOpsz = Spec(["Geist"], variations: [new Starling.Layout.Text.FontVariation("opsz", 48)]);

        measurer.MeasureWidth(StemText, Size, withOpsz)
            .Should().Be(measurer.MeasureWidth(StemText, Size, GeistAtWeight(400)), "the bundled Geist has only a wght axis");
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#font-style-matching")]
    public void Weight_outside_the_axis_range_is_clamped_to_the_range()
    {
        using var measurer = new VelloTextMeasurer();

        measurer.MeasureWidth(StemText, Size, GeistAtWeight(1000))
            .Should().Be(measurer.MeasureWidth(StemText, Size, GeistAtWeight(900)));
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#local-font-fallback")]
    public void Local_source_resolves_an_installed_face_by_full_name_and_by_postscript_name()
    {
        if (FirstInstalledFace() is not { } installed) { Assert.Inconclusive("no installed single-face font file on this host"); return; }

        foreach (var faceName in new[] { installed.FullName, installed.PostScriptName, installed.FullName.ToUpperInvariant() })
        {
            using var registry = new FontFaceRegistry();
            registry.TryAddLocal(Face("Alias"), faceName)
                .Should().BeTrue($"'{faceName}' names an installed face");

            var font = Resolve(Spec(["Alias"]), registry);

            font.Source.Description.Names.FullName.Should().Be(installed.FullName);
        }
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#local-font-fallback")]
    public void Local_source_that_names_no_installed_face_is_not_registered()
    {
        using var registry = new FontFaceRegistry();

        registry.TryAddLocal(Face("Alias"), "Starling No Such Face 7f3a")
            .Should().BeFalse();
        registry.Version.Should().Be(0);
    }

    /// <summary>
    /// A composite glyph is drawn from its components at the requested
    /// instance, so its contours cover the area of its components' contours at
    /// that instance. Glyph IDs are from the bundled Geist: i (292) is dotlessi
    /// (293) and uni0307 (914); Eogonek (51) is E (36) and uni0328 (932).
    /// </summary>
    [SpecFact]
    [Spec("opentype-gvar", "https://learn.microsoft.com/en-us/typography/opentype/spec/gvar", "#point-numbers-and-processing-for-composite-glyphs")]
    [DataRow(100f, 292, 293, 914)]
    [DataRow(900f, 292, 293, 914)]
    [DataRow(900f, 51, 36, 932)]
    public void Composite_glyph_follows_the_weight_axis_of_its_components(float weight, int composite, int first, int second)
    {
        var font = FontSelector.For(null).Resolve(GeistAtWeight(weight), 1000);

        ContourArea(font, composite).Should().BeApproximately(
            ContourArea(font, first) + ContourArea(font, second),
            ContourArea(font, composite) / 100);
    }

    // Signed contour areas add up even where components overlap.
    private static double ContourArea(Font font, int glyph)
    {
        var area = 0d;
        foreach (var path in TextPathRenderer.Outline(font, (ushort)glyph).Flatten())
        {
            var points = path.Points.Span;
            for (var i = 0; i < points.Length; i++)
            {
                var next = points[(i + 1) % points.Length];
                area += ((double)points[i].X * next.Y) - ((double)next.X * points[i].Y);
            }
        }

        return Math.Abs(area / 2);
    }

    private const string StemText = "lllll";

    private static FontSpec GeistAtWeight(float weight) => Spec(["Geist"], weight);

    internal static FontSpec Spec(
        string[] families,
        float weight = 400,
        FontStyleRequest style = default,
        Starling.Layout.Text.FontVariation[]? variations = null)
        => new(families, new FontSelection(weight, 100f, style), variations ?? []);

    internal static WebFontFace Face(string family, UnicodeRangeSet? unicodeRange = null)
        => new(family, default, unicodeRange, FontDisplay.Auto);

    private static Font Resolve(FontSpec spec, FontFaceRegistry? registry = null)
        => FontSelector.For(registry).Resolve(spec, Size);

    private static (string FullName, string PostScriptName)? FirstInstalledFace()
    {
        foreach (var entry in InstalledFonts.SystemFaces)
        {
            if (entry.Names.FullName.Length > 0 && entry.Names.PostScriptName.Length > 0 && entry.Handle.Source is not null)
            {
                return (entry.Names.FullName, entry.Names.PostScriptName);
            }
        }

        return null;
    }
}
