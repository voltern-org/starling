using AwesomeAssertions;
using Starling.Css.Animations;
using Starling.Css.Properties;
using Starling.Spec;
using Starling.Css.Values;
using Starling.Dom;
namespace Starling.Css.Tests;

/// <summary>
/// Additional CSS Transitions Level 1 conformance tests.
/// Reference: https://www.w3.org/TR/css-transitions-1/ §3.
/// </summary>
[TestClass]
public sealed class TransitionEngineSpecTests
{
    private static Func<PropertyId, CssValue?> Props(
        CssValue? property = null,
        CssValue? duration = null,
        CssValue? delay = null,
        CssValue? timing = null)
    {
        return id => id switch
        {
            PropertyId.TransitionProperty => property ?? new CssKeyword("all"),
            PropertyId.TransitionDuration => duration ?? new CssTime(0.2, CssTimeUnit.Seconds),
            PropertyId.TransitionDelay => delay ?? new CssTime(0, CssTimeUnit.Seconds),
            PropertyId.TransitionTimingFunction => timing ?? new CssKeyword("linear"),
            _ => null,
        };
    }

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#propdef-max-height")]
    [SpecFact]
    public void Maximum_height_transitions_between_lengths_and_leaves_none_discrete()
    {
        var engine = new TransitionEngine();
        var element = new Element("div");
        engine.OnValueChanged(element, PropertyId.MaxHeight, CssLength.Zero, new CssLength(80, CssLengthUnit.Px), Props());
        engine.Tick(50);
        engine.GetEffective(element, PropertyId.MaxHeight).Should().Be(new CssLength(20, CssLengthUnit.Px));
        engine.OnValueChanged(element, PropertyId.MaxHeight, new CssLength(80, CssLengthUnit.Px), new CssKeyword("none"), Props());
        engine.GetEffective(element, PropertyId.MaxHeight).Should().BeNull();
    }

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#propdef-max-height")]
    [SpecFact]
    public void Maximum_height_blends_lengths_with_percentages_and_clamps_negative_samples()
    {
        var sample = Interpolator.Interpolate(PropertyId.MaxHeight, new CssLength(40, CssLengthUnit.Px), new CssPercentage(20), 0.5);
        var calc = sample.Should().BeOfType<CssCalc>().Subject;
        calc.Resolve(CssResolutionContext.Default with { PercentageBasisPx = 200 }).Should().Be(new CssLength(40, CssLengthUnit.Px));
        Interpolator.Interpolate(PropertyId.MaxHeight, new CssLength(10, CssLengthUnit.Px), new CssLength(30, CssLengthUnit.Px), -1)
            .Should().Be(CssLength.Zero);
    }

    [Spec("css-backgrounds-3", "https://drafts.csswg.org/css-backgrounds-3/#border-radius")]
    [TestMethod]
    [DataRow(PropertyId.BorderTopLeftRadius)]
    [DataRow(PropertyId.BorderTopRightRadius)]
    [DataRow(PropertyId.BorderBottomRightRadius)]
    [DataRow(PropertyId.BorderBottomLeftRadius)]
    public void The_radius_shorthand_transitions_both_axes_of_each_corner(PropertyId corner)
    {
        var engine = new TransitionEngine();
        var element = new Element("div");
        var start = new CssLength(20, CssLengthUnit.Px);
        var end = new CssValueList([new CssLength(10, CssLengthUnit.Px), new CssLength(30, CssLengthUnit.Px)]);
        engine.OnValueChanged(element, corner, start, end, Props(property: new CssKeyword("border-radius")));
        engine.Tick(100);
        var sample = engine.GetEffective(element, corner).Should().BeOfType<CssValueList>().Subject;
        sample.Values.Should().Equal(new CssLength(15, CssLengthUnit.Px), new CssLength(25, CssLengthUnit.Px));
    }

    // CSS Transitions 1 §3 — "If the combined duration is zero, no
    // transition is generated." A zero-duration change snaps to the new
    // value immediately without creating an active running transition.
    [TestMethod]
    public void Zero_duration_with_zero_delay_does_not_create_running_transition()
    {
        var engine = new TransitionEngine();
        var el = new Element("div");
        engine.OnValueChanged(el, PropertyId.Opacity, new CssNumber(0), new CssNumber(1), Props(
            duration: new CssTime(0, CssTimeUnit.Milliseconds)));

        engine.ActiveCount.Should().Be(0);
        engine.GetEffective(el, PropertyId.Opacity).Should().BeNull();
    }

    // CSS Transitions 1 §3 — transition-property: all should match every
    // animatable property (the default helper uses "all"; this verifies
    // multiple properties on the same element each start transitions).
    [TestMethod]
    public void Property_all_starts_transitions_for_every_changed_property()
    {
        var engine = new TransitionEngine();
        var el = new Element("div");

        engine.OnValueChanged(el, PropertyId.Opacity, new CssNumber(0), new CssNumber(1), Props(
            duration: new CssTime(200, CssTimeUnit.Milliseconds)));
        engine.OnValueChanged(
            el, PropertyId.Width, new CssLength(0, CssLengthUnit.Px), new CssLength(200, CssLengthUnit.Px), Props(
                duration: new CssTime(200, CssTimeUnit.Milliseconds)));

        engine.ActiveCount.Should().Be(2);
    }

    // CSS Transitions 1 §3 — completing a transition emits exactly one
    // completion event and clears the active state.
    [TestMethod]
    public void Completed_transition_reports_completion_once_and_clears_state()
    {
        var engine = new TransitionEngine();
        var el = new Element("div");
        engine.OnValueChanged(el, PropertyId.Opacity, new CssNumber(0), new CssNumber(1), Props(
            duration: new CssTime(100, CssTimeUnit.Milliseconds)));

        engine.Tick(100).Should().Be(1);
        engine.ActiveCount.Should().Be(0);

        // Subsequent ticks after completion must not re-report.
        engine.Tick(200).Should().Be(0);
    }

    // CSS Transitions 1 §3 — after a transition completes, the next
    // value change starts a fresh transition (from the held final value).
    [TestMethod]
    public void New_target_after_completion_starts_fresh_transition()
    {
        var engine = new TransitionEngine();
        var el = new Element("div");
        engine.OnValueChanged(el, PropertyId.Opacity, new CssNumber(0), new CssNumber(1), Props(
            duration: new CssTime(100, CssTimeUnit.Milliseconds)));
        engine.Tick(100); // complete

        engine.OnValueChanged(el, PropertyId.Opacity, new CssNumber(1), new CssNumber(0), Props(
            duration: new CssTime(100, CssTimeUnit.Milliseconds)));

        engine.ActiveCount.Should().Be(1);
        engine.Tick(150); // 50ms into new transition
        ((CssNumber)engine.GetEffective(el, PropertyId.Opacity)!).Value
            .Should().BeApproximately(0.5, 1e-6);
    }
}
