// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Dom.Tests;

[TestClass]
[Spec("html", "https://html.spec.whatwg.org/multipage/common-dom-interfaces.html#reflecting-content-attributes-in-idl-attributes", "2.6.1")]
public sealed class ReflectedAttributesTests
{
    [TestMethod]
    [DataRow("42", 42d)]
    [DataRow("  -7px", -7d)]
    [DataRow("+3.9", 3d)]
    [DataRow("", null)]
    [DataRow("x1", null)]
    [DataRow("- 1", null)]
    [Spec("html", "https://html.spec.whatwg.org/multipage/common-microsyntaxes.html#rules-for-parsing-integers", "2.3.4.1")]
    public void Integers_parse_by_the_HTML_rules(string input, double? expected) =>
        ReflectedAttributes.ParseInteger(input).Should().Be(expected);

    [TestMethod]
    [DataRow("1.5", 1.5)]
    [DataRow(" -.5e1x", -5d)]
    [DataRow("2.", 2d)]
    [DataRow("1e", 1d)]
    [DataRow("-0", 0d)]
    [DataRow(".", null)]
    [DataRow("e5", null)]
    [DataRow("1e999", null)]
    [Spec("html", "https://html.spec.whatwg.org/multipage/common-microsyntaxes.html#rules-for-parsing-floating-point-number-values", "2.3.4.3")]
    public void Floating_point_numbers_parse_by_the_HTML_rules(string input, double? expected) =>
        ReflectedAttributes.ParseFloat(input).Should().Be(expected);

    [TestMethod]
    public void Long_getters_use_the_default_outside_their_range()
    {
        var e = new Document().CreateElement("div");
        ReflectedAttributes.GetLong(e, "n", 5).Should().Be(5, "the attribute is absent");

        e.SetAttribute("n", "-3");
        ReflectedAttributes.GetLong(e, "n", 5).Should().Be(-3);
        ReflectedAttributes.GetNonNegativeLong(e, "n", -1).Should().Be(-1);
        ReflectedAttributes.GetUnsignedLong(e, "n", 7).Should().Be(7);

        e.SetAttribute("n", "2147483648");
        ReflectedAttributes.GetLong(e, "n", 5).Should().Be(5);
        ReflectedAttributes.GetUnsignedLong(e, "n", 7).Should().Be(7);
        ReflectedAttributes.GetUnsignedLong(e, "n", 1, min: 1, max: 1000).Should().Be(1000, "a clamped attribute does not use the default above its range");

        e.SetAttribute("n", "0");
        ReflectedAttributes.GetPositiveUnsignedLong(e, "n", 20).Should().Be(20);
        ReflectedAttributes.GetUnsignedLong(e, "n", 1, min: 1, max: 1000).Should().Be(1);
    }

    [TestMethod]
    public void Long_setters_store_the_default_or_throw_for_a_value_that_is_not_allowed()
    {
        var e = new Document().CreateElement("div");

        ReflectedAttributes.SetUnsignedLong(e, "n", 4000000000, defaultValue: 3);
        e.GetAttribute("n").Should().Be("3");

        ReflectedAttributes.SetPositiveUnsignedLong(e, "n", 0, defaultValue: 2, fallback: true);
        e.GetAttribute("n").Should().Be("2");

        var zero = () => ReflectedAttributes.SetPositiveUnsignedLong(e, "n", 0, defaultValue: 2, fallback: false);
        zero.Should().Throw<DomException>().Which.Name.Should().Be("IndexSizeError");
        var negative = () => ReflectedAttributes.SetNonNegativeLong(e, "n", -1);
        negative.Should().Throw<DomException>().Which.Name.Should().Be("IndexSizeError");
        e.GetAttribute("n").Should().Be("2", "a setter that throws does not change the attribute");
    }

    [TestMethod]
    public void Positive_double_ignores_a_value_that_is_not_positive()
    {
        var e = new Document().CreateElement("div");
        e.SetAttribute("n", "-1.5");
        ReflectedAttributes.GetDouble(e, "n", 9).Should().Be(-1.5);
        ReflectedAttributes.GetPositiveDouble(e, "n", 9).Should().Be(9);
    }

    [TestMethod]
    public void Element_reference_uses_the_ID_until_an_element_is_set_explicitly()
    {
        var doc = new Document();
        var root = doc.CreateElement("html");
        doc.AppendChild(root);
        var owner = doc.CreateElement("div");
        var first = doc.CreateElement("span");
        var second = doc.CreateElement("span");
        first.SetAttribute("id", "x");
        second.SetAttribute("id", "x");
        root.AppendChild(owner);
        root.AppendChild(first);
        root.AppendChild(second);

        ReflectedAttributes.GetElement(owner, "ref").Should().BeNull();
        ReflectedAttributes.GetElements(owner, "ref").Should().BeNull();

        owner.SetAttribute("ref", "x missing");
        ReflectedAttributes.GetElement(owner, "ref").Should().BeNull("the whole value is one ID");
        ReflectedAttributes.GetElements(owner, "ref").Should().Equal(first);

        ReflectedAttributes.SetElement(owner, "ref", second);
        owner.GetAttribute("ref").Should().Be("");
        ReflectedAttributes.GetElement(owner, "ref").Should().BeSameAs(second);

        root.RemoveChild(second);
        ReflectedAttributes.GetElement(owner, "ref").Should().BeNull("the explicit element is in another tree");

        ReflectedAttributes.SetElements(owner, "ref", [first, second]);
        ReflectedAttributes.GetElements(owner, "ref").Should().Equal(first);

        ReflectedAttributes.SetElements(owner, "ref", null);
        owner.HasAttribute("ref").Should().BeFalse();
    }
}
