using AwesomeAssertions;
namespace Starling.Dom.Tests;

[TestClass]
public class DomTreeTests
{
    [TestMethod]
    public void AppendChild_sets_parent_and_owner_document()
    {
        var doc = new Document();
        var html = doc.CreateElement("html");
        doc.AppendChild(html);
        html.ParentNode.Should().BeSameAs(doc);
        html.OwnerDocument.Should().BeSameAs(doc);
    }

    [TestMethod]
    public void Siblings_link_up_in_insertion_order()
    {
        var doc = new Document();
        var root = doc.CreateElement("div");
        doc.AppendChild(root);
        var a = doc.CreateElement("a");
        var b = doc.CreateElement("b");
        var c = doc.CreateElement("c");
        root.AppendChild(a);
        root.AppendChild(b);
        root.AppendChild(c);

        root.FirstChild.Should().BeSameAs(a);
        root.LastChild.Should().BeSameAs(c);
        a.NextSibling.Should().BeSameAs(b);
        b.NextSibling.Should().BeSameAs(c);
        c.PreviousSibling.Should().BeSameAs(b);
    }

    [TestMethod]
    public void TextContent_concatenates_descendant_text()
    {
        var doc = new Document();
        var p = doc.CreateElement("p");
        doc.AppendChild(p);
        p.AppendChild(doc.CreateTextNode("Hello, "));
        var em = doc.CreateElement("em");
        p.AppendChild(em);
        em.AppendChild(doc.CreateTextNode("world"));
        p.AppendChild(doc.CreateTextNode("."));

        p.TextContent.Should().Be("Hello, world.");
    }

    [TestMethod]
    public void RemoveFromParent_unlinks_and_bumps_mutation_version()
    {
        var doc = new Document();
        var p = doc.CreateElement("p");
        doc.AppendChild(p);
        var v0 = doc.MutationVersion;
        p.RemoveFromParent();
        p.ParentNode.Should().BeNull();
        doc.FirstChild.Should().BeNull();
        doc.MutationVersion.Should().BeGreaterThan(v0);
    }

    [TestMethod]
    public void Body_resolves_first_body_descendant()
    {
        var doc = new Document();
        var html = doc.CreateElement("html");
        doc.AppendChild(html);
        var head = doc.CreateElement("head");
        html.AppendChild(head);
        var body = doc.CreateElement("body");
        html.AppendChild(body);

        doc.Body.Should().BeSameAs(body);
        doc.Head.Should().BeSameAs(head);
    }

    [TestMethod]
    public void InsertBefore_ReplaceChild_and_RemoveChild_maintain_links()
    {
        var doc = new Document();
        var root = doc.CreateElement("div");
        doc.AppendChild(root);
        var a = doc.CreateElement("a");
        var c = doc.CreateElement("c");
        root.AppendChild(a);
        root.AppendChild(c);
        var b = doc.CreateElement("b");

        root.InsertBefore(b, c);

        root.ChildNodes.OfType<Element>().Select(e => e.TagName)
            .Should().ContainInOrder("a", "b", "c");
        a.NextSibling.Should().BeSameAs(b);
        b.PreviousSibling.Should().BeSameAs(a);
        b.NextSibling.Should().BeSameAs(c);

        var d = doc.CreateElement("d");
        root.ReplaceChild(d, b).Should().BeSameAs(b);
        b.ParentNode.Should().BeNull();
        root.ChildNodes.OfType<Element>().Select(e => e.TagName)
            .Should().ContainInOrder("a", "d", "c");

        root.RemoveChild(d).Should().BeSameAs(d);
        d.ParentNode.Should().BeNull();
        root.ChildNodes.OfType<Element>().Select(e => e.TagName)
            .Should().ContainInOrder("a", "c");
    }

