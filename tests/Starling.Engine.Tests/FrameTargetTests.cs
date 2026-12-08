// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Links and forms that name the navigable they load into, and script that
/// navigates a frame still on its initial document. The parent page reports what it saw
/// as its title.</summary>
[TestClass]
public sealed class FrameTargetTests
{
    private const string ChoosingANavigable = "https://html.spec.whatwg.org/multipage/document-sequences.html#the-rules-for-choosing-a-navigable";
    private const string AllowedBySandboxing = "https://html.spec.whatwg.org/multipage/browsing-the-web.html#allowed-by-sandboxing-to-navigate";

    private const string Messages = """
        <script>
        var seen = [];
        function note(m) { seen.push(String(m)); seen.sort(); document.title = seen.join(' '); }
        addEventListener('message', function (e) { note(e.data); });
        </script>
        """;

    private const string Reports = "<script>parent.postMessage(name + ':' + location.pathname, '*');</script>";

    private static PageSession NewSession() => new(new RenderOptions(new ViewportSize(200, 200), 16));

    private static async Task<PageState> SettleAsync(PageSession session)
    {
        for (var i = 0; i < 4; i++)
        {
            await session.WaitForResourceFetchesAsync();
            await session.AdvanceAsync();
        }

        return await session.GetStateAsync();
    }

    [SpecFact]
    [Spec("html", ChoosingANavigable, "7.3.1.7")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#form-submission-algorithm", "4.10.21.3")]
    public async Task Links_and_forms_load_into_the_frame_they_name_by_base_target_target_or_formtarget()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/linked.html", Reports);
        origins.OnA("/posted.html", Reports);
        var parent = origins.OnA("/parent.html", Messages + """
            <title>parent</title>
            <base target="f">
            <iframe name="f"></iframe><iframe name="g"></iframe>
            <a id="a" href="/linked.html">linked</a>
            <form method="post" action="/posted.html"><input name="q" value="v"><button id="b" formtarget="g">post</button></form>
            <script>
            addEventListener('load', function () {
              document.getElementById('a').click();
              document.getElementById('b').click();
            });
            </script>
            """);
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);
        var state = await SettleAsync(session);

