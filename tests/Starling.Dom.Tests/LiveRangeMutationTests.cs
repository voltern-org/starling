// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Dom.Tests;

/// <summary>
/// Live range boundary points follow child insertion and removal in their
/// container.
/// </summary>
[TestClass]
[Spec("dom", "https://dom.spec.whatwg.org/#concept-live-range", "5.5")]
public sealed class LiveRangeMutationTests
{
    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#concept-node-insert", "insert")]
    public void Inserting_before_a_boundary_moves_it_by_one()
    {
        var (doc, parent, children) = ParentWithChildren(3);
        var range = new DomRange(doc);
        range.SetStart(parent, 1);
        range.SetEnd(parent, 3);

        parent.InsertBefore(doc.CreateElement("p"), children[0]);

        range.StartOffset.Should().Be(2);
        range.EndOffset.Should().Be(4);
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#concept-node-insert", "insert")]
    public void Inserting_at_a_boundary_leaves_it_in_place()
    {
        var (doc, parent, children) = ParentWithChildren(3);
        var range = new DomRange(doc);
        range.SetStart(parent, 1);
        range.SetEnd(parent, 2);

        // The new node lands at index 1: the start offset is not greater than
        // the index and stays, the end offset is greater and moves.
        parent.InsertBefore(doc.CreateElement("p"), children[1]);

        range.StartOffset.Should().Be(1);
        range.EndOffset.Should().Be(3);
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#concept-node-insert", "insert")]
    public void Appending_leaves_a_boundary_at_the_end_in_place()
    {
        var (doc, parent, _) = ParentWithChildren(3);
        var range = new DomRange(doc);
        range.SetStart(parent, 1);
        range.SetEnd(parent, 3);

        parent.AppendChild(doc.CreateElement("p"));

        range.StartOffset.Should().Be(1);
        range.EndOffset.Should().Be(3);
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#concept-node-insert", "insert")]
    public void Inserting_a_fragment_moves_a_later_boundary_by_its_child_count()
    {
        var (doc, parent, children) = ParentWithChildren(3);
        var range = new DomRange(doc);
        range.SetStart(parent, 2);
        range.SetEnd(parent, 3);
        var fragment = doc.CreateDocumentFragment();
        fragment.AppendChild(doc.CreateElement("p"));
        fragment.AppendChild(doc.CreateElement("p"));

        parent.InsertBefore(fragment, children[1]);

        range.StartOffset.Should().Be(4);
        range.EndOffset.Should().Be(5);
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#concept-node-remove", "remove")]
    public void Removing_before_a_boundary_moves_it_back_by_one()
    {
        var (doc, parent, children) = ParentWithChildren(3);
        var range = new DomRange(doc);
        range.SetStart(parent, 2);
        range.SetEnd(parent, 3);

        parent.RemoveChild(children[0]);

        range.StartOffset.Should().Be(1);
        range.EndOffset.Should().Be(2);
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#concept-node-remove", "remove")]
    public void Removing_the_container_of_a_boundary_moves_it_to_the_parent()
    {
        var (doc, parent, children) = ParentWithChildren(3);
        var text = doc.CreateTextNode("abc");
        children[1].AppendChild(text);
        var range = new DomRange(doc);
        range.SetStart(text, 1);
        range.SetEnd(text, 2);

        parent.RemoveChild(children[1]);

        range.StartContainer.Should().BeSameAs(parent);
        range.StartOffset.Should().Be(1);
        range.EndContainer.Should().BeSameAs(parent);
        range.EndOffset.Should().Be(1);
    }

    private static (Document Doc, Element Parent, Element[] Children) ParentWithChildren(int count)
    {
        var doc = new Document();
        var parent = doc.CreateElement("div");
        doc.AppendChild(parent);
        var children = new Element[count];
        for (var i = 0; i < count; i++)
        {
            children[i] = doc.CreateElement("span");
            parent.AppendChild(children[i]);
        }

        return (doc, parent, children);
    }
}
