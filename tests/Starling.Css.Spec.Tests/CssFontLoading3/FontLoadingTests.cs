// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.FontFace;
using Starling.Css.FontLoading;
using Starling.Css.Media;
using Starling.Css.Parser;
using Starling.Dom;
using CssFontFace = global::Starling.Css.FontLoading.FontFace;

namespace Starling.Css.Spec.Tests.CssFontLoading3;

/// <summary>
/// Conformance tests for
/// <see href="https://drafts.csswg.org/css-font-loading/">CSS Font Loading Level 3</see>:
/// the face and set models, descriptor grammars, font matching and font data checks.
/// </summary>
[TestClass]
[Spec("css-font-loading-3", "https://drafts.csswg.org/css-font-loading/")]
public sealed class FontLoadingTests
{
    private const string Spec = "css-font-loading-3";
    private const string Draft = "https://drafts.csswg.org/css-font-loading/";

    private static readonly byte[] FontBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fonts", "OpenSans-Regular.ttf"));

    private static bool Accepts(byte[] data) => FontData.IsFont(data);

    private static CssFontFace Face(string family, FontFaceInit? init = null) =>
        CssFontFace.Create(family, "url(face.woff2)", init ?? new FontFaceInit(), "https://example.com/");

    private static (Document Document, Element Style) NewDocument(string css)
    {
        var document = new Document();
        var html = document.CreateElement("html");
        var head = document.CreateElement("head");
        var style = document.CreateElement("style");
        style.AppendChild(document.CreateTextNode(css));
        document.AppendChild(html);
        html.AppendChild(head);
        head.AppendChild(style);
        return (document, style);
    }

    // --- FontFace ---

    [Spec(Spec, Draft + "#font-face-constructor", section: "2.1")]
    [SpecFact]
    public void Constructor_parses_descriptors_and_starts_unloaded()
    {
        var face = Face("My Font", new FontFaceInit { Style = "italic", Weight = "700", Stretch = "condensed", UnicodeRange = "u+0-ff" });

        face.Status.Should().Be(FontFaceLoadStatus.Unloaded);
        face.Family.Should().Be("My Font");
        face.Style.Should().Be("italic");
        face.Weight.Should().Be("700");
        face.Stretch.Should().Be("condensed");
        face.UnicodeRange.Should().Be("U+0-FF");
        face.Display.Should().Be("auto");
    }

    [Spec(Spec, Draft + "#font-face-constructor", section: "2.1")]
    [SpecFact]
    public void Constructor_with_bad_source_or_descriptor_is_an_error_with_empty_attributes()
    {
        var badWeight = Face("F", new FontFaceInit { Weight = "heavy" });
        var badSource = CssFontFace.Create("F", "https://example.com/naked.woff", new FontFaceInit(), null);

        badWeight.Status.Should().Be(FontFaceLoadStatus.Error);
        badWeight.Error.Should().Be(FontFaceLoadError.Syntax);
        badWeight.Family.Should().BeEmpty();
        badWeight.Weight.Should().BeEmpty();
        badSource.Error.Should().Be(FontFaceLoadError.Syntax);
    }

    [Spec(Spec, Draft + "#font-face-load", section: "2.2")]
    [SpecFact]
    public void Url_face_loads_only_from_real_font_data()
    {
        var face = Face("Roboto");

        face.TryBeginLoad().Should().BeTrue();
        face.TryBeginLoad().Should().BeFalse("a loading face does not start again");
        face.Status.Should().Be(FontFaceLoadStatus.Loading);
        face.CompleteLoad("not a font"u8.ToArray(), Accepts).Should().BeFalse();
        face.Status.Should().Be(FontFaceLoadStatus.Loading);
        face.CompleteLoad(FontBytes, Accepts).Should().BeTrue();
        face.Status.Should().Be(FontFaceLoadStatus.Loaded);
        face.Data.Should().BeSameAs(FontBytes);
    }

    [Spec(Spec, Draft + "#font-face-load", section: "2.2")]
    [SpecFact]
    public void Url_face_with_no_usable_source_fails_with_a_network_error()
    {
        var face = Face("Lato");
        face.TryBeginLoad();

        face.FailLoad();

        face.Status.Should().Be(FontFaceLoadStatus.Error);
        face.Error.Should().Be(FontFaceLoadError.Network);
    }