        (state.Url, state.Title).Should().Be((parent, "f:/linked.html g:/posted.html"));
        origins.Methods["/posted.html"].Should().Be("POST");
    }

    [SpecFact]
    [Spec("html", ChoosingANavigable, "7.3.1.7")]
    public async Task A_parent_target_in_a_nested_frame_navigates_the_frame_that_contains_it()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/inner.html", """<a id="up" target="_parent" href="/replaced.html">up</a><script>document.getElementById('up').click();</script>""");
        origins.OnA("/middle.html", """<iframe src="/inner.html"></iframe>""");
        origins.OnA("/replaced.html", Reports);
        var parent = origins.OnA("/parent.html", Messages + """<title>parent</title><iframe name="m" src="/middle.html"></iframe>""");
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);
        var state = await SettleAsync(session);

        (state.Url, state.Title).Should().Be((parent, "m:/replaced.html"));
    }

    [SpecFact]
    [Spec("html", ChoosingANavigable, "7.3.1.7")]
    [Spec("html", AllowedBySandboxing, "7.4.2.2")]
    [DataRow("", true)]
    [DataRow("sandbox=\"allow-scripts allow-top-navigation\"", true)]
    [DataRow("sandbox=\"allow-scripts\"", false)]
    [DataRow("sandbox=\"allow-scripts allow-top-navigation-by-user-activation\"", false)]
    public async Task A_top_target_in_a_frame_navigates_the_page_unless_the_frame_sandbox_forbids_it(string sandbox, bool navigates)
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/inner.html", """<a id="top" target="_top" href="/landed.html">top</a><script>document.getElementById('top').click();</script>""");
        var landed = origins.OnA("/landed.html", "<title>landed</title>");
        var parent = origins.OnA("/parent.html", $"""<title>parent</title><iframe {sandbox} src="/inner.html"></iframe>""");
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);
        var state = await SettleAsync(session);

        state.Url.Should().Be(navigates ? landed : parent);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#create-navigation-params-by-fetching", "7.4.5")]
    public async Task A_cross_origin_frame_navigating_itself_sends_its_own_origin_and_referrer()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnB("/self.html", "<script>location.href = '/moved.html';</script>");
        origins.OnB("/form.html", "<form method=post action=/posted.html><input name=q value=v></form><script>document.forms[0].submit();</script>");
        origins.OnB("/moved.html", "<p>moved</p>");
        origins.OnB("/posted.html", "<p>posted</p>");
        var parent = origins.OnA("/parent.html", $"""
            <title>parent</title>
            <iframe src="{origins.B}/self.html"></iframe><iframe src="{origins.B}/form.html"></iframe>
            """);
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);
        await SettleAsync(session);

        (origins.RefererHeaders["/moved.html"], origins.SecFetchSiteHeaders["/moved.html"])
            .Should().Be(($"{origins.B}/self.html", "same-origin"));
        (origins.Methods["/posted.html"], origins.OriginHeaders["/posted.html"], origins.RefererHeaders["/posted.html"], origins.SecFetchSiteHeaders["/posted.html"])
            .Should().Be(("POST", origins.B, $"{origins.B}/form.html", "same-origin"));
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-sequences.html#nav-target", "7.3.1")]
    public async Task A_frame_window_name_follows_its_name_attribute_and_keeps_what_script_set_across_navigations()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/first.html", "<script>parent.postMessage('first:' + name, '*'); name = 'kept';</script>");
        origins.OnA("/second.html", "<script>parent.postMessage('second:' + name, '*');</script>");
        var parent = origins.OnA("/parent.html", Messages + """
            <title>parent</title>
            <iframe name="a"></iframe>
            <script>
            var f = document.querySelector('iframe');
            f.name = 'b';
            note('renamed:' + f.contentWindow.name);
            var loads = 0;
            f.onload = function () { if (++loads == 1) { f.contentWindow.location = '/second.html'; } };
            f.contentWindow.location = '/first.html';
            </script>
            """);
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);
        var state = await SettleAsync(session);

        state.Title.Should().Be("first:b renamed:b second:kept");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/iframe-embed-object.html#process-the-iframe-attributes", "4.8.5")]
    public async Task A_src_change_to_about_blank_replaces_the_initial_document()
    {
        using var origins = await FrameOrigins.StartAsync();
        var parent = origins.OnA("/parent.html", Messages + """
            <title>parent</title>
            <iframe></iframe>
            <script>
            var f = document.querySelector('iframe');
            var initial = f.contentDocument;
            f.onload = function () { note('load:' + (f.contentDocument === initial)); };
            f.src = 'about:blank';
            </script>
            """);
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);
        var state = await SettleAsync(session);

        state.Title.Should().Be("load:false");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#navigate", "7.4.2.2")]
    public async Task A_frame_fires_navigate_only_for_a_navigation_its_own_origin_starts()
    {
        using var origins = await FrameOrigins.StartAsync();
        const string Watch = """
            <script>
            navigation.addEventListener('navigate', function () { parent.postMessage(location.host == parent.location.host ? 'same:navigate' : 'cross:navigate', '*'); });
            </script>
            """;
        origins.OnA("/watch.html", Watch.Replace("location.host == parent.location.host", "true", StringComparison.Ordinal));
        origins.OnB("/watch.html", Watch.Replace("location.host == parent.location.host", "false", StringComparison.Ordinal));
        origins.OnA("/next.html", "<script>parent.postMessage('same:next', '*');</script>");
        origins.OnB("/next.html", "<script>parent.postMessage('cross:next', '*');</script>");
        var parent = origins.OnA("/parent.html", Messages + $$"""
            <title>parent</title>
            <iframe src="/watch.html"></iframe><iframe src="{{origins.B}}/watch.html"></iframe>
            <script>
            addEventListener('load', function () {
              frames[0].location.href = '/next.html';
              frames[1].location.href = '{{origins.B}}/next.html';
            });
            </script>
            """);
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);
        var state = await SettleAsync(session);

        state.Title.Should().Be("cross:next same:navigate same:next");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#navigate", "7.4.2.2")]
    public async Task Script_navigating_a_frame_on_its_initial_document_to_about_blank_replaces_the_document_and_fires_load()
    {
        using var origins = await FrameOrigins.StartAsync();
        var parent = origins.OnA("/parent.html", Messages + """
            <title>parent</title>
            <iframe></iframe>
            <script>
            var f = document.querySelector('iframe');
            var initial = f.contentDocument;
            initial.body.textContent = 'initial';
            f.onload = function () { note('load:' + (f.contentDocument === initial) + ':' + f.contentDocument.body.textContent); };
            f.contentWindow.location = 'about:blank';
            </script>
            """);
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);
        var state = await SettleAsync(session);

        state.Title.Should().Be("load:false:");
    }
}
