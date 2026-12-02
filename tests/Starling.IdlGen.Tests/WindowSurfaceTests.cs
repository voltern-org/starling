// SPDX-License-Identifier: Apache-2.0

using AwesomeAssertions;
using Starling.IdlGen.Parsing;
using Starling.IdlGen.Surface;

namespace Starling.IdlGen.Tests;

[TestClass]
public class WindowSurfaceTests
{
    private static IReadOnlyList<SurfaceObject> Build(params string[] sources) =>
        WindowSurface.Build(sources.Select(IdlParser.Parse));

    private static string[] Members(SurfaceObject o) =>
        o.Members.Select(m => $"{m.Name}:{m.Placement}").ToArray();

    [TestMethod]
    public void Lists_only_objects_exposed_on_window()
    {
        var surface = Build(
            "[Exposed=Window] interface A {};" +
            "[Exposed=(Worker,Window)] interface B {};" +
            "[Exposed=*] interface C {};" +
            "[Exposed=Worker] interface D {};" +
            "interface E {};" +
            "interface mixin F { attribute long x; };" +
            "callback interface G { undefined handle(); };" +
            "[Exposed=Window] namespace N {};" +
            "[Exposed=Worker] namespace O {};");

        surface.Select(o => o.Name).Should().Equal("A", "B", "C", "N");
        surface.Single(o => o.Name == "N").IsNamespace.Should().BeTrue();
    }

    [TestMethod]
    public void Places_each_member_kind()
    {
        var a = Build(
            "[Exposed=Window] interface A {" +
            " constructor();" +
            " const unsigned short KIND = 1;" +
            " attribute long size;" +
            " static attribute long count;" +
            " undefined run();" +
            " undefined run(long times);" +
            " static A create();" +
            " [LegacyUnforgeable] readonly attribute boolean isTrusted;" +
            " getter DOMString (unsigned long index);" +
            " iterable<DOMString>;" +
            "};").Single();

        Members(a).Should().Equal(
            "KIND:InterfaceObject", "size:Prototype", "count:InterfaceObject", "run:Prototype",
            "create:InterfaceObject", "isTrusted:Instance");
    }

    [TestMethod]
    public void Global_interface_members_are_on_the_instance()
    {
        var window = Build("[Global=Window, Exposed=Window] interface Window { attribute DOMString name; const short K = 0; };").Single();

        Members(window).Should().Equal("name:Instance", "K:InterfaceObject");
    }

    [TestMethod]
    public void Partials_and_mixins_add_members_from_other_documents()
    {
        var a = Build(
            "[Exposed=Window] interface A { attribute long own; };",
            "partial interface A { attribute long fromPartial; };" +
            "[Exposed=Worker] partial interface A { attribute long workerOnly; };" +
            "partial interface A { [Exposed=Worker] attribute long workerMember; attribute long windowMember; };",
            "interface mixin M { attribute long fromMixin; }; A includes M;" +
            "[Exposed=Worker] partial interface mixin M { attribute long workerMixin; };" +
            "A includes Missing;").Single();

        Members(a).Should().Equal("own:Prototype", "fromPartial:Prototype", "windowMember:Prototype", "fromMixin:Prototype");
    }

    [TestMethod]
    public void Partial_without_a_main_definition_is_not_listed()
    {
        Build("[Exposed=Window] partial interface A { attribute long x; };").Should().BeEmpty();
    }

    [TestMethod]
    public void Namespace_members_are_on_the_namespace_object()
    {
        var css = Build(
            "[Exposed=Window] namespace CSS { boolean supports(CSSOMString property, CSSOMString value); };",
            "partial namespace CSS { undefined registerProperty(PropertyDefinition definition); };").Single();

        Members(css).Should().Equal("supports:InterfaceObject", "registerProperty:InterfaceObject");
    }
}
