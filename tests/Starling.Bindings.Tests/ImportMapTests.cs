// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Bindings.Backend;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Net;
using Starling.Spec;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;
using Starling.Net.Fetch;

namespace Starling.Bindings.Tests;

/// <summary>
/// Module specifier resolution through import maps. Each test serves module
/// sources from an in-memory map keyed by absolute URL and records every URL
/// the session asks for, so a test can assert both which module ran and that
/// nothing was fetched for a specifier that must not resolve.
/// </summary>
[TestClass]
public sealed class ImportMapTests
{
    private const string ResolveUrl = "https://html.spec.whatwg.org/multipage/webappapis.html#resolve-a-module-specifier";
    private const string ResolveSection = "8.1.5.1 The resolution algorithm";
    private const string ParseUrl = "https://html.spec.whatwg.org/multipage/webappapis.html#parse-an-import-map-string";
    private const string MergeUrl = "https://html.spec.whatwg.org/multipage/webappapis.html#merge-existing-and-new-import-maps";
    private const string ProcessingSection = "8.1.5.3 Import map processing model";
    private const string PrepareUrl = "https://html.spec.whatwg.org/multipage/scripting.html#prepare-the-script-element";

    [SpecFact]
    [Spec("html", ResolveUrl, ResolveSection)]
    public async Task Bare_specifier_resolves_to_its_exact_entry()
    {
        using var page = new Page();
        page.Modules["https://cdn.test/assets/react-fa5e2e82.js"] = "export default 'react-fa5e2e82';";
        page.AddImportMap("""{"imports":{"react":"https://cdn.test/assets/react-fa5e2e82.js"}}""");

        await page.RunInlineModuleAsync("import react from 'react'; out(react);");

        page.Out.Should().Be("react-fa5e2e82");
        page.Fetched.Should().Equal("https://cdn.test/assets/react-fa5e2e82.js");
    }

    [SpecFact]
    [Spec("html", ResolveUrl, ResolveSection)]
    public async Task Trailing_slash_key_maps_the_rest_of_the_specifier()
    {
        using var page = new Page();
        page.Modules["https://example.test/vendor/pkg/sub/mod.js"] = "export default 'pkg-sub-mod';";
        page.AddImportMap("""{"imports":{"pkg/":"/vendor/pkg/"}}""");

        await page.RunInlineModuleAsync("import mod from 'pkg/sub/mod.js'; out(mod);");

        page.Out.Should().Be("pkg-sub-mod");
    }

    [SpecFact]
    [Spec("html", ResolveUrl, ResolveSection)]
    public async Task Longest_matching_prefix_wins()
    {
        using var page = new Page();
        page.Modules["https://example.test/short/sub/mod.js"] = "export default 'short';";
        page.Modules["https://example.test/short/other.js"] = "export default 'short-other';";
        page.Modules["https://example.test/long/mod.js"] = "export default 'long';";
        page.AddImportMap("""{"imports":{"pkg/":"/short/","pkg/sub/":"/long/"}}""");

        await page.RunInlineModuleAsync(
            "import a from 'pkg/sub/mod.js'; import b from 'pkg/other.js'; out(a + '|' + b);");

        page.Out.Should().Be("long|short-other");
    }

    [SpecFact]
    [Spec("html", ResolveUrl, ResolveSection)]
    public async Task Exact_entry_wins_over_a_prefix_entry()
    {
        using var page = new Page();
        page.Modules["https://example.test/prefix/client"] = "export default 'prefix';";
        page.Modules["https://example.test/exact/client.js"] = "export default 'exact';";
        page.AddImportMap("""{"imports":{"react-dom/":"/prefix/","react-dom/client":"/exact/client.js"}}""");

        await page.RunInlineModuleAsync("import client from 'react-dom/client'; out(client);");

        page.Out.Should().Be("exact");
    }

    [SpecFact]
    [Spec("html", ResolveUrl, ResolveSection)]
    public async Task Scope_overrides_a_top_level_entry_for_a_referrer_inside_the_scope()
    {
        using var page = new Page();
        page.Modules["https://example.test/dep-top.js"] = "export default 'top';";
        page.Modules["https://example.test/dep-scoped.js"] = "export default 'scoped';";
        page.Modules["https://example.test/scoped/a.js"] = "export { default } from 'dep';";
        page.Modules["https://example.test/plain/b.js"] = "export { default } from 'dep';";
        page.AddImportMap(
            """{"imports":{"dep":"/dep-top.js"},"scopes":{"/scoped/":{"dep":"/dep-scoped.js"}}}""");

        await page.RunInlineModuleAsync(
            "import a from '/scoped/a.js'; import b from '/plain/b.js'; out(a + '|' + b);");

        page.Out.Should().Be("scoped|top");
    }

