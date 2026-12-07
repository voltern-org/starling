// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.FontFace;
using Starling.Css.FontLoading;
using Starling.Spec;

namespace Starling.Paint.Tests;

/// <summary>
/// Which <c>@font-face</c> faces a page's text draws with, and so which ones
/// the engine downloads.
/// </summary>
[TestClass]
public sealed class FontFaceDemandTests
{
    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/#font-face-loading", "4.8")]
    public void Only_the_weights_text_matches_are_needed()
    {
        Face[] faces = [new("Probe", 300, null), new("Probe", 400, null), new("Probe", 700, null)];
        FontUse[] uses =
        [
            new(ImageSharpFontLookupTests.Spec(["Probe"], 400), new HashSet<int> { 'a' }),
            new(ImageSharpFontLookupTests.Spec(["Probe"], 700), new HashSet<int> { 'a' }),
        ];

        Needed(faces, uses).Should().Equal(false, true, true);
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/#composite-fonts", "4.8")]
    public void Unicode_range_subsets_are_needed_only_for_code_points_they_hold()
    {
        var latin = new UnicodeRangeSet([(0x0000, 0x00FF)]);
        var cyrillic = new UnicodeRangeSet([(0x0400, 0x04FF)]);
        Face[] faces = [new("Probe", 400, cyrillic), new("Probe", 400, latin)];

        Needed(faces, [new(ImageSharpFontLookupTests.Spec(["Probe"]), new HashSet<int> { ' ', 'a' })])
            .Should().Equal(false, true);
        Needed(faces, [new(ImageSharpFontLookupTests.Spec(["Probe"]), new HashSet<int> { ' ', 0x0436 })])
            .Should().Equal(true, true);
    }

    /// <summary>
    /// An installed family earlier in the list draws the code points it has;
    /// a web font after it is needed only for the rest. Open Sans is bundled
    /// and has no glyph at U+E000.
    /// </summary>
    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/#font-style-matching", "5.2")]
    public void Web_font_after_an_installed_family_is_needed_for_code_points_it_lacks()
    {
        Face[] faces = [new("Icons", 400, null)];
        var spec = ImageSharpFontLookupTests.Spec(["Open Sans", "Icons"]);

        Needed(faces, [new(spec, new HashSet<int> { ' ', 'a' })]).Should().Equal(false);
        Needed(faces, [new(spec, new HashSet<int> { ' ', 'a', 0xE000 })]).Should().Equal(true);
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/#font-style-matching", "5.2")]
    public void Remaining_code_points_reach_the_last_web_family_before_system_fallback()
    {
        var latin = new UnicodeRangeSet([(0x0000, 0x00FF)]);
        Face[] faces = [new("Text", 400, latin), new("Icons", 400, null), new("Unused", 400, null)];
        var spec = ImageSharpFontLookupTests.Spec(["Text", "Open Sans", "'ICONS'", "sans-serif"]);

        Needed(faces, [new(spec, new HashSet<int> { 'a', 0xE000 })]).Should().Equal(true, true, false);
    }

    private static bool[] Needed(Face[] faces, FontUse[] uses) =>
        FontFaceDemand.Needed(faces, static f => f.Family, static f => f.Range, uses);

    private sealed record Face(string Family, float Weight, UnicodeRangeSet? Range) : IFontFaceCandidate
    {
        public FontFaceTraits Traits => FontFaceTraits.Default with { Weight = FontRange.Single(Weight) };
    }
}
