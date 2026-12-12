using System.Globalization;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Css.FontLoading;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Spec;
using Starling.Css.PropertiesValues;
using ShapedGlyph = Starling.Layout.Text.ShapedGlyph;
namespace Starling.Paint.Tests;

/// <summary>
/// Locks down the width-measurement regression: when Vello's measurer
/// only knew about bundled OpenSans, CSS like
/// <c>font-family: "Helvetica Neue", Helvetica, Arial, sans-serif</c>
/// measured at OpenSans advances. That fed back into layout's max-width
/// shrink-to-fit pass and changed line-break points, causing visible width
/// drift on pages like justinjackson.ca/words.html.
/// </summary>
[TestClass]
public sealed class VelloTextMeasurerTests
{
    private const string Probe = "The quick brown fox jumps over the lazy dog";
    private const double FontSize = 16d;

    [TestMethod]
    [DataRow(10.2, 10)]
    [DataRow(10.8, 11)]
    public void Text_line_top_snaps_before_device_scaling(double top, int snappedTop)
    {
        var painter = new Painter();
        using var actual = Render(top);
        using var expected = Render(snappedTop);
        using var adjacent = Render(snappedTop + 1);

        actual.Rgba.SequenceEqual(expected.Rgba).Should().BeTrue();
        actual.Rgba.SequenceEqual(adjacent.Rgba).Should().BeFalse();

        Starling.Common.Image.RenderedBitmap Render(double y) => painter.RenderDocument(
            HtmlParser.Parse(FormattableString.Invariant($"""
                <body style="margin:0;background:white;color:black;font:20px/24px 'Geist Mono'">
                  <div style="position:absolute;left:10px;top:{y}px">Hello</div>
                </body>
                """)), new Starling.Layout.Size(100, 60), defaultFontSize: null,
            images: null, externalStylesheet: null, webFonts: null, nowMs: null,
            colorScheme: Starling.Css.Media.ColorScheme.Light, resolution: 2);
    }

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#letter-spacing-property")]
    [DataRow(-2, 400, "")]
    [DataRow(-2, 800, "")]
    [DataRow(4, 800, "")]
    [DataRow(-2, 800, "transform:skewX(10deg);transform-origin:0 0")]
    [DataRow(4, 800, "color:transparent;text-shadow:0 0 black")]
    public void Letter_spacing_moves_painted_letters_and_spaces(int spacing, int weight, string effect)
    {
        var painter = new Painter();
        using var plain = Render(0);
        using var spaced = Render(spacing);

        ((double)LastInk(spaced)).Should().BeApproximately(LastInk(plain) + 4 * spacing, 1,
            "the last H follows four character units, including the space");

        Starling.Common.Image.RenderedBitmap Render(int value) => painter.RenderDocument(
            HtmlParser.Parse($"""
                <body style="margin:0;background:white;color:black;font:800 60px/80px 'Geist Mono'">
                  <div style="font-weight:{weight};letter-spacing:{value}px;{effect}">HH HH</div>
                </body>
                """), new Starling.Layout.Size(400, 100));

        static int LastInk(Starling.Common.Image.RenderedBitmap image)
        {
            var last = -1;
            for (var y = 0; y < image.Height; y++)
            {
                for (var x = 0; x < image.Width; x++)
                {
                    var offset = (y * image.Width + x) * 4;
                    if (image.Rgba[offset] < 128)
                    {
                        last = Math.Max(last, x);
                    }
                }
            }
            last.Should().BeGreaterThan(0);
            return last;
        }
    }

    /// <summary>
    /// A run whose glyph count exceeds its character count (non-1:1) must slice
    /// without overrunning the character string. Before the clamp, slicing by
    /// glyph index ran <c>Text.Substring</c> past the string and threw.
    /// </summary>
    [TestMethod]
    public void Slice_clamps_text_substring_when_glyphs_exceed_chars()
    {
        var font = FontSelector.For(null).Resolve(FontLookupTests.Spec(["Open Sans"]), 16f);
        var glyphs = new[]
        {
            new ShapedGlyph(1, 0, 0), new ShapedGlyph(2, 4, 0),
            new ShapedGlyph(3, 8, 0), new ShapedGlyph(4, 12, 0),
        };
        var run = new VelloShapedRun("ab", font, glyphs, 16d, [font], [], [], false, 0);

        var act = () => run.Slice(0, 4);
        act.Should().NotThrow("glyph-index slicing must clamp to the character string for non-1:1 runs");
        run.Slice(0, 4).Glyphs.Length.Should().Be(4, "glyph slicing stays exact even when text slicing clamps");
    }

