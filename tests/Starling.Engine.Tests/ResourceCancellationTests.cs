// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A page that goes away stops the fetches it started.</summary>
[TestClass]
public sealed class ResourceCancellationTests
{
    private const string Unload = "https://html.spec.whatwg.org/multipage/document-lifecycle.html#unloading-documents";

    // Each script starts one held fetch when the page is clicked.
    private static readonly Dictionary<string, (string Path, string Script)> Kinds = new()
    {
        ["image"] = ("/held.svg", "var i = new Image(); i.src = '/held.svg';"),
        ["stylesheet"] = ("/held.css", "var l = document.createElement('link'); l.rel = 'stylesheet'; l.href = '/held.css'; document.head.appendChild(l);"),
        ["font"] = ("/held.woff2", "new FontFace('Held', 'url(/held.woff2)').load().catch(function () {});"),
        ["import"] = ("/held-import.css", "var s = document.createElement('style'); s.textContent = '@import url(/held-import.css);'; document.head.appendChild(s);"),
    };

    private static async Task<(ImageRouteServer Server, PageSession Session, string Path)> StartHeldFetchAsync(string kind)
    {
        var (path, script) = Kinds[kind];
        var server = await ImageRouteServer.StartAsync();
        server.Hold(path);
        server.Page("/page", $"<p id=out>page</p><script>document.addEventListener('click', function () {{ {script} }});</script>");
        server.Page("/next", "<p id=out>next</p>");
        var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        await session.ClickAsync("#out");
        await session.AdvanceAsync();
        await server.Requested(path).WaitAsync(TimeSpan.FromSeconds(10));
        return (server, session, path);
    }

    [SpecFact]
    [Spec("html", Unload, "7.5")]
    [DataRow("image")]
    [DataRow("stylesheet")]
    [DataRow("font")]
    [DataRow("import")]
    public async Task Navigating_away_aborts_a_fetch_in_flight(string kind)
    {
        var (server, session, path) = await StartHeldFetchAsync(kind);
        using (server)
        {
            await using (session)
            {
                (await session.NavigateLoadedAsync(server.Origin + "/next")).IsOk.Should().BeTrue();

                await server.Aborted(path).WaitAsync(TimeSpan.FromSeconds(10));
                (await session.QueryAsync("#out")).Single().Text.Should().Be("next");
            }
        }
    }

    [SpecFact]
    [Spec("html", Unload, "7.5")]
    [DataRow("image")]
    [DataRow("stylesheet")]
    [DataRow("font")]
    [DataRow("import")]
    public async Task Disposing_the_session_aborts_a_fetch_in_flight(string kind)
    {
        var (server, session, path) = await StartHeldFetchAsync(kind);
        using (server)
        {
            await session.DisposeAsync();

            await server.Aborted(path).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [SpecFact]
    [Spec("cssom", "https://drafts.csswg.org/cssom/#remove-a-css-style-sheet", "6.1")]
    public async Task Removing_a_style_element_aborts_its_import_fetch()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Hold("/held-import.css");
        server.Page("/page", "<p id=out>page</p><script>var s; document.addEventListener('click', function () {"
            + " if (s) { s.remove(); return; }"
            + " s = document.createElement('style'); s.textContent = '@import url(/held-import.css);'; document.head.appendChild(s); });</script>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        await session.ClickAsync("#out");
        await session.AdvanceAsync();
        await server.Requested("/held-import.css").WaitAsync(TimeSpan.FromSeconds(10));

        await session.ClickAsync("#out");
        await session.AdvanceAsync();

        await server.Aborted("/held-import.css").WaitAsync(TimeSpan.FromSeconds(10));
        await session.WaitForResourceFetchesAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [SpecFact]
    [Spec("html", Unload, "7.5")]
    [DataRow("image")]
    [DataRow("stylesheet")]
    [DataRow("import")]
    public async Task Waiting_for_a_held_fetch_ends_when_the_token_is_cancelled(string kind)
    {
        var (server, session, path) = await StartHeldFetchAsync(kind);
        using (server)
        {
            await using (session)
            {
                using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                var wait = session.WaitForResourceFetchesAsync(cancel.Token);

                (await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(wait);
                await wait.Invoking(static w => w).Should().ThrowAsync<OperationCanceledException>();

                server.Release(path);
                await session.WaitForResourceFetchesAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics.html#fetching-and-processing-a-resource-from-a-link-element", "4.6.7")]
    [DataRow("/held.css", "l.remove();")]
    [DataRow("/held.css", "l.href = '/other.css';")]
    [DataRow("/held-import.css", "l.remove();")]
    [DataRow("/held-import.css", "l.href = '/other.css';")]
    public async Task Removing_or_repointing_a_link_aborts_its_sheet_fetches(string held, string change)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Hold(held);
        server.Raw("/importer.css", () => ImageRouteServer.Response(200, "text/css", "@import 'held-import.css';"u8.ToArray()));
        var href = held == "/held.css" ? "/held.css" : "/importer.css";
        server.Page("/page", "<p id=out>page</p><script>var l; document.addEventListener('click', function () {"
            + $" if (l) {{ {change} return; }}"
            + $" l = document.createElement('link'); l.rel = 'stylesheet'; l.href = '{href}'; document.head.appendChild(l); }});</script>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        await session.ClickAsync("#out");
        await session.AdvanceAsync();
        await server.Requested(held).WaitAsync(TimeSpan.FromSeconds(10));

        await session.ClickAsync("#out");
        await session.AdvanceAsync();

        await server.Aborted(held).WaitAsync(TimeSpan.FromSeconds(10));
    }
}
