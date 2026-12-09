// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;

namespace Starling.Ui.Tests;

[TestClass]
public sealed class WidgetTreeTests
{
    private static readonly Widget.Column EmptyColumn = W.Column();

    [TestMethod]
    public void Children_join_the_container_they_name_in_list_order()
    {
        var tree = WidgetTree.Assemble(
        [
            new WidgetNode(null, EmptyColumn),
            new WidgetNode(0, W.Body("first")),
            new WidgetNode(0, W.Section("Saved")),
            new WidgetNode(2, W.Body("inner one")),
            new WidgetNode(0, W.Body("last")),
            new WidgetNode(2, W.Body("inner two")),
        ]);

        var column = tree.Should().BeOfType<Widget.Column>().Subject;
        column.Children.Should().HaveCount(3);
        column.Children[0].Should().Be(W.Body("first"));
        column.Children[2].Should().Be(W.Body("last"));
        var section = column.Children[1].Should().BeOfType<Widget.Section>().Subject;
        section.Title.Should().Be("Saved");
        section.Children.Should().Equal(W.Body("inner one"), W.Body("inner two"));
    }

    [TestMethod]
    public void A_single_widget_is_the_tree()
    {
        WidgetTree.Assemble([new WidgetNode(null, W.Body("alone"))]).Should().Be(W.Body("alone"));
    }

    [TestMethod]
    public void An_empty_list_is_rejected()
    {
        var assemble = () => WidgetTree.Assemble([]);

        assemble.Should().Throw<ArgumentException>();
    }

    [TestMethod]
    public void A_root_with_a_parent_is_rejected()
    {
        var assemble = () => WidgetTree.Assemble([new WidgetNode(0, EmptyColumn)]);

        assemble.Should().Throw<ArgumentException>();
    }

    [TestMethod]
    public void A_second_root_is_rejected()
    {
        var assemble = () => WidgetTree.Assemble([new WidgetNode(null, EmptyColumn), new WidgetNode(null, W.Body("stray"))]);

        assemble.Should().Throw<ArgumentException>();
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(-1)]
    public void A_parent_that_is_not_an_earlier_widget_is_rejected(int parent)
    {
        var assemble = () => WidgetTree.Assemble(
        [
            new WidgetNode(null, EmptyColumn),
            new WidgetNode(parent, EmptyColumn),
            new WidgetNode(0, EmptyColumn),
        ]);

        assemble.Should().Throw<ArgumentException>();
    }

    [TestMethod]
    public void A_parent_that_is_not_a_container_is_rejected()
    {
        var assemble = () => WidgetTree.Assemble(
        [
            new WidgetNode(null, EmptyColumn),
            new WidgetNode(0, W.Body("leaf")),
            new WidgetNode(1, W.Body("child of a leaf")),
        ]);

        assemble.Should().Throw<ArgumentException>();
    }

    [TestMethod]
    public void A_container_that_already_has_children_is_rejected()
    {
        var assemble = () => WidgetTree.Assemble([new WidgetNode(null, W.Column(W.Body("nested")))]);

        assemble.Should().Throw<ArgumentException>();
    }
}