    /// <summary>
    /// Bold text must measure wider than Regular at the same font size for any
    /// system family that ships a real Bold face. If the measurer regressed
    /// to bundled-only OpenSans (no Bold face), Bold and Regular collapse to
    /// the same width.
    /// </summary>
    [TestMethod]
    public void Bold_advance_differs_from_regular_advance()
    {
        if (!HostHasInstalledBoldFace())
        {
            Assert.Inconclusive("no system Bold face on this host; can't differentiate Bold vs Regular");
            return;
        }

        using var measurer = new VelloTextMeasurer();
        var regular = measurer.MeasureWidth(Probe, FontSize,
            FontLookupTests.Spec(["sans-serif"]));
        var bold = measurer.MeasureWidth(Probe, FontSize,
            FontLookupTests.Spec(["sans-serif"], weight: 700));

        regular.Should().BeGreaterThan(0);
        bold.Should().NotBeApproximately(regular, 0.5,
            "Bold should measure visibly different from Regular; identical advances indicate both resolved to the same face");
    }

    /// <summary>
    /// The system Helvetica/Arial/Segoe UI families have noticeably narrower
    /// glyphs than OpenSans, so resolving <c>sans-serif</c> against the
    /// system collection produces a different advance than the bundled
    /// OpenSans fallback. This is the regression's most direct fingerprint —
    /// if the measurer drops back to OpenSans-only the two measurements
    /// become identical.
    /// </summary>
    [TestMethod]
    public void System_sans_serif_measures_differently_than_bundled_open_sans()
    {
        if (!HostHasInstalledSansSerif())
        {
            Assert.Inconclusive("no system sans-serif on this host; nothing to compare against bundled OpenSans");
            return;
        }

        using var measurer = new VelloTextMeasurer();

        // "Open Sans" is the embedded family name; "sans-serif" is the CSS
        // generic that should expand to a system family on real hosts.
        var openSansSpec = FontLookupTests.Spec(["Open Sans"]);
        var sansSerifSpec = FontLookupTests.Spec(["sans-serif"]);

        var openSans = measurer.MeasureWidth(Probe, FontSize, openSansSpec);
        var sansSerif = measurer.MeasureWidth(Probe, FontSize, sansSerifSpec);

        sansSerif.Should().NotBeApproximately(openSans, 0.5,
            "CSS sans-serif must resolve to a system family on hosts that have one — the regression collapsed it back to bundled OpenSans");
    }