    [Spec(Spec, Draft + "#font-face-constructor", section: "2.1")]
    [SpecFact]
    public void Binary_face_loads_in_two_steps_and_rejects_bad_data()
    {
        var good = CssFontFace.Create("Bin", FontBytes, new FontFaceInit());
        var bad = CssFontFace.Create("Junk", [0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], new FontFaceInit());

        good.Status.Should().Be(FontFaceLoadStatus.Unloaded);
        good.BeginDataLoad();
        good.Status.Should().Be(FontFaceLoadStatus.Loading);
        good.CompleteDataLoad(Accepts);
        good.Status.Should().Be(FontFaceLoadStatus.Loaded);
        good.TryBeginLoad().Should().BeFalse("binary faces never fetch");

        bad.BeginDataLoad();
        bad.CompleteDataLoad(Accepts);
        bad.Error.Should().Be(FontFaceLoadError.Syntax);
    }

    // --- Descriptor grammars ---

    [Spec(Spec, Draft + "#fontface-interface", section: "2")]
    [SpecFact]
    public void Descriptor_parser_serializes_valid_values()
    {
        FontFaceDescriptorParser.Parse(FontFaceDescriptor.Family, "Font Awesome 6 Free").Should().Be("Font Awesome 6 Free", "browsers keep any family string");
        FontFaceDescriptorParser.Parse(FontFaceDescriptor.Style, "oblique 10deg 20deg").Should().Be("oblique 10deg 20deg");
        FontFaceDescriptorParser.Parse(FontFaceDescriptor.Weight, "bold 900").Should().Be("bold 900");
        FontFaceDescriptorParser.Parse(FontFaceDescriptor.Stretch, "50%").Should().Be("50%");
        FontFaceDescriptorParser.Parse(FontFaceDescriptor.UnicodeRange, "U+4??, u+0-7f").Should().Be("U+400-4FF, U+0-7F");
        FontFaceDescriptorParser.Parse(FontFaceDescriptor.FeatureSettings, "\"smcp\" 1, \"liga\" off").Should().Be("\"smcp\", \"liga\" 0");
        FontFaceDescriptorParser.Parse(FontFaceDescriptor.VariationSettings, "\"wdth\" 75.5").Should().Be("\"wdth\" 75.5");
        FontFaceDescriptorParser.Parse(FontFaceDescriptor.Display, "Optional").Should().Be("optional");
        FontFaceDescriptorParser.Parse(FontFaceDescriptor.LineGapOverride, "0%").Should().Be("0%");
    }

    [Spec(Spec, Draft + "#fontface-interface", section: "2")]
    [SpecFact]
    public void Descriptor_parser_rejects_invalid_values()
    {
        (FontFaceDescriptor, string)[] invalid =
        [
            (FontFaceDescriptor.Style, "oblique 91deg"), (FontFaceDescriptor.Weight, "1001"), (FontFaceDescriptor.Weight, "100 200 300"),
            (FontFaceDescriptor.Stretch, "-1%"), (FontFaceDescriptor.UnicodeRange, "U+0-110000"),
            (FontFaceDescriptor.FeatureSettings, "\"liga\" -1"), (FontFaceDescriptor.VariationSettings, "\"wdth\""),
            (FontFaceDescriptor.Display, "auto auto"), (FontFaceDescriptor.AscentOverride, "10px"),
        ];

        foreach (var (descriptor, value) in invalid)
        {
            FontFaceDescriptorParser.Parse(descriptor, value).Should().BeNull($"{descriptor}: {value}");
        }
    }

    // --- FontFaceSet ---

    [Spec(Spec, Draft + "#dom-fontfaceset-add", section: "3")]
    [SpecFact]
    public void Set_add_delete_and_clear_keep_insertion_order()
    {
        var set = new Document().Fonts;
        var a = Face("A");
        var b = Face("B");

        set.Add(a).Add(b).Add(a);

        set.Entries.Should().Equal(a, b);
        set.Delete(a).Should().BeTrue();
        set.Delete(a).Should().BeFalse();
        set.Clear();
        set.Count.Should().Be(0);
    }

