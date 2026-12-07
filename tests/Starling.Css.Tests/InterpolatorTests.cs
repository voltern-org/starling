using AwesomeAssertions;
using Starling.Css.Animations;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Transforms;
using Starling.Css.Values;
using Starling.Spec;

namespace Starling.Css.Tests;

[Spec("web-animations-1", "https://www.w3.org/TR/web-animations-1/")]

[TestClass]
public sealed class InterpolatorTests
{
    [TestMethod]
    public void Numbers_lerp_linearly()
    {
        var result = (CssNumber)Interpolator.Interpolate(PropertyId.Opacity,
            new CssNumber(0), new CssNumber(1), 0.25);
        result.Value.Should().BeApproximately(0.25, 1e-9);
    }

    [TestMethod]
    public void Same_unit_lengths_lerp_directly()
    {
        var r = (CssLength)Interpolator.Interpolate(PropertyId.Width,
            new CssLength(10, CssLengthUnit.Px), new CssLength(30, CssLengthUnit.Px), 0.5);
        r.Value.Should().Be(20);
        r.Unit.Should().Be(CssLengthUnit.Px);
    }

    [TestMethod]
    public void Cross_absolute_unit_lengths_lerp_in_px()
    {
        var r = (CssLength)Interpolator.Interpolate(PropertyId.Width,
            new CssLength(0, CssLengthUnit.Px),
            new CssLength(1, CssLengthUnit.In), 0.5);
        r.Unit.Should().Be(CssLengthUnit.Px);
        r.Value.Should().BeApproximately(48, 1e-6); // 1in = 96px, midpoint = 48px
    }

    [TestMethod]
    public void Mismatched_value_kinds_fall_back_to_discrete()
    {
        var below = Interpolator.Interpolate(PropertyId.Width,
            new CssLength(10, CssLengthUnit.Px),
            new CssKeyword("auto"), 0.4);
        below.Should().BeOfType<CssLength>();
        var above = Interpolator.Interpolate(PropertyId.Width,
            new CssLength(10, CssLengthUnit.Px),
            new CssKeyword("auto"), 0.7);
        above.Should().BeOfType<CssKeyword>();
    }

    [TestMethod]
    public void Color_lerps_in_premultiplied_srgb()
    {
        // red → blue midpoint should land near (128, 0, 128) once rounded.
        var mid = (CssColor)Interpolator.Interpolate(PropertyId.Color,
            new CssColor(255, 0, 0), new CssColor(0, 0, 255), 0.5);
        mid.R.Should().BeInRange(126, 130);
        mid.G.Should().Be(0);
        mid.B.Should().BeInRange(126, 130);
        mid.A.Should().Be(255);
    }

    [TestMethod]
    public void Color_fading_to_transparent_keeps_alpha_lerp()
    {
        var mid = (CssColor)Interpolator.Interpolate(PropertyId.Color,
            new CssColor(255, 0, 0, 255),
            new CssColor(255, 0, 0, 0), 0.5);
        mid.A.Should().BeInRange(126, 130);
    }

    [Spec("filter-effects-1", "https://www.w3.org/TR/filter-effects-1/#interpolation-of-filters")]
    [TestMethod]
    [DataRow("none", "brightness(1.08)", "brightness(1.04)")]
    [DataRow("none", "grayscale() contrast(160%)", "grayscale(0.5) contrast(1.3)")]
    [DataRow("blur(2px)", "blur(10px) hue-rotate(0.5turn)", "blur(6px) hue-rotate(90deg)")]
    [DataRow("none", "drop-shadow(red 8px 4px 2px)", "drop-shadow(rgba(255, 0, 0, 0.5) 4px 2px 1px)")]
    public void Filter_lists_interpolate_against_the_neutral_value_of_each_function(string fromText, string toText, string expected)
    {
        var from = Declared("filter", fromText);
        var to = Declared("filter", toText);
        Interpolator.CanInterpolate(PropertyId.Filter, from, to).Should().BeTrue();
        ComputedStyle.ToCssText(Interpolator.Interpolate(PropertyId.Filter, from, to, 0.5)).Should().Be(expected);
    }

    [Spec("filter-effects-1", "https://www.w3.org/TR/filter-effects-1/#interpolation-of-filters")]
    [SpecFact]
    public void A_padded_filter_list_retains_its_neutral_function_at_zero_progress()
    {
        var from = Declared("filter", "none");
        var to = Declared("filter", "hue-rotate(90deg)");
        ComputedStyle.ToCssText(Interpolator.Interpolate(PropertyId.Filter, from, to, 0)).Should().Be("hue-rotate(0deg)");
    }

    [Spec("filter-effects-1", "https://www.w3.org/TR/filter-effects-1/#interpolation-of-filters")]
    [TestMethod]
    [DataRow("blur(2px)", "brightness(2)")]
    [DataRow("none", "url(#source)")]
    public void Incompatible_filter_lists_do_not_start_normal_transitions(string fromText, string toText)
    {
        Interpolator.CanInterpolate(PropertyId.Filter, Declared("filter", fromText), Declared("filter", toText)).Should().BeFalse();
    }