    [TestMethod]
    public void A_shape_is_released_after_much_more_text_is_shaped()
    {
        using var measurer = new VelloTextMeasurer();
        var early = ShapeEarlyRun(measurer);

        // Editing a long text node shapes a new string on every keystroke.
        var filler = new string('m', 95);
        for (var i = 0; i < 10_000; i++)
        {
            measurer.Shape(i.ToString("D5", CultureInfo.InvariantCulture) + filler, FontSize, FontSpec.Default);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        early.IsAlive.Should().BeFalse("a long-lived measurer must not keep every string it has shaped");
        GC.KeepAlive(measurer);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ShapeEarlyRun(VelloTextMeasurer measurer)
        => new(measurer.Shape("shaped first", FontSize, FontSpec.Default));

    [TestMethod]
    public void Empty_string_measures_zero()
    {
        using var measurer = new VelloTextMeasurer();
        measurer.MeasureWidth("", FontSize, FontSpec.Default).Should().Be(0d);
    }

    [TestMethod]
    public void Line_height_is_positive_for_supported_specs()
    {
        using var measurer = new VelloTextMeasurer();
        measurer.NormalLineHeight(FontSize, FontSpec.Default).Should().BeGreaterThan(0);
    }

    [TestMethod]
    [DataRow(18d, 24d, 19d)]
    [DataRow(21d, 28d, 22d)]
    public void Normal_line_height_sums_whole_pixel_ascent_and_descent(double fontSize, double lineHeight, double baseline)
    {
        // Chrome with the bundled Open Sans (ascent 2189, descent 600 per
        // 2048): at 18px 19.24 + 5.27 gives a 24px line, not 24.51 or 25.
        using var measurer = new VelloTextMeasurer();
        var spec = FontLookupTests.Spec(["Open Sans"]);

        (measurer.NormalLineHeight(fontSize, spec), measurer.Baseline(fontSize, spec)).Should().Be((lineHeight, baseline));
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-input-element-as-a-text-entry-widget", section: "15.5.15")]
    [DataRow(40d / 3, 1, 23d)]
    [DataRow(40d / 3, 20, 175d)]
    [DataRow(40d / 3, 40, 335d)]
    [DataRow(16d, 20, 208d)]
    [DataRow(18d, 40, 461d)]
    public void Text_field_width_follows_the_average_character_width_of_its_font(double fontSize, int size, double width)
    {
        // Chrome with the bundled Open Sans (xAvgCharWidth 1206, head
        // bounding box 3592 per 2048): size columns of the average width plus
        // the widest glyph less one average width.
        using var measurer = new VelloTextMeasurer();
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), measurer).LayoutDocument(
            HtmlParser.Parse($"""<body style="margin:0"><input size="{size}" style="font-family:'Open Sans'; font-size:{fontSize.ToString(CultureInfo.InvariantCulture)}px; padding:0; border:0"></body>"""),
            new Starling.Layout.Size(800, 600));

        FindInput(root)!.Frame.Width.Should().Be(width);

        static Starling.Layout.Box.Box? FindInput(Starling.Layout.Box.Box box)
            => box.Element?.LocalName == "input" ? box : box.Children.Select(FindInput).FirstOrDefault(b => b is not null);
    }

    [TestMethod]
    public void Shape_returns_same_instance_for_repeated_identical_calls()
    {
        using var measurer = new VelloTextMeasurer();
        var first = measurer.Shape(Probe, FontSize, FontSpec.Default);
        var second = measurer.Shape(Probe, FontSize, FontSpec.Default);
        second.Should().BeSameAs(first, "repeated tokens with the same size and font spec should reuse the shaped run");
    }

    [TestMethod]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/#font-kerning-prop")]
    public void Kerning_inherits_and_feature_settings_override_it_during_layout()
    {
        using var measurer = new VelloTextMeasurer();
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), measurer).LayoutDocument(
            HtmlParser.Parse("""
                <body style="font:48px Geist; font-kerning:none">
                  <div><span id="inherited">AVAV</span></div>
                  <div><span id="enabled" style="font-feature-settings:'kern' off, 'kern'">AVAV</span></div>
                  <div><span id="disabled" style="font-kerning:normal;font-feature-settings:'kern' on, 'kern' 0">AVAV</span></div>
                  <div><span id="reset" style="font:48px Geist">AVAV</span></div>
                </body>
                """),
            new Starling.Layout.Size(800, 600));

        var inherited = Width("inherited");
        var enabled = Width("enabled");
        inherited.Should().BeGreaterThan(enabled);
        Width("disabled").Should().BeApproximately(inherited, 0.001);
        Width("reset").Should().BeApproximately(enabled, 0.001);

        double Width(string id) => Find(root, id)!.Children.OfType<Starling.Layout.Box.TextBox>().Single().Fragments.Single().Width;