    [Spec(Spec, Draft + "#document-font-face-set", section: "5.2")]
    [SpecFact]
    public void Document_set_follows_font_face_rules_in_order()
    {
        var (document, style) = NewDocument("@font-face { font-family: One; src: url(1.ttf); } @media all { @font-face { font-family: Two; src: url(2.ttf); } }");
        var set = document.Fonts;

        set.Entries.Select(f => f.Family).Should().Equal("One", "Two");
        set.Entries.Should().OnlyContain(f => f.IsCssConnected);
        set.Delete(set.Entries[0]).Should().BeFalse();
        FluentActions.Invoking(() => new Document().Fonts.Add(set.Entries[0]))
            .Should().Throw<DomException>().Which.Name.Should().Be("InvalidModificationError");

        style.TextContent = "@font-face { font-family: Three; src: url(3.ttf); }";
        set.Entries.Select(f => f.Family).Should().Equal("Three");
    }

    [Spec(Spec, Draft + "#document-font-face-set", section: "5.2")]
    [SpecFact]
    public void Document_set_and_rule_parser_agree_on_conditional_rules()
    {
        const string css = """
            @font-face { font-family: A; src: url(a.ttf); }
            @media (min-width: 500px) { @font-face { font-family: Wide; src: url(w.ttf); } }
            @media (max-width: 499px) { @font-face { font-family: Narrow; src: url(n.ttf); } }
            @supports (display: grid) { @font-face { font-family: Grid; src: url(g.ttf); } }
            @supports (no-such-property: 1) { @font-face { font-family: Never; src: url(x.ttf); } }
            @layer base { @media all { @font-face { font-family: Layered; src: url(l.ttf); } } }
            @container (min-width: 1px) { @font-face { font-family: Contained; src: url(c.ttf); } }
            """;
        var (document, _) = NewDocument(css);
        var narrow = MediaContext.Default with { ViewportWidthPx = 320 };

        document.Fonts.Entries.Select(f => f.Family).Should().Equal("A", "Wide", "Grid", "Layered", "Contained");
        FontFaceParser.ParseAll(CssParser.ParseStyleSheet(css), MediaContext.Default).Select(r => r.FamilyName)
            .Should().Equal("A", "Wide", "Grid", "Layered", "Contained");

        document.Fonts.Media = narrow;
        document.Fonts.Entries.Select(f => f.Family).Should().Equal("A", "Narrow", "Grid", "Layered", "Contained");
        FontFaceParser.ParseAll(CssParser.ParseStyleSheet(css), narrow).Select(r => r.FamilyName)
            .Should().Equal("A", "Narrow", "Grid", "Layered", "Contained");
    }

    [Spec(Spec, Draft + "#font-face-set-status", section: "3.1")]
    [SpecFact]
    public void Set_status_is_loading_while_a_member_loads_and_ready_cycles()
    {
        var set = new Document().Fonts;
        var face = Face("Nunito");
        var finished = new List<int>();
        set.LoadingFinished += (_, loaded, failed) => finished.Add(loaded.Count * 10 + failed.Count);
        set.Add(face);
        var cycle = set.ReadyCycle;

        set.Status.Should().Be(FontFaceSetLoadStatus.Loaded);
        face.TryBeginLoad();
        set.Status.Should().Be(FontFaceSetLoadStatus.Loading);
        set.IsReady.Should().BeFalse();
        set.ReadyCycle.Should().Be(cycle + 1);
        face.CompleteLoad(FontBytes, Accepts);

        set.Status.Should().Be(FontFaceSetLoadStatus.Loaded);
        set.IsReady.Should().BeTrue();
        finished.Should().Equal(10);
    }