    /// <summary>The scope example table of the standard: a referrer takes each
    /// specifier from the most specific scope that maps it, then from a less
    /// specific scope, then from the top-level imports.</summary>
    [SpecFact]
    [Spec("html", ResolveUrl, ResolveSection)]
    public async Task Most_specific_scope_wins_and_falls_back_to_less_specific_ones()
    {
        using var page = new Page();
        foreach (var name in new[] { "a-1", "a-2", "b-1", "b-3", "c-1" })
        {
            page.Modules[$"https://example.test/{name}.mjs"] = $"export default '{name}';";
        }

        const string Referrer = "import a from 'a'; import b from 'b'; import c from 'c'; export default [a, b, c].join(',');";
        page.Modules["https://example.test/scope1/r.mjs"] = Referrer;
        page.Modules["https://example.test/scope2/r.mjs"] = Referrer;
        page.Modules["https://example.test/scope2/scope3/r.mjs"] = Referrer;
        page.AddImportMap("""
            {
              "imports": { "a": "/a-1.mjs", "b": "/b-1.mjs", "c": "/c-1.mjs" },
              "scopes": {
                "/scope2/": { "a": "/a-2.mjs" },
                "/scope2/scope3/": { "b": "/b-3.mjs" }
              }
            }
            """);

        await page.RunInlineModuleAsync("""
            import r1 from '/scope1/r.mjs';
            import r2 from '/scope2/r.mjs';
            import r3 from '/scope2/scope3/r.mjs';
            out([r1, r2, r3].join(' '));
            """);

        page.Out.Should().Be("a-1,b-1,c-1 a-2,b-1,c-1 a-2,b-3,c-1");
    }

