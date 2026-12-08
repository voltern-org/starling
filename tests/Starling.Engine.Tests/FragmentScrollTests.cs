// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Properties;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// HTML "scroll to the fragment" when a page opens at a URL with a fragment. Each test runs on a page without
/// script and on the same page with an inert script.
/// </summary>
[TestClass]
public sealed class FragmentScrollTests
{
    private const string Html = "https://html.spec.whatwg.org/multipage/";
    private const string Inert = "<script>;</script>";
    private const string Spacer = "<style>body{margin:0}:target{color:rgb(0, 128, 0)}</style><div style='height:3000px'></div>";

    private static async Task<(PageState State, IReadOnlyList<PageElement> Targets)> OpenAsync(
        PageSession session, RoutedHttpServer server, string body, string fragment, string path = "/page")
    {
        var page = server.Page(path, body);
        (await session.NavigateLoadedAsync(page + fragment)).IsOk.Should().BeTrue();
        var state = await session.AdvanceAsync();
        return (state, await session.QueryAsync(":target"));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "browsing-the-web.html#scroll-to-the-fragment-identifier", "7.4.6.4")]
    public async Task A_page_opened_at_a_fragment_scrolls_to_and_targets_its_element(string script)
    {
        using var server = RoutedHttpServer.Start();
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));

        var (state, targets) = await OpenAsync(session, server, Spacer + "<p id=part>part</p>" + script, "#part");

        state.ScrollY.Should().BeGreaterThanOrEqualTo(2900);
        targets.Should().ContainSingle().Which.Id.Should().Be("part");
        (await session.GetComputedStyleAsync("#part", PropertyId.Color)).Should().Be("rgb(0, 128, 0)");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "browsing-the-web.html#select-the-indicated-part", "7.4.6.4")]
    public async Task An_id_anywhere_wins_over_an_earlier_anchor_name(string script)
    {
        using var server = RoutedHttpServer.Start();
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));

        var (_, targets) = await OpenAsync(session, server, "<a id=anchor name=part>a</a>" + Spacer + "<p id=part>part</p>" + script, "#part");

        targets.Should().ContainSingle().Which.Id.Should().Be("part");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "browsing-the-web.html#select-the-indicated-part", "7.4.6.4")]
    public async Task An_anchor_name_is_found_when_no_id_matches(string script)
    {
        using var server = RoutedHttpServer.Start();
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));

        var (state, targets) = await OpenAsync(session, server, Spacer + "<a id=anchor name=part>a</a>" + script, "#part");

        state.ScrollY.Should().BeGreaterThan(0);
        targets.Should().ContainSingle().Which.Id.Should().Be("anchor");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "browsing-the-web.html#select-the-indicated-part", "7.4.6.4")]
    public async Task The_raw_fragment_is_tried_before_the_percent_decoded_one(string script)
    {
        using var server = RoutedHttpServer.Start();
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));

        var (_, raw) = await OpenAsync(session, server, "<p id=A>decoded</p><p id='%41'>raw</p>" + script, "#%41");
        var (_, decoded) = await OpenAsync(session, server, "<p id='é'>decoded</p>" + script, "#%C3%A9", "/other");

        raw.Should().ContainSingle().Which.Text.Should().Be("raw");
        decoded.Should().ContainSingle().Which.Text.Should().Be("decoded");
    }

    [TestMethod]
    [DataRow("#top")]
    [DataRow("#TOP")]
    [DataRow("#")]
    [DataRow("#missing")]
    [Spec("html", Html + "browsing-the-web.html#select-the-indicated-part", "7.4.6.4")]
    public async Task A_fragment_that_names_no_element_targets_nothing(string fragment)
    {
        using var server = RoutedHttpServer.Start();
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));

        var (state, targets) = await OpenAsync(session, server, Spacer + "<p id=part>part</p>", fragment);

        state.ScrollY.Should().Be(0);
        targets.Should().BeEmpty();
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "browsing-the-web.html#select-the-indicated-part", "7.4.6.4")]
    public async Task An_element_named_top_is_the_target_of_top(string script)
    {
        using var server = RoutedHttpServer.Start();
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));

        var (state, targets) = await OpenAsync(session, server, Spacer + "<p id=top>top</p>" + script, "#top");

        state.ScrollY.Should().BeGreaterThan(0);
        targets.Should().ContainSingle().Which.Id.Should().Be("top");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "browsing-the-web.html#scroll-to-the-fragment-identifier", "7.4.6.4")]
    public async Task A_fragment_link_click_moves_the_target(string script)
    {
        using var server = RoutedHttpServer.Start();
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        var page = server.Page("/page", "<a id=link href='#two'>go</a>" + Spacer + "<p id=one>one</p><p id=two>two</p>" + script);
        (await session.NavigateLoadedAsync(page + "#one")).IsOk.Should().BeTrue();

        (await session.ClickAsync("#link")).IsOk.Should().BeTrue();
        var state = await session.AdvanceAsync();

        state.Url.Should().Be(page + "#two");
        (await session.QueryAsync(":target")).Should().ContainSingle().Which.Id.Should().Be("two");
        (await session.GetComputedStyleAsync("#one", PropertyId.Color)).Should().Be("rgb(0, 0, 0)");
        (await session.GetComputedStyleAsync("#two", PropertyId.Color)).Should().Be("rgb(0, 128, 0)");
    }

    [SpecFact]
    [Spec("html", Html + "browsing-the-web.html#scroll-to-the-fragment-identifier", "7.4.6.4")]
    public async Task Script_that_sets_location_hash_moves_the_target_and_clears_it_on_no_match()
    {
        using var server = RoutedHttpServer.Start();
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        var page = server.Page("/page", Spacer + "<p id=one>one</p><p id=two>two</p><title></title><script>;</script>");
        (await session.NavigateLoadedAsync(page + "#one")).IsOk.Should().BeTrue();

        await session.NavigateLoadedAsync("javascript:void(location.hash = 'two', document.title = document.querySelector(':target').id)");
        await session.AdvanceAsync();
        var moved = await session.QueryAsync(":target");
        await session.NavigateLoadedAsync("javascript:void(location.hash = 'none', document.title += ' ' + document.querySelectorAll(':target').length)");
        var state = await session.AdvanceAsync();

        moved.Should().ContainSingle().Which.Id.Should().Be("two");
        state.Title.Should().Be("two 0");
        (await session.GetComputedStyleAsync("#two", PropertyId.Color)).Should().Be("rgb(0, 0, 0)");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "browsing-the-web.html#scroll-to-the-fragment-identifier", "7.4.6.4")]
    public async Task The_target_follows_fragment_navigations_and_traversals(string script)
    {
        using var server = RoutedHttpServer.Start();
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        var page = server.Page("/page", Spacer + "<p id=one>one</p><p id=two>two</p>" + script);
        (await session.NavigateLoadedAsync(page + "#one")).IsOk.Should().BeTrue();

        (await session.NavigateLoadedAsync(page + "#two")).IsOk.Should().BeTrue();
        await session.AdvanceAsync();
        var afterNavigate = await session.QueryAsync(":target");
        (await session.BackLoadedAsync()).IsOk.Should().BeTrue();
        await session.AdvanceAsync();
        var afterBack = await session.QueryAsync(":target");

        afterNavigate.Should().ContainSingle().Which.Id.Should().Be("two");
        afterBack.Should().ContainSingle().Which.Id.Should().Be("one");
        (await session.GetComputedStyleAsync("#one", PropertyId.Color)).Should().Be("rgb(0, 128, 0)");
    }
}
