// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.FontFace;
using Starling.Css.FontLoading;
using Starling.Css.Values;
using Starling.Layout.Text;
using Starling.Paint.DisplayList;
using Starling.Spec;

namespace Starling.Paint.Tests;

[TestClass]
public sealed class TextGeometrySourceTests
{
    private static DrawText Run(string text) => new()
    {
        Text = text,
        X = 100.375,
        BaselineY = 200.625,
        FontSize = 64,
        Color = CssColor.Black,
        Font = FontSpec.Default with { Families = ["Geist Mono"] },
    };

    [TestMethod]
    public void Unshaped_O_covers_the_stroke_but_not_the_counter_at_the_CSS_baseline()
    {
        var text = Run("O");
        var outline = TextGeometrySource.GetOutline(text, null);
        var bounds = outline.BoundingBox;

        bounds.X.Should().BeInRange(text.X, text.X + 10);
        bounds.Y.Should().BeInRange(text.BaselineY - 55, text.BaselineY - 40);
        bounds.Bottom.Should().BeApproximately(text.BaselineY, 2);
        var middle = bounds.Y + bounds.Height / 2;
        outline.Contains(bounds.X + 2, middle).Should().BeTrue();
        outline.Contains(bounds.X + bounds.Width / 2, middle).Should().BeFalse();
        outline.Contains(bounds.Right - 2, middle).Should().BeTrue();
    }

    [TestMethod]
    [DataRow(64)]
    [DataRow(32)]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#letter-spacing-property")]
    public void Shaped_positions_include_the_space_and_letter_spacing_at_draw_size(int layoutSize)
    {
        using var measurer = new ImageSharpTextMeasurer();
        var text = Run("H H");
        var shaped = measurer.Shape(text.Text, layoutSize, text.Font).WithLetterSpacing(text.Text, 5);
        var spaced = TextGeometrySource.GetOutline(text with { Shaped = shaped }, null);
        var single = TextGeometrySource.GetOutline(Run("H"), null).BoundingBox;
        var advance = measurer.MeasureWidth("H", text.FontSize, text.Font);

        spaced.BoundingBox.X.Should().BeApproximately(single.X, 0.01);
        spaced.BoundingBox.Right.Should().BeApproximately(single.Right + 2 * (advance + 5), 0.1);
        spaced.Contains(single.X + advance + 5, text.BaselineY - 20).Should().BeFalse();
    }

    [TestMethod]
    public void Reordered_glyphs_keep_local_contours_and_follow_the_new_run_positions_and_size()
    {
        var text = Run("OH");
        var moved = text with { Text = "HO", X = 0.5, BaselineY = 30 };
        var original = TextGeometrySource.GetGlyphs(text, null);
        var reordered = TextGeometrySource.GetGlyphs(moved, null);
        var small = TextGeometrySource.GetGlyphs(moved with { FontSize = 32 }, null);

        original.Length.Should().Be(2);
        reordered[1].Outline.Contours.Should().BeEquivalentTo(original[0].Outline.Contours);
        reordered[0].Outline.Contours.Should().BeEquivalentTo(original[1].Outline.Contours);
        reordered[1].X.Should().BeGreaterThan(original[0].X);
        small[0].Bounds.Height.Should().BeApproximately(reordered[0].Bounds.Height / 2, 0.1);
        small[1].X.Should().BeApproximately(reordered[1].X / 2, 0.1f);
    }

    [TestMethod]
    public void Prepared_web_font_outlines_match_registry_selection_without_a_second_lookup()
    {
        using var fonts = new FontFaceRegistry();
        var text = Run("HH") with { Font = FontSpec.Default with { Families = ["Probe", "Geist Mono"] } };
        var beforeLoad = TextGeometrySource.GetOutline(text, fonts);
        var path = Path.Combine(AppContext.BaseDirectory, "testdata", "fonts", "weights", "StarlingWeightTest-700.ttf");
        var face = new WebFontFace("Probe", DeclaredFontFaceTraits.Of(FontFaceTraits.Default), null, FontDisplay.Auto);
        fonts.TryAdd(face, File.ReadAllBytes(path)).Should().BeTrue();
        using var measurer = new ImageSharpTextMeasurer(webFonts: fonts);
        var shaped = measurer.Shape(text.Text, text.FontSize, text.Font);

        var web = TextGeometrySource.GetOutline(text, fonts);
        web.BoundingBox.Should().NotBe(beforeLoad.BoundingBox);
        web.BoundingBox.Should().NotBe(TextGeometrySource.GetOutline(text, null).BoundingBox);
        TextGeometrySource.GetOutline(text with { Shaped = shaped }, null).BoundingBox.Should().Be(web.BoundingBox);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("   ")]
    public void Runs_without_ink_have_no_contours(string text)
    {
        TextGeometrySource.GetOutline(Run(text), null).Contours.Should().BeEmpty();
    }

    [TestMethod]
    public void Nonfinite_origins_do_not_reach_the_polygon()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TextGeometrySource.GetOutline(Run("A") with { X = double.NaN }, null));
    }
}