    [SpecFact]
    [Spec("html", ResolveUrl, ResolveSection)]
    [DataRow(null)]
    [DataRow("""{"imports":{"other":"/other.js"}}""")]
    public async Task Unmapped_bare_specifier_throws_TypeError_and_fetches_nothing(string? importMap)
    {
        using var page = new Page();
        // The URL a relative resolution of "bare" against the document would give.
        page.Modules["https://example.test/app/bare"] = "out('fetched-as-relative-url');";
        if (importMap is not null)
        {
            page.AddImportMap(importMap);
        }

        var run = () => page.RunInlineModuleAsync("import 'bare';");

        (await run.Should().ThrowAsync<ScriptThrow>()).Which.Message.Should().StartWith("TypeError");
        page.Out.Should().BeNull();
        page.Fetched.Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", ResolveUrl, ResolveSection)]
    public void Dynamic_import_resolves_through_the_import_map()
    {
        using var page = new Page();
        page.Modules["https://cdn.test/assets/react-fa5e2e82.js"] = "export default 'react-fa5e2e82';";
        page.AddImportMap("""{"imports":{"react":"https://cdn.test/assets/react-fa5e2e82.js"}}""");

        page.Session.RunClassicScript("import('react').then(m => out(m.default));", "<inline>");
        page.Session.DrainMicrotasks();

        page.Out.Should().Be("react-fa5e2e82");
    }

    [SpecFact]
    [Spec("html", ResolveUrl, ResolveSection)]
    public void Dynamic_import_of_an_unmapped_bare_specifier_rejects_with_TypeError()
    {
        using var page = new Page();
        page.Modules["https://example.test/app/bare"] = "export default 'fetched-as-relative-url';";

        page.Session.RunClassicScript(
            "import('bare').then(m => out(m.default), e => out('rejected:' + e.name));", "<inline>");
        page.Session.DrainMicrotasks();

        page.Out.Should().Be("rejected:TypeError");
        page.Fetched.Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", ResolveUrl, ResolveSection)]
    public async Task Url_like_key_matches_the_specifier_after_url_normalization()
    {
        using var page = new Page();
        page.Modules["https://example.test/js/app-8e0d62a03.mjs"] = "export default 'hashed';";
        page.Modules["https://example.test/js/app.mjs"] = "export default 'unhashed';";
        page.AddImportMap("""{"imports":{"/js/app.mjs":"/js/app-8e0d62a03.mjs"}}""");

        await page.RunInlineModuleAsync("import app from './foo/../../js/app.mjs'; out(app);");

        page.Out.Should().Be("hashed");
    }

    [SpecFact]
    [Spec("html", ResolveUrl, ResolveSection)]
    public async Task Prefix_match_that_backtracks_above_its_address_throws_TypeError()
    {
        using var page = new Page();
        page.Modules["https://example.test/secret.js"] = "out('escaped-the-prefix');";
        page.AddImportMap("""{"imports":{"pkg/":"/vendor/pkg/"}}""");

        var run = () => page.RunInlineModuleAsync("import 'pkg/../../secret.js';");

        (await run.Should().ThrowAsync<ScriptThrow>()).Which.Message.Should().StartWith("TypeError");
        page.Fetched.Should().BeEmpty();
    }

    /// <summary>A key that ends in a slash needs an address that ends in a
    /// slash. The bad entry becomes a null entry, which blocks the specifier
    /// instead of letting it fall back to a less specific rule.</summary>
    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#sorting-and-normalizing-a-module-specifier-map", ProcessingSection)]
    public async Task Trailing_slash_key_with_an_address_without_one_blocks_the_specifier()
    {
        using var page = new Page();
        page.Modules["https://example.test/vendor/pkg.js"] = "out('address-without-slash');";
        page.Modules["https://example.test/fallback/sub/x.js"] = "out('less-specific-rule');";
        page.AddImportMap("""{"imports":{"pkg/":"/fallback/","pkg/sub/":"/vendor/pkg.js"}}""");

        var run = () => page.RunInlineModuleAsync("import 'pkg/sub/x.js';");

        (await run.Should().ThrowAsync<ScriptThrow>()).Which.Message.Should().StartWith("TypeError");
        page.Out.Should().BeNull();
        page.Fetched.Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", ParseUrl, ProcessingSection)]
    [DataRow("{ not json")]
    [DataRow("[]")]
    [DataRow("null")]
    [DataRow("""{"imports":[]}""")]
    [DataRow("""{"scopes":"/a/"}""")]
    [DataRow("""{"scopes":{"/a/":1}}""")]
    public async Task Invalid_import_map_does_not_stop_a_later_module(string importMap)
    {
        using var page = new Page();
        page.Modules["https://example.test/app/lib.js"] = "export default 'lib';";
        page.AddImportMap(importMap);

        await page.RunInlineModuleAsync("import lib from './lib.js'; out(lib);");

        page.Out.Should().Be("lib");
    }

    [SpecFact]
    [Spec("html", ParseUrl, ProcessingSection)]
    public async Task Import_map_with_one_invalid_member_registers_no_rules()
    {
        using var page = new Page();
        page.Modules["https://example.test/dep.js"] = "out('mapped');";
        page.AddImportMap("""{"imports":{"dep":"/dep.js"},"scopes":[]}""");

        var run = () => page.RunInlineModuleAsync("import 'dep';");

        (await run.Should().ThrowAsync<ScriptThrow>()).Which.Message.Should().StartWith("TypeError");
        page.Fetched.Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", MergeUrl, ProcessingSection)]
    public async Task Later_import_map_adds_rules_but_does_not_redefine_earlier_ones()
    {
        using var page = new Page();
        page.Modules["https://example.test/a-1.js"] = "export default 'a-1';";
        page.Modules["https://example.test/a-2.js"] = "export default 'a-2';";
        page.Modules["https://example.test/b-2.js"] = "export default 'b-2';";
        page.AddImportMap("""{"imports":{"a":"/a-1.js"}}""");
        page.AddImportMap("""{"imports":{"a":"/a-2.js","b":"/b-2.js"}}""");

        await page.RunInlineModuleAsync("import a from 'a'; import b from 'b'; out(a + '|' + b);");

        page.Out.Should().Be("a-1|b-2");
    }

    [SpecFact]
    [Spec("html", MergeUrl, ProcessingSection)]
    public async Task Later_import_map_does_not_remap_a_specifier_that_already_resolved()
    {
        using var page = new Page();
        page.Modules["https://example.test/lib.js"] = "export default 'lib';";
        page.Modules["https://example.test/other.js"] = "export default 'other';";
        page.Modules["https://example.test/fresh.js"] = "export default 'fresh';";
        await page.RunInlineModuleAsync("import '/lib.js';");
        page.AddImportMap("""{"imports":{"/lib.js":"/other.js","fresh":"/fresh.js"}}""");

        await page.RunInlineModuleAsync("import lib from '/lib.js'; import fresh from 'fresh'; out(lib + '|' + fresh);");

        page.Out.Should().Be("lib|fresh");
    }

    [SpecFact]
    [Spec("html", PrepareUrl, "4.12.1.1 Processing model")]
    public async Task External_import_map_is_not_fetched_and_fires_error_at_the_script()
    {
        using var page = new Page();
        page.Modules["https://example.test/app/map.json"] = """{"imports":{"dep":"/dep.js"}}""";
        page.Modules["https://example.test/dep.js"] = "out('mapped');";
        var script = page.Document.CreateElement("script");
        script.SetAttribute("type", "importmap");
        script.SetAttribute("src", "map.json");
        page.Head.AppendChild(script);
        page.Session.RunClassicScript(
            "document.querySelector('script[type=importmap]').addEventListener('error', () => out('error-event'));",
            "<inline>");

        page.Session.OnScriptElementConnected(script);
        page.Session.PumpOnce();
        var run = () => page.RunInlineModuleAsync("import 'dep';");

        (await run.Should().ThrowAsync<ScriptThrow>()).Which.Message.Should().StartWith("TypeError");
        page.Out.Should().Be("error-event");
        page.Fetched.Should().BeEmpty();
    }

    private sealed class Page : IDisposable
    {
        private static readonly StarlingUrl s_documentUrl =
            UrlParser.Parse("https://example.test/app/index.html").Value;

        private readonly StarlingHttpClient _http = new();
        private readonly Element _html;

        public Page()
        {
            Document = new Document();
            _html = Document.CreateElement("html");
            Head = Document.CreateElement("head");
            Document.AppendChild(_html);
            _html.AppendChild(Head);
            _html.AppendChild(Document.CreateElement("body"));

            Session = new StarlingScriptEngineFactory(Starling.Js.Parse.ParsedSourceCache.Shared).CreateSession(new ScriptSessionOptions(
                Document: Document,
                BaseUrl: s_documentUrl,
                Fetcher: Fetch,
                Http: _http,
                LayoutHost: null,
                LoggerFactory: NullLoggerFactory.Instance)
            {
                CanvasHost = null,
                Clock = LoopClock.Stepped,
                WorkQueued = null,
                WindowState = WindowState.Create(s_documentUrl.ToString()),
                DevicePixelRatio = 1,
            });
            Session.RunClassicScript(
                "globalThis.out = value => document.documentElement.setAttribute('data-out', value);", "<setup>");
        }

        public Document Document { get; }

        public Element Head { get; }

        public IScriptSession Session { get; }

        /// <summary>Module sources by absolute URL.</summary>
        public Dictionary<string, string> Modules { get; } = new(StringComparer.Ordinal);

        /// <summary>Every URL the session asked the fetcher for, in order.</summary>
        public List<string> Fetched { get; } = [];

        /// <summary>The last value a script passed to <c>out()</c>, or null
        /// when no script called it.</summary>
        public string? Out => _html.GetAttribute("data-out");

        /// <summary>Insert an inline <c>&lt;script type="importmap"&gt;</c> the
        /// way a script-inserted element reaches the session.</summary>
        public void AddImportMap(string json)
        {
            var script = Document.CreateElement("script");
            script.SetAttribute("type", "importmap");
            script.TextContent = json;
            Head.AppendChild(script);
            Session.OnScriptElementConnected(script);
        }

        public Task RunInlineModuleAsync(string source) =>
            Session.RunModuleScriptAsync(new ModuleScriptBody.Inline(s_documentUrl, source), Document.CreateElement("script"), CancellationToken.None);

        public void Dispose()
        {
            Session.Dispose();
            _http.Dispose();
        }

        private Task<ScriptSource?> Fetch(StarlingUrl url, CorsSettings cors, Starling.Net.Csp.RequestMetadata metadata, Starling.Net.Csp.CspList csp, Starling.Net.Fetch.ReferrerPolicy referrerPolicy, Starling.Net.LocalFileGuard localFiles, CancellationToken ct)
        {
            var key = url.ToString();
            Fetched.Add(key);
            return Task.FromResult(Modules.GetValueOrDefault(key) is { } text ? new ScriptSource(text, false, "text/javascript") : null);
        }
    }
}