    private static CssValue Declared(string property, string source)
    {
        var sheet = new CssParser("a{" + property + ":" + source + "}").ParseStyleSheet();
        return CssValueParser.Parse(((StyleRule)sheet.Rules.Single()).Declarations.Single().Value);
    }

    private static string TransformAt(string from, string to, double progress)
    {
        var mid = Interpolator.Interpolate(PropertyId.Transform, Declared("transform", from), Declared("transform", to), progress);
        return TransformParser.AsList(mid) is { } list ? list.ToMatrix(TransformContext.Empty).ToCssString() : mid.ToString()!;
    }

    private static string Matrix(string source)
        => TransformParser.AsList(Declared("transform", source))!.ToMatrix(TransformContext.Empty).ToCssString();

    [TestMethod]
    [DataRow("translate(0px, 0px)", "translate(100px, 40px)", 0.25, "translate(25px, 10px)")]
    [DataRow("none", "rotate(90deg)", 0.5, "rotate(45deg)")]
    [DataRow("translate(10px)", "translate(20px) rotate(90deg)", 0.5, "translate(15px) rotate(45deg)")]
    [DataRow("translateX(0) translateZ(0)", "translateX(40px) translateZ(10px)", 0.5, "translate3d(20px, 0, 5px)")]
    [DataRow("translate(0)", "scale(2)", 0.5, "scale(1.5)")]
    [DataRow("rotate(0deg) scale(1)", "rotate(0deg) translate(10px)", 0.5, "translate(5px)")]
    [DataRow("rotateX(0deg)", "rotateY(90deg)", 1, "rotateY(90deg)")]
    [DataRow("rotate(0deg)", "rotate(720deg)", 0.25, "rotate(180deg)")]
    [DataRow("none", "matrix3d(1,0,0,0, 0,1,0,0, 0,0,1,0, 40,0,0,1)", 0.5, "translateX(20px)")]
    public void Transform_lists_interpolate_per_spec(string from, string to, double progress, string expected)
    {
        TransformAt(from, to, progress).Should().Be(Matrix(expected));
    }

    [TestMethod]
    public void Transform_lists_with_percentages_blend_at_used_time()
    {
        var mid = Interpolator.Interpolate(PropertyId.Transform, Declared("transform", "translate(50%) rotate(0deg)"), Declared("transform", "scale(2)"), 0.5);
        var list = TransformParser.AsList(mid)!;

        list.NeedsContext.Should().BeTrue();
        var m = list.ToMatrix(new TransformContext(100, 100));
        m.M41.Should().BeApproximately(25, 1e-9);
        m.M11.Should().BeApproximately(1.5, 1e-9);
    }

    [TestMethod]
    [DataRow("translate", "none", "40px 20px", 0.5, "20px 10px")]
    [DataRow("translate", "0px", "100%", 0.25, "calc(0.75 * 0px + 0.25 * 100%)")]
    [DataRow("scale", "none", "3", 0.5, "2")]
    [DataRow("scale", "1 2", "3 4 5", 0.5, "2 3 3")]
    [DataRow("rotate", "none", "90deg", 0.5, "45deg")]
    [DataRow("rotate", "x 0deg", "y 90deg", 0.5, "y 45deg")]
    [DataRow("rotate", "z 0deg", "z 1turn", 0.25, "90deg")]
    public void Individual_transform_properties_interpolate(string property, string from, string to, double progress, string expected)
    {
        PropertyRegistry.TryGetPropertyId(property, out var id).Should().BeTrue();

        var mid = Interpolator.Interpolate(id, Declared(property, from), Declared(property, to), progress);

        if (expected.StartsWith("calc", StringComparison.Ordinal))
        {
            TransformParser.AsTranslate(mid)!.ToMatrix(new TransformContext(200, 0)).M41.Should().BeApproximately(50, 1e-9);
            return;
        }

        mid.ToString().Should().Be(expected);
    }

    [TestMethod]
    public void Rotations_about_different_axes_slerp()
    {
        var mid = TransformParser.AsRotate(Interpolator.Interpolate(PropertyId.Rotate, Declared("rotate", "x 90deg"), Declared("rotate", "y 90deg"), 0.5))!;
        var length = Math.Sqrt((mid.AxisX * mid.AxisX) + (mid.AxisY * mid.AxisY) + (mid.AxisZ * mid.AxisZ));

        (mid.AxisX / length).Should().BeApproximately(Math.Sqrt(0.5), 1e-9);
        (mid.AxisY / length).Should().BeApproximately(Math.Sqrt(0.5), 1e-9);
        mid.Angle.InDegrees.Should().BeApproximately(70.528779, 1e-5);
    }

    [TestMethod]
    public void IsAnimatable_returns_true_for_opacity_and_color()
    {
        Interpolator.IsAnimatable(PropertyId.Opacity).Should().BeTrue();
        Interpolator.IsAnimatable(PropertyId.Color).Should().BeTrue();
        Interpolator.IsAnimatable(PropertyId.Transform).Should().BeTrue();
        Interpolator.IsAnimatable(PropertyId.Translate).Should().BeTrue();
        Interpolator.IsAnimatable(PropertyId.Scale).Should().BeTrue();
        Interpolator.IsAnimatable(PropertyId.Rotate).Should().BeTrue();
        Interpolator.IsAnimatable(PropertyId.Display).Should().BeFalse();
    }
}
