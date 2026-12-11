// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Bindings.Backend;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Js.Parse;
using Starling.Net;
using Starling.Url;

namespace Starling.Bindings.Tests;

/// <summary>Which windows find the syntax trees that another window parsed. A
/// window can time a parse, so trees cross no site boundary.</summary>
[TestClass]
public sealed class ScriptCachePartitionsTests
{
    private static readonly string Source = "/* " + new string('p', 3000) + " */ var shared = 1;";

    private readonly ParsedSourceCache _cache = new(1 << 22);

    private Js.Ast.Program Parse(WindowState window) => ScriptCachePartitions.For(_cache, window).ParseScript(Source);

    private static WindowState Frame(WindowState container, string url)
    {
        var document = new Document();
        var frame = new FrameContext(document.CreateElement("iframe"), SandboxingFlagSet.None);
        frame.Replace(new Document(), url, SandboxingFlagSet.None, opaqueOrigin: null);
        return container.ForFrame(frame, _ => { });
    }

    private void RunInSession(StarlingScriptEngineFactory factory, string url)
    {
        using var http = new StarlingHttpClient();
        using var session = factory.CreateSession(new ScriptSessionOptions(
            Document: new Document(),
            BaseUrl: UrlParser.Parse(url).Value,
            Fetcher: static (_, _, _, _, _, _, _) => Task.FromResult<ScriptSource?>(null),
            Http: http,
            LayoutHost: null,
            LoggerFactory: NullLoggerFactory.Instance)
        {
            WindowState = WindowState.Create(url),
            Clock = LoopClock.Stepped,
            DevicePixelRatio = 1,
            CanvasHost = null,
            WorkQueued = null,
        });
        session.RunClassicScript(Source, "page.js");
    }

    [TestMethod]
    public void Sessions_of_a_factory_reuse_trees_only_within_a_site()
    {
        var factory = new StarlingScriptEngineFactory(_cache);
        RunInSession(factory, "https://a.test/one");
        var oneTree = _cache.HeldBytes;

        RunInSession(factory, "https://www.a.test/two");
        _cache.HeldBytes.Should().Be(oneTree, "a same-site session finds the tree");

        RunInSession(factory, "https://b.test/");
        _cache.HeldBytes.Should().BeGreaterThan(oneTree, "another site parses for itself");
    }

    [TestMethod]
    public void A_script_prepared_for_a_window_is_found_by_sessions_of_its_site_only()
    {
        var factory = new StarlingScriptEngineFactory(_cache);
        var prepared = (StarlingPreparedClassicScript)factory.ForWindow(WindowState.Create("https://a.test/"))
            .PrepareClassicScript(Source, "page.js", CancellationToken.None);
        prepared.Compile.Take();
        var oneTree = _cache.HeldBytes;

        RunInSession(factory, "https://a.test/");
        _cache.HeldBytes.Should().Be(oneTree);

        RunInSession(factory, "https://b.test/");
        _cache.HeldBytes.Should().BeGreaterThan(oneTree);
    }

    [TestMethod]
    public void Windows_of_one_site_share_trees_and_windows_of_other_sites_do_not()
    {
        var first = Parse(WindowState.Create("https://www.example.co.uk/a"));

        Parse(WindowState.Create("https://app.example.co.uk:8443/b")).Should().BeSameAs(first, "same-site origins share one site");
        Parse(WindowState.Create("https://other.co.uk/")).Should().NotBeSameAs(first);
        Parse(WindowState.Create("http://www.example.co.uk/a")).Should().NotBeSameAs(first, "a site keeps its scheme");
        Parse(WindowState.Create("https://www.example.co.uk./a")).Should().NotBeSameAs(first, "a site keeps a trailing dot");
    }

    [TestMethod]
    public void A_framed_site_does_not_share_trees_with_the_same_site_at_top_level()
    {
        var topLevel = Parse(WindowState.Create("https://tracker.test/"));
        var embedder = WindowState.Create("https://news.test/");

        var framed = Parse(Frame(embedder, "https://tracker.test/widget"));

        framed.Should().NotBeSameAs(topLevel);
        Parse(Frame(embedder, "https://tracker.test/other")).Should().BeSameAs(framed);
        Parse(Frame(WindowState.Create("https://shop.test/"), "https://tracker.test/widget")).Should().NotBeSameAs(framed);
    }

    [TestMethod]
    public void Files_of_one_host_share_trees()
    {
        var first = Parse(WindowState.Create("file:///site/page.html"));

        Parse(WindowState.Create("file:///other/page.html")).Should().BeSameAs(first);
        Parse(WindowState.Create("file://server/share/page.html")).Should().NotBeSameAs(first);
        Parse(WindowState.Create("https://site.test/")).Should().NotBeSameAs(first);
    }

    [TestMethod]
    public void An_opaque_origin_shares_trees_with_no_other_window()
    {
        var window = WindowState.Create("data:text/html,a");
        var first = Parse(window);

        Parse(window).Should().BeSameAs(first, "the engine's early parse and the window's run share the window's partition");
        Parse(WindowState.Create("data:text/html,a")).Should().NotBeSameAs(first);
    }
}