        static Starling.Layout.Box.Box? Find(Starling.Layout.Box.Box box, string id)
            => box.Element?.GetAttribute("id") == id ? box : box.Children.Select(child => Find(child, id)).FirstOrDefault(found => found is not null);
    }

    /// <summary>
    /// Regression: <c>VelloTextMeasurer.Shape</c> originally returned
    /// <c>Glyphs = Array.Empty()</c> as a "let the paint backend re-shape"
    /// sentinel. That silently disabled the <c>canSlice</c> optimisation in
    /// <c>InlineLayout</c> (it requires <c>Glyphs.Length == text.Length</c>),
    /// forcing one shape per word instead of one shape per run. Verify the
    /// per-codepoint positions are populated and monotonic.
    /// </summary>
    [TestMethod]
    public void Shape_populates_per_codepoint_positions_for_ascii_text()
    {
        const string ascii = "hello world";
        using var measurer = new VelloTextMeasurer();
        var shaped = measurer.Shape(ascii, FontSize, FontSpec.Default);

        shaped.Glyphs.Length.Should().Be(ascii.Length,
            "ASCII text shapes 1:1 to glyphs — the canSlice fast path in InlineLayout depends on this");
        shaped.Advance.Should().BeGreaterThan(0);
        shaped.Glyphs[0].X.Should().Be(0f, "the first glyph's pen position is at the run origin");
        for (var i = 1; i < shaped.Glyphs.Length; i++)
        {
            shaped.Glyphs[i].X.Should().BeGreaterThanOrEqualTo(shaped.Glyphs[i - 1].X,
                "pen positions accumulate monotonically along the baseline");
        }

        ((double)shaped.Glyphs[^1].X).Should().BeLessThanOrEqualTo(shaped.Advance,
            "the last glyph's pen X is before the run's total advance");
    }

    /// <summary>
    /// <c>MeasureWidth</c> must agree with <c>Shape().Advance</c> — both
    /// callers ought to share the same cache so common tokens hit cache
    /// regardless of which entry point InlineLayout uses. A mismatch would
    /// also indicate two parallel measurement codepaths drifting.
    /// </summary>
    [TestMethod]
    public void Measure_width_matches_shape_advance()
    {
        using var measurer = new VelloTextMeasurer();
        var advance = measurer.MeasureWidth(Probe, FontSize, FontSpec.Default);
        var shaped = measurer.Shape(Probe, FontSize, FontSpec.Default);
        advance.Should().Be(shaped.Advance);
    }

    /// <summary>
    /// Cache key includes size and FontSpec — same text at a different size
    /// must shape independently, not collide with the smaller cache entry.
    /// </summary>
    [TestMethod]
    public void Shape_cache_distinguishes_size_and_spec()
    {
        using var measurer = new VelloTextMeasurer();
        var small = measurer.Shape(Probe, FontSize, FontSpec.Default);
        var large = measurer.Shape(Probe, FontSize * 2, FontSpec.Default);
        large.Should().NotBeSameAs(small);
        large.Advance.Should().BeGreaterThan(small.Advance,
            "doubling font size must roughly double advance — collision in the cache would return the smaller run");
    }

    private static bool HostHasInstalledSansSerif()
    {
        string[] names = ["Helvetica Neue", "Helvetica", "Arial", "Segoe UI", "DejaVu Sans", "Liberation Sans", "Inter"];
        return HostFontProbe.Faces.Any(face => names.Contains(face.Names.Family, StringComparer.OrdinalIgnoreCase));
    }

    private static bool HostHasInstalledBoldFace() => HostFontProbe.Faces.Any(static face =>
        face.Handle.Traits.Slope == FontFaceSlope.Upright && face.Handle.Traits.Weight.Clamp(700) == 700);
}

// Probe font directories independently so a failure to enumerate system fonts
// or resolve CSS families cannot turn a regression into an inconclusive test.
internal static class HostFontProbe
{
    private static readonly Lazy<InstalledFonts.Entry[]> s_files = new(() => InstalledFonts.Discover(FontFiles()));

    public static IEnumerable<InstalledFonts.Entry> Faces => s_files.Value.Concat(InstalledFonts.SystemFaces);

    private static IEnumerable<string> FontFiles()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] roots = OperatingSystem.IsWindows()
            ? [Environment.GetFolderPath(Environment.SpecialFolder.Fonts),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Fonts")]
            : OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst()
                ? ["/System/Library/Fonts", "/Library/Fonts", Path.Combine(home, "Library", "Fonts")]
                : ["/usr/share/fonts", "/usr/local/share/fonts", Path.Combine(home, ".fonts"), Path.Combine(home, ".local", "share", "fonts")];
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var root in roots.Where(Directory.Exists))
        {
            foreach (var path in Directory.EnumerateFiles(root, "*", options))
            {
                var extension = Path.GetExtension(path.AsSpan());
                if (extension.Equals(".ttf", StringComparison.OrdinalIgnoreCase) || extension.Equals(".ttc", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".otf", StringComparison.OrdinalIgnoreCase) || extension.Equals(".otc", StringComparison.OrdinalIgnoreCase))
                {
                    yield return path;
                }
            }
        }
    }
}