    [TestMethod]
    public void InsertBefore_same_node_reference_is_noop()
    {
        var doc = new Document();
        var root = doc.CreateElement("div");
        var child = doc.CreateElement("span");
        doc.AppendChild(root);
        root.AppendChild(child);

        root.InsertBefore(child, child).Should().BeSameAs(child);

        root.ChildNodes.Should().ContainSingle().Which.Should().BeSameAs(child);
        child.ParentNode.Should().BeSameAs(root);
        child.PreviousSibling.Should().BeNull();
        child.NextSibling.Should().BeNull();
    }

    [TestMethod]
    public void InsertBefore_rejects_cycles_and_external_reference_children()
    {
        var doc = new Document();
        var root = doc.CreateElement("div");
        var child = doc.CreateElement("span");
        var grandchild = doc.CreateElement("em");
        doc.AppendChild(root);
        root.AppendChild(child);
        child.AppendChild(grandchild);

        var actCycle = () => grandchild.AppendChild(root);
        actCycle.Should().Throw<DomException>().Which.Name.Should().Be("HierarchyRequestError");

        var outsider = doc.CreateElement("p");
        var actReference = () => root.InsertBefore(doc.CreateElement("a"), outsider);
        actReference.Should().Throw<DomException>().Which.Name.Should().Be("NotFoundError");
    }

    [TestMethod]
    public void OwnerDocument_propagates_to_reparented_subtrees()
    {
        var doc1 = new Document();
        var doc2 = new Document();
        var root = doc1.CreateElement("div");
        var child = doc1.CreateElement("span");
        root.AppendChild(child);
        doc1.AppendChild(root);

        doc2.AppendChild(root);

        root.OwnerDocument.Should().BeSameAs(doc2);
        child.OwnerDocument.Should().BeSameAs(doc2);
        doc1.FirstChild.Should().BeNull();
    }

    [TestMethod]
    public void Element_attributes_are_case_insensitive_and_mutate_document_version()
    {
        var doc = new Document();
        var el = doc.CreateElement("div");
        doc.AppendChild(el);
        var v0 = doc.MutationVersion;

        el.SetAttribute("ID", "main");
        el.GetAttribute("id").Should().Be("main");
        el.Id.Should().Be("main");
        el.HasAttribute("id").Should().BeTrue();
        el.Attributes.Should().ContainSingle(a => a.Name == "id" && a.Value == "main");
        doc.MutationVersion.Should().BeGreaterThan(v0);

        el.Id = "other";
        el.GetAttribute("ID").Should().Be("other");
        el.RemoveAttribute("id");
        el.HasAttribute("id").Should().BeFalse();
    }

    [TestMethod]
    public void Document_lookup_collections_are_live()
    {
        var doc = new Document();
        var root = doc.CreateElement("div");
        doc.AppendChild(root);
        var byTag = doc.GetElementsByTagName("p");
        var byClass = doc.GetElementsByClassName("selected");

        byTag.Should().BeEmpty();
        byClass.Should().BeEmpty();

        var p = doc.CreateElement("p");
        p.Id = "intro";
        p.ClassList.Add("selected");
        root.AppendChild(p);

        doc.GetElementById("intro").Should().BeSameAs(p);
        byTag.Should().ContainSingle().Which.Should().BeSameAs(p);
        byClass.Should().ContainSingle().Which.Should().BeSameAs(p);

        p.ClassList.Remove("selected").Should().BeTrue();
        byClass.Should().BeEmpty();
    }

    [TestMethod]
    public void DocumentFragment_inserts_children_and_is_emptied()
    {
        var doc = new Document();
        var root = doc.CreateElement("div");
        doc.AppendChild(root);
        var fragment = doc.CreateDocumentFragment();
        var a = doc.CreateElement("a");
        var b = doc.CreateElement("b");
        fragment.AppendChild(a);
        fragment.AppendChild(b);

        root.AppendChild(fragment);

        fragment.FirstChild.Should().BeNull();
        root.ChildNodes.OfType<Element>().Select(e => e.TagName)
            .Should().ContainInOrder("a", "b");
        a.ParentNode.Should().BeSameAs(root);
        b.ParentNode.Should().BeSameAs(root);
    }

