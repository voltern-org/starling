using AwesomeAssertions;
using Starling.Paint.Backend;
namespace Starling.Paint.Tests;

[TestClass]
public sealed class PaintBackendSelectorTests
{
    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void Unset_or_blank_defaults_to_vello_cpu(string? value)
        => PaintBackendSelector.Parse(value).Should().Be(PaintBackendKind.VelloCpu);

    [TestMethod]
    [DataRow("vello-cpu", "VelloCpu")]
    [DataRow("Vello-CPU", "VelloCpu")]
    [DataRow(" VELLO-CPU ", "VelloCpu")]
    public void Recognised_values_parse_case_and_whitespace_insensitive(string value, string expectedName)
        => PaintBackendSelector.Parse(value).ToString().Should().Be(expectedName);

    [TestMethod]
    [DataRow("skia")]
    [DataRow("graphite")]
    [DataRow("vello")]
    public void Unknown_values_throw_naming_the_env_var_and_allowed_values(string value)
    {
        var act = () => PaintBackendSelector.Parse(value);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*STARLING_PAINT_BACKEND*")
            .WithMessage("*vello-cpu*");
    }
}
