using AwesomeAssertions;
using Starling.Css.Values;
using Starling.Spec;

namespace Starling.Css.Tests;

[Spec("css-values-4", "https://www.w3.org/TR/css-values-4/")]

[TestClass]
public class CssCalcResolverTests
{
    private static CssResolutionContext Ctx(double fontSize = 16, double rootFontSize = 16,
        double lineHeight = 19.2, double vw = 1024, double vh = 768,
        double cw = 1024, double ch = 768, double pctBasis = 0)
        => CssResolutionContext.Default with
        {
            FontSizePx = fontSize,
            RootFontSizePx = rootFontSize,
            LineHeightPx = lineHeight,
            RootLineHeightPx = lineHeight,
            ViewportWidthPx = vw,
            ViewportHeightPx = vh,
            SmallViewportWidthPx = vw,
            SmallViewportHeightPx = vh,
            LargeViewportWidthPx = vw,
            LargeViewportHeightPx = vh,
            DynamicViewportWidthPx = vw,
            DynamicViewportHeightPx = vh,
            ContainerWidthPx = cw,
            ContainerHeightPx = ch,
            PercentageBasisPx = pctBasis,
        };

    [TestMethod]
    public void Em_resolves_against_FontSize()
    {
        var l = new CssLength(2, CssLengthUnit.Em);
        var r = CssCalcResolver.Resolve(l, Ctx(fontSize: 20));
        r.Should().BeOfType<CssLength>().Which.Value.Should().Be(40);
    }

    [TestMethod]
    public void Rem_resolves_against_RootFontSize()
    {
        var l = new CssLength(1.5, CssLengthUnit.Rem);
        var r = CssCalcResolver.Resolve(l, Ctx(rootFontSize: 18));
        r.Should().BeOfType<CssLength>().Which.Value.Should().Be(27);
    }

    [TestMethod]
    public void Lh_resolves_against_LineHeight()
    {
        var l = new CssLength(2, CssLengthUnit.Lh);
        var r = CssCalcResolver.Resolve(l, Ctx(lineHeight: 20));
        r.Should().BeOfType<CssLength>().Which.Value.Should().Be(40);
    }

    [TestMethod]
    public void Vh_and_Vw_resolve_against_viewport()
    {
        var ctx = Ctx(vw: 1000, vh: 500);
        CssCalcResolver.Resolve(new CssLength(50, CssLengthUnit.Vw), ctx)
            .Should().BeOfType<CssLength>().Which.Value.Should().Be(500);
        CssCalcResolver.Resolve(new CssLength(100, CssLengthUnit.Vh), ctx)
            .Should().BeOfType<CssLength>().Which.Value.Should().Be(500);
    }

    [TestMethod]
    public void Svh_lvh_dvh_resolve_independently()
    {
        var ctx = CssResolutionContext.Default with
        {
            SmallViewportHeightPx = 500,
            LargeViewportHeightPx = 900,
            DynamicViewportHeightPx = 700,
        };
        CssCalcResolver.Resolve(new CssLength(100, CssLengthUnit.Svh), ctx)
            .Should().BeOfType<CssLength>().Which.Value.Should().Be(500);
        CssCalcResolver.Resolve(new CssLength(100, CssLengthUnit.Lvh), ctx)
            .Should().BeOfType<CssLength>().Which.Value.Should().Be(900);
        CssCalcResolver.Resolve(new CssLength(100, CssLengthUnit.Dvh), ctx)
            .Should().BeOfType<CssLength>().Which.Value.Should().Be(700);
    }

    [TestMethod]
    public void Cqw_resolves_against_container_width()
    {
        var ctx = Ctx(cw: 400, ch: 200);
        CssCalcResolver.Resolve(new CssLength(50, CssLengthUnit.Cqw), ctx)
            .Should().BeOfType<CssLength>().Which.Value.Should().Be(200);
        CssCalcResolver.Resolve(new CssLength(50, CssLengthUnit.Cqh), ctx)
            .Should().BeOfType<CssLength>().Which.Value.Should().Be(100);
    }

    [TestMethod]
    public void Percentage_resolves_against_percentage_basis()
    {
        var pct = new CssPercentage(50);
        CssCalcResolver.Resolve(pct, Ctx(pctBasis: 400))
            .Should().BeOfType<CssLength>().Which.Value.Should().Be(200);
    }

    [TestMethod]
    public void Calc_100vh_minus_80px_resolves_to_pixels()
    {
        // build calc(100vh - 80px) tree manually
        var tree = new CalcBinary(
            CalcOperator.Subtract,
            new CalcLength(100, CssLengthUnit.Vh),
            new CalcLength(80, CssLengthUnit.Px),
            NumericType.Length);
        var calc = new CssCalc(tree);
        var r = calc.Resolve(Ctx(vh: 800));
        r.Should().BeOfType<CssLength>().Which.Value.Should().Be(720);
    }