    [TestMethod]
    public void TextContent_setter_replaces_children_with_text_node()
    {
        var doc = new Document();
        var root = doc.CreateElement("div");
        root.AppendChild(doc.CreateElement("span"));
        doc.AppendChild(root);

        root.TextContent = "hello";

        root.ChildNodes.Should().ContainSingle()
            .Which.Should().BeOfType<Text>()
            .Which.Data.Should().Be("hello");
        root.TextContent.Should().Be("hello");
    }

    [TestMethod]
    public void CharacterData_exposes_node_value_and_mutates_document_version()
    {
        var doc = new Document();
        var text = doc.CreateText("before");
        doc.AppendChild(text);
        var v0 = doc.MutationVersion;

        text.NodeName.Should().Be("#text");
        text.NodeValue.Should().Be("before");
        text.NodeValue = "after";

        text.Data.Should().Be("after");
        text.TextContent.Should().Be("after");
        doc.MutationVersion.Should().BeGreaterThan(v0);
    }

    [TestMethod]
    public void Document_creates_comments_doctypes_fragments_cdata_and_processing_instructions()
    {
        var doc = new Document();
        var type = doc.CreateDocumentType("html", "", "about:legacy-compat");
        var comment = doc.CreateComment("hello");
        var cdata = doc.CreateCDataSection("raw");
        var pi = doc.CreateProcessingInstruction("xml-stylesheet", "href='x'");

        doc.AppendChild(type);
        doc.AppendChild(comment);
        doc.AppendChild(cdata);
        doc.AppendChild(pi);

        doc.DocType.Should().BeSameAs(type);
        type.NodeName.Should().Be("html");
        type.SystemId.Should().Be("about:legacy-compat");
        comment.NodeName.Should().Be("#comment");
        comment.NodeValue.Should().Be("hello");
        cdata.NodeName.Should().Be("#cdata-section");
        pi.NodeName.Should().Be("xml-stylesheet");
    }

    [TestMethod]
    public void Descendants_handles_deep_trees_without_recursive_stack_overflow()
    {
        var doc = new Document();
        var root = doc.CreateElement("root");
        doc.AppendChild(root);

        const int depth = 12_000;
        var cursor = root;
        for (var i = 0; i < depth; i++)
        {
            var child = doc.CreateElement("n");
            cursor.AppendChild(child);
            cursor = child;
        }

        root.Descendants().Count().Should().Be(depth);
    }

    [TestMethod]
    public void OwnerDocument_propagation_handles_deep_reparenting_without_recursive_stack_overflow()
    {
        var doc1 = new Document();
        var doc2 = new Document();
        var root = doc1.CreateElement("root");
        doc1.AppendChild(root);

        const int depth = 8_000;
        var cursor = root;
        for (var i = 0; i < depth; i++)
        {
            var child = doc1.CreateElement("n");
            cursor.AppendChild(child);
            cursor = child;
        }

        doc2.AppendChild(root);
        root.OwnerDocument.Should().BeSameAs(doc2);
        cursor.OwnerDocument.Should().BeSameAs(doc2);
    }

    [TestMethod]
    public void ClassList_stays_coherent_across_adds_and_removes()
    {
        var doc = new Document();
        var el = doc.CreateElement("div");

        el.ClassList.Add("a");
        el.ClassList.Add("b");
        el.GetAttribute("class").Should().Be("a b");
        el.ClassList.Contains("a").Should().BeTrue();
        el.ClassList.Contains("b").Should().BeTrue();
        el.ClassList.Count.Should().Be(2);

        el.ClassList.Remove("a").Should().BeTrue();
        el.GetAttribute("class").Should().Be("b");
        el.ClassList.Contains("a").Should().BeFalse();
        el.ClassList.Contains("b").Should().BeTrue();
        el.ClassList.Count.Should().Be(1);

        el.ClassList.Replace("b", "c").Should().BeTrue();
        el.GetAttribute("class").Should().Be("c");
        el.ClassList.Contains("b").Should().BeFalse();
        el.ClassList.Contains("c").Should().BeTrue();
    }

