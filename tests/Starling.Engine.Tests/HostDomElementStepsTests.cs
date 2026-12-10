// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Bindings;
using Starling.Css.Properties;
using Starling.Dom;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// An element's insertion and attribute change steps run when the host changes the DOM, as when script or the parser
/// does. Each test runs on a page without script, which has no realm yet, and on one with an inert script.
/// </summary>
[TestClass]
public sealed class HostDomElementStepsTests
{
    private const string Html = "https://html.spec.whatwg.org/multipage/";
    private const string Inert = "<script>;</script>";

    private static async Task<(PageSession Session, Document Document)> OpenAsync(ImageRouteServer server, string body, string script, ManualPageClock? clock = null)
    {
        server.Page("/page", "<!doctype html><title>start</title>" + body + script);
        var options = new RenderOptions(new ViewportSize(300, 200), 16);
        var session = clock is null ? new PageSession(options) : new PageSession(clock, options);
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        return (session, (await session.PageAsync()).Document);
    }

    private static async Task SettleAsync(PageSession session)
    {
        for (var i = 0; i < 3; i++)
        {
            await session.AdvanceAsync();
            await session.WaitForResourceFetchesAsync();
        }

        await session.AdvanceAsync();
    }

    private static void Css(ImageRouteServer server, string path, string css) =>
        server.Raw(path, () => ImageRouteServer.Response(200, "text/css", System.Text.Encoding.UTF8.GetBytes(css)));