    [Spec(Spec, Draft + "#font-face-set-check", section: "3.5")]
    [SpecFact]
    public void Check_is_true_without_matches_and_false_until_matches_load()
    {
        var set = new Document().Fonts;
        var face = Face("Open Sans");
        set.Add(face);

        set.Check("16px Papyrus", " ").Should().BeTrue();
        set.Check("italic 16px 'Open Sans'", " ").Should().BeFalse();
        face.TryBeginLoad();
        face.CompleteLoad(FontBytes, Accepts);
        set.Check("italic 16px 'Open Sans'", " ").Should().BeTrue();
    }

    [Spec(Spec, Draft + "#find-the-matching-font-faces", section: "3.3")]
    [SpecFact]
    public void Matching_picks_the_closest_weight_and_style()
    {
        var set = new Document().Fonts;
        var regular = Face("Fam");
        var bold = Face("Fam", new FontFaceInit { Weight = "700" });
        var italic = Face("Fam", new FontFaceInit { Style = "italic" });
        var light = Face("Fam", new FontFaceInit { Weight = "300" });
        set.Add(regular).Add(bold).Add(italic).Add(light);

        set.MatchingFaces("bold 12px Fam", " ").Should().Equal(bold);
        set.MatchingFaces("12px Fam", " ").Should().Equal(regular);
        set.MatchingFaces("italic 12px Fam", " ").Should().Equal(italic);
        set.MatchingFaces("200 12px Fam", " ").Should().Equal(light);
        set.MatchingFaces("12px Other, Fam", " ").Should().Equal(regular);
    }

    [Spec(Spec, Draft + "#find-the-matching-font-faces", section: "3.3")]
    [SpecFact]
    public void Matching_rejects_invalid_font_shorthands()
    {
        var set = new Document().Fonts;

        foreach (var font in new[] { "inherit", "Fam", "12px", "bold bold bold bold bold 12px Fam", "12px/ Fam", "12px Fam," })
        {
            FluentActions.Invoking(() => set.MatchingFaces(font, " "))
                .Should().Throw<DomException>($"'{font}'").Which.Name.Should().Be("SyntaxError");
        }

        set.MatchingFaces("caption", " ").Should().BeEmpty("a system font keyword names no font face");
    }

    [Spec(Spec, Draft + "#find-the-matching-font-faces", section: "3.3")]
    [SpecFact]
    public void Matching_drops_faces_whose_unicode_range_misses_the_text()
    {
        var set = new Document().Fonts;
        var latin = Face("R", new FontFaceInit { UnicodeRange = "U+0-7F" });
        set.Add(latin);

        set.MatchingFaces("12px R", "abc").Should().Equal(latin);
        set.MatchingFaces("12px R", "一").Should().BeEmpty();
        set.MatchingFaces("12px R", "一a").Should().Equal(latin);
    }

    // --- Font data ---

    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/#font-face-src-parsing", section: "4.3")]
    [SpecFact]
    public void Font_data_check_accepts_sfnt_and_rejects_truncated_or_foreign_data()
    {
        FontData.IsFont(FontBytes).Should().BeTrue();
        FontData.IsFont(FontBytes.AsSpan(0, 64)).Should().BeFalse();
        FontData.IsFont("wOFF"u8).Should().BeFalse();
        FontData.IsFont("<html></html>"u8).Should().BeFalse();
        FontData.IsFont([]).Should().BeFalse();
    }

    // --- Hostile input ---

    [Spec(Spec, Draft + "#fontface-interface", section: "2")]
    [SpecFact]
    public void Deep_nesting_and_huge_values_are_rejected_without_overflow()
    {
        var deep = new string('(', 200_000);
        var set = new Document().Fonts;

        FontFaceDescriptorParser.Parse(FontFaceDescriptor.Style, "oblique " + deep).Should().BeNull();
        FluentActions.Invoking(() => set.MatchingFaces("12px " + deep, " "))
            .Should().Throw<DomException>().Which.Name.Should().Be("SyntaxError");
        CssFontFace.Create("N", "url(n)" + deep, new FontFaceInit(), null).Status.Should().Be(FontFaceLoadStatus.Error);
        FontFaceDescriptorParser.Parse(FontFaceDescriptor.UnicodeRange, string.Join(",", Enumerable.Repeat("U+0-7F", 50_000)))
            .Should().NotBeNull("long flat lists are fine");
    }
}