    [TestMethod]
    public void ClassList_tracks_direct_class_attribute_writes()
    {
        var doc = new Document();
        var el = doc.CreateElement("div");
        el.SetAttribute("class", "one two");

        el.ClassList.Contains("one").Should().BeTrue();
        el.ClassList.Contains("two").Should().BeTrue();

        // Rewrite the attribute behind the token list's back; the list must
        // reflect the new value, not a stale parse of the old one.
        el.SetAttribute("class", "three");
        el.ClassList.Contains("one").Should().BeFalse();
        el.ClassList.Contains("three").Should().BeTrue();
        el.ClassList.Count.Should().Be(1);
        el.ClassList[0].Should().Be("three");

        el.RemoveAttribute("class");
        el.ClassList.Count.Should().Be(0);
        el.ClassList.Contains("three").Should().BeFalse();
    }

    [TestMethod]
    public void ClassList_deduplicates_but_keeps_raw_attribute()
    {
        var doc = new Document();
        var el = doc.CreateElement("div");
        el.SetAttribute("class", "  a  a\tb ");

        el.ClassList.Count.Should().Be(2);
        el.ClassList[0].Should().Be("a");
        el.ClassList[1].Should().Be("b");
        el.ClassList.Contains("a").Should().BeTrue();
        // Reading through the token list must not normalize the attribute.
        el.GetAttribute("class").Should().Be("  a  a\tb ");

        el.ClassList.Add("c");
        el.GetAttribute("class").Should().Be("a b c");
    }

    // A parser or script that builds a long sibling list calls AppendChild once
    // per node. Each call must cost the same whatever the list length, so the
    // tests give a fixed time budget to a count that a per-insert sibling walk
    // misses by a wide margin.
    private const int ManySiblings = 50_000;
    private static readonly TimeSpan ManySiblingsBudget = TimeSpan.FromSeconds(3);

    [TestMethod]
    public void AppendChild_cost_does_not_grow_with_the_sibling_count()
    {
        var doc = new Document();
        var root = doc.CreateElement("div");
        doc.AppendChild(root);

        var appended = AppendWithinBudget(doc, root);

        appended.Should().Be(ManySiblings, "every append must finish inside the time budget");
    }

    [TestMethod]
    public void AppendChild_cost_does_not_grow_with_the_sibling_count_when_a_range_is_live()
    {
        var doc = new Document();
        var root = doc.CreateElement("div");
        doc.AppendChild(root);
        var range = new DomRange(doc);
        range.SelectNodeContents(root);

        var appended = AppendWithinBudget(doc, root);

        appended.Should().Be(ManySiblings, "every append must finish inside the time budget");
        GC.KeepAlive(range);
    }

    [TestMethod]
    public void Removing_the_last_child_does_not_grow_with_the_sibling_count()
    {
        var doc = new Document();
        var root = doc.CreateElement("div");
        doc.AppendChild(root);
        for (var i = 0; i < ManySiblings; i++)
        {
            root.AppendChild(doc.CreateElement("p"));
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var removed = 0;
        while (root.LastChild is { } last && clock.Elapsed < ManySiblingsBudget)
        {
            root.RemoveChild(last);
            removed++;
        }

        removed.Should().Be(ManySiblings, "every removal must finish inside the time budget");
    }

    private static int AppendWithinBudget(Document doc, Element parent)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var appended = 0;
        while (appended < ManySiblings && clock.Elapsed < ManySiblingsBudget)
        {
            parent.AppendChild(doc.CreateElement("p"));
            appended++;
        }

        return appended;
    }
}