    [TestMethod]
    public void Calc_with_percentage_resolves_against_basis()
    {
        var tree = new CalcBinary(
            CalcOperator.Add,
            new CalcPercentage(50),
            new CalcLength(10, CssLengthUnit.Px),
            NumericType.LengthPercentage);
        var calc = new CssCalc(tree);
        var r = calc.Resolve(Ctx(pctBasis: 200));
        r.Should().BeOfType<CssLength>().Which.Value.Should().Be(110);
    }

    [TestMethod]
    public void Calc_min_of_mixed_units_resolves()
    {
        var tree = new CalcFunction("min",
            new CalcNode[] { new CalcLength(50, CssLengthUnit.Vw), new CalcLength(100, CssLengthUnit.Px) },
            NumericType.Length);
        var calc = new CssCalc(tree);
        // 50vw at vw=300 = 150 → min is 100px
        var r = calc.Resolve(Ctx(vw: 300));
        r.Should().BeOfType<CssLength>().Which.Value.Should().Be(100);
    }

    [TestMethod]
    public void Calc_clamp_of_mixed_units_resolves()
    {
        var tree = new CalcFunction("clamp",
            new CalcNode[]
            {
                new CalcLength(1, CssLengthUnit.Rem),
                new CalcLength(50, CssLengthUnit.Vw),
                new CalcLength(3, CssLengthUnit.Rem),
            },
            NumericType.Length);
        var calc = new CssCalc(tree);
        // 1rem=16, 50vw at vw=100 → 50, 3rem=48 → clamp(16, 50, 48) = 48
        var r = calc.Resolve(Ctx(rootFontSize: 16, vw: 100));
        r.Should().BeOfType<CssLength>().Which.Value.Should().Be(48);
    }

    [TestMethod]
    public void Calc_nested_with_multiply_resolves()
    {
        // calc(2em + 100% * 0.5)
        var tree = new CalcBinary(
            CalcOperator.Add,
            new CalcLength(2, CssLengthUnit.Em),
            new CalcBinary(CalcOperator.Multiply,
                new CalcPercentage(100),
                new CalcNumber(0.5),
                NumericType.Percentage),
            NumericType.LengthPercentage);
        var calc = new CssCalc(tree);
        // 2em = 32, 100% * 0.5 = 50%, basis=200 → 100, total 132
        var r = calc.Resolve(Ctx(fontSize: 16, pctBasis: 200));
        r.Should().BeOfType<CssLength>().Which.Value.Should().Be(132);
    }

    [TestMethod]
    public void Calc_with_absolute_only_passes_through()
    {
        var tree = new CalcBinary(
            CalcOperator.Add,
            new CalcLength(10, CssLengthUnit.Px),
            new CalcLength(20, CssLengthUnit.Px),
            NumericType.Length);
        var calc = new CssCalc(tree);
        var r = calc.Resolve(CssResolutionContext.Default);
        r.Should().BeOfType<CssLength>().Which.Value.Should().Be(30);
    }

    [TestMethod]
    [Spec("css-values-4", "https://drafts.csswg.org/css-values-4/#comp-func", section: "10.2")]
    public void Comparison_mixing_percentage_and_length_waits_for_the_basis()
    {
        // clamp(24px, 10%, 60px) and max(24px, min(10%, 60px)).
        var clamp = new CssCalc(new CalcFunction(
            "clamp",
            [new CalcLength(24, CssLengthUnit.Px), new CalcPercentage(10), new CalcLength(60, CssLengthUnit.Px)],
            NumericType.Length));
        var nested = new CssCalc(new CalcFunction(
            "max",
            [
                new CalcLength(24, CssLengthUnit.Px),
                new CalcFunction("min", [new CalcPercentage(10), new CalcLength(60, CssLengthUnit.Px)], NumericType.Length),
            ],
            NumericType.Length));
        var noBasis = CssResolutionContext.Default with { PercentageBasisPx = double.NaN };

        foreach (var value in new[] { clamp, nested })
        {
            var computed = CssCalcResolver.Resolve(value, noBasis);
            computed.Should().BeOfType<CssCalc>("the percentage is not known until layout");
            CssCalcResolver.Resolve(computed, Ctx(pctBasis: 512)).Should().BeOfType<CssLength>().Which.Value.Should().BeApproximately(51.2, 0.001);
            CssCalcResolver.Resolve(computed, Ctx(pctBasis: 100)).Should().BeOfType<CssLength>().Which.Value.Should().Be(24);
        }
    }

    [TestMethod]
    public void Resolve_non_length_value_returns_input()
    {
        var v = new CssNumber(42);
        CssCalcResolver.Resolve(v, CssResolutionContext.Default).Should().BeSameAs(v);
    }

    [TestMethod]
    public void Resolve_pixel_length_reuses_the_input()
    {
        var v = new CssLength(50, CssLengthUnit.Px);
        CssCalcResolver.Resolve(v, CssResolutionContext.Default).Should().BeSameAs(v);
    }

    [TestMethod]
    public void Resolve_absolute_unit_converts_to_px()
    {
        var v = new CssLength(1, CssLengthUnit.In);
        var r = CssCalcResolver.Resolve(v, CssResolutionContext.Default);
        r.Should().BeOfType<CssLength>().Which.Value.Should().Be(96);
    }
}