    private static string? FrameText(Element frame) => IFrameBinding.TryGetContext(frame)?.Document.Body?.TextContent;

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "iframe-embed-object.html#process-the-iframe-attributes", "4.8.5")]
    public async Task A_frame_the_host_inserts_with_a_src_loads_it(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/inner", "<p>inner</p>");
        var (session, document) = await OpenAsync(server, "", script);
        await using var _ = session;

        var frame = document.CreateElement("iframe");
        frame.SetAttribute("src", "/inner");
        document.Body!.AppendChild(frame);
        await SettleAsync(session);

        FrameText(frame).Should().Be("inner");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "iframe-embed-object.html#the-iframe-element", "4.8.5")]
    public async Task A_frame_whose_src_the_host_sets_loads_it(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/inner", "<p>inner</p>");
        server.Page("/next", "<p>next</p>");
        var (session, document) = await OpenAsync(server, "<iframe src=/inner></iframe>", script);
        await using var _ = session;
        var frame = document.GetElementsByTagName("iframe")[0];
        await SettleAsync(session);

        frame.SetAttribute("src", "/next");
        await SettleAsync(session);

        FrameText(frame).Should().Be("next");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "iframe-embed-object.html#the-iframe-element", "4.8.5")]
    public async Task A_frame_the_host_creates_does_not_load_until_it_is_inserted(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/inner", "<p>inner</p>");
        var (session, document) = await OpenAsync(server, "", script);
        await using var _ = session;

        var frame = document.CreateElement("iframe");
        frame.SetAttribute("src", "/inner");
        await SettleAsync(session);

        server.Hits("/inner").Should().Be(0);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "scripting.html#prepare-the-script-element", "4.12.1.1")]
    public async Task A_script_the_host_gives_a_src_after_inserting_it_runs(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/run.js", () => ImageRouteServer.Response(200, "text/javascript", "document.title = 'ran';"u8.ToArray()));
        var (session, document) = await OpenAsync(server, "", script);
        await using var _ = session;

        var inserted = document.CreateElement("script");
        document.Body!.AppendChild(inserted);
        inserted.SetAttribute("src", "/run.js");
        await SettleAsync(session);

        (await session.GetStateAsync()).Title.Should().Be("ran");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "scripting.html#prepare-the-script-element", "4.12.1.1")]
    public async Task An_external_script_the_host_inserts_runs(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/run.js", () => ImageRouteServer.Response(200, "text/javascript", "document.title = 'ran';"u8.ToArray()));
        var (session, document) = await OpenAsync(server, "", script);
        await using var _ = session;

        var inserted = document.CreateElement("script");
        inserted.SetAttribute("src", "/run.js");
        document.Body!.AppendChild(inserted);
        await SettleAsync(session);

        (await session.GetStateAsync()).Title.Should().Be("ran");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "images.html#updating-the-image-data", "4.8.4.3.5")]
    public async Task An_image_the_host_inserts_or_changes_fetches_its_source(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/a.svg", 10, 10, "red");
        server.Svg("/b.svg", 10, 10, "blue");
        server.Svg("/c.svg", 10, 10, "green");
        var (session, document) = await OpenAsync(server, "", script);
        await using var _ = session;

        var image = document.CreateElement("img");
        image.SetAttribute("src", "/a.svg");
        document.Body!.AppendChild(image);
        await SettleAsync(session);
        image.SetAttribute("srcset", "/b.svg 1x");
        await SettleAsync(session);
        image.SetAttribute("srcset", "/c.svg 100w");
        image.SetAttribute("sizes", "10px");
        await SettleAsync(session);

        server.Hits("/a.svg").Should().Be(1);
        server.Hits("/b.svg").Should().Be(1);
        server.Hits("/c.svg").Should().Be(1);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "embedded-content.html#the-source-element", "4.8.2")]
    public async Task A_source_the_host_inserts_into_a_picture_selects_again(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/a.svg", 10, 10, "red");
        server.Svg("/b.svg", 10, 10, "blue");
        var (session, document) = await OpenAsync(server, "<picture><img src=/a.svg></picture>", script);
        await using var _ = session;
        await SettleAsync(session);

        var source = document.CreateElement("source");
        source.SetAttribute("srcset", "/b.svg");
        var picture = document.GetElementsByTagName("picture")[0];
        picture.InsertBefore(source, picture.FirstChild);
        await SettleAsync(session);

        server.Hits("/b.svg").Should().Be(1);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "semantics.html#link-type-stylesheet", "4.6.7.18")]
    public async Task A_stylesheet_link_the_host_inserts_or_changes_applies(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        Css(server, "/green.css", "p { color: rgb(0, 128, 0) }");
        Css(server, "/blue.css", "p { color: rgb(0, 0, 255) }");
        var (session, document) = await OpenAsync(server, "<p>text</p>", script);
        await using var _ = session;

        var link = document.CreateElement("link");
        link.SetAttribute("rel", "stylesheet");
        link.SetAttribute("href", "/green.css");
        document.Head!.AppendChild(link);
        await SettleAsync(session);
        var first = await session.GetComputedStyleAsync("p", PropertyId.Color);
        link.SetAttribute("href", "/blue.css");
        await SettleAsync(session);

        first.Should().Be("rgb(0, 128, 0)");
        (await session.GetComputedStyleAsync("p", PropertyId.Color)).Should().Be("rgb(0, 0, 255)");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "links.html#link-type-preload", "4.6.7.15")]
    public async Task A_preload_link_the_host_inserts_fetches_its_resource(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/a.svg", 10, 10, "red");
        server.Raw("/m.js", () => ImageRouteServer.Response(200, "text/javascript", "export {};"u8.ToArray()));
        var (session, document) = await OpenAsync(server, "", script);
        await using var _ = session;

        var preload = document.CreateElement("link");
        preload.SetAttribute("rel", "preload");
        preload.SetAttribute("as", "image");
        preload.SetAttribute("href", "/a.svg");
        document.Head!.AppendChild(preload);
        var module = document.CreateElement("link");
        module.SetAttribute("rel", "modulepreload");
        module.SetAttribute("href", "/m.js");
        document.Head!.AppendChild(module);
        await SettleAsync(session);

        server.Hits("/a.svg").Should().Be(1);
        server.Hits("/m.js").Should().Be(1);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "semantics.html#update-a-style-block", "4.2.6")]
    public async Task A_style_element_the_host_inserts_or_changes_applies(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        var (session, document) = await OpenAsync(server, "<p>text</p>", script);
        await using var _ = session;

        var style = document.CreateElement("style");
        style.TextContent = "p { color: rgb(0, 128, 0) }";
        document.Head!.AppendChild(style);
        var first = await session.GetComputedStyleAsync("p", PropertyId.Color);
        style.TextContent = "p { color: rgb(0, 0, 255) }";

        first.Should().Be("rgb(0, 128, 0)");
        (await session.GetComputedStyleAsync("p", PropertyId.Color)).Should().Be("rgb(0, 0, 255)");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "input.html#the-type-attribute", "4.10.5.1")]
    public async Task An_input_whose_type_the_host_changes_behaves_as_the_new_type(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        var (session, document) = await OpenAsync(server, "<input id=box style='width: 20px; height: 20px'>", script);
        await using var _ = session;

        document.GetElementById("box")!.SetAttribute("type", "checkbox");
        (await session.ClickAsync("#box")).IsOk.Should().BeTrue();

        HtmlFormControls.Checked(document.GetElementById("box")!).Should().BeTrue();
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "form-control-infrastructure.html#reset-the-form-owner", "4.10.17.3")]
    public async Task A_control_the_host_inserts_with_a_form_attribute_joins_that_form(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        var (session, document) = await OpenAsync(server, "<form id=f action=/sent></form>", script);
        await using var _ = session;

        var input = document.CreateElement("input");
        input.SetAttribute("name", "q");
        input.SetAttribute("value", "joined");
        input.SetAttribute("form", "f");
        document.Body!.AppendChild(input);
        await session.NavigateLoadedAsync("javascript:void(document.title = document.forms.f.elements.length + ' ' + document.querySelector('input').form.id)");
        var state = await session.AdvanceAsync();

        state.Title.Should().Be("1 f");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "semantics.html#the-base-element", "4.2.3")]
    public async Task A_base_the_host_inserts_resolves_the_links_that_follow(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/dir/next", "<title>next</title>");
        var (session, document) = await OpenAsync(server, "<a id=link href=next style='display: block; width: 50px; height: 20px'>next</a>", script);
        await using var _ = session;

        var baseElement = document.CreateElement("base");
        baseElement.SetAttribute("href", "/dir/");
        document.Head!.AppendChild(baseElement);
        var state = (await session.ClickAsync("#link")).Value;

        state.Url.Should().Be(server.Origin + "/dir/next");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "semantics.html#attr-meta-http-equiv-refresh", "4.2.5.3")]
    public async Task A_refresh_meta_the_host_inserts_navigates(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/next", "<title>next</title>");
        var clock = new ManualPageClock();
        var (session, document) = await OpenAsync(server, "", script, clock);
        await using var _ = session;

        var meta = document.CreateElement("meta");
        meta.SetAttribute("http-equiv", "refresh");
        meta.SetAttribute("content", "0; url=/next");
        document.Head!.AppendChild(meta);
        await session.AdvanceAsync(clock, 100);
        await SettleAsync(session);

        (await session.GetStateAsync()).Url.Should().Be(server.Origin + "/next");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "interactive-elements.html#the-dialog-element", "4.11.4")]
    public async Task A_dialog_the_host_opens_renders(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        var (session, document) = await OpenAsync(server, "<dialog id=d>hi</dialog>", script);
        await using var _ = session;
        var before = await session.GetComputedStyleAsync("#d", PropertyId.Display);

        document.GetElementById("d")!.SetAttribute("open", "");

        before.Should().Be("none");
        (await session.GetComputedStyleAsync("#d", PropertyId.Display)).Should().Be("block");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "popover.html#the-popover-attribute", "6.12")]
    public async Task An_element_the_host_makes_a_popover_hides_until_shown(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        var (session, document) = await OpenAsync(server, "<div id=p>hi</div>", script);
        await using var _ = session;

        document.GetElementById("p")!.SetAttribute("popover", "");

        (await session.GetComputedStyleAsync("#p", PropertyId.Display)).Should().Be("none");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "interactive-elements.html#the-details-element", "4.11.1")]
    public async Task A_details_the_host_opens_shows_its_content_and_fires_toggle(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        var (session, document) = await OpenAsync(server,
            "<details id=d ontoggle=\"document.title = 'toggle ' + this.open\"><summary>s</summary><p id=body>body</p></details>", script);
        await using var _ = session;

        document.GetElementById("d")!.SetAttribute("open", "");
        await session.AdvanceAsync();
        await session.NavigateLoadedAsync("javascript:void(document.title += ' ' + (document.getElementById('body').offsetHeight > 0))");
        var state = await session.AdvanceAsync();

        state.Title.Should().Be("toggle true true");
    }
}
