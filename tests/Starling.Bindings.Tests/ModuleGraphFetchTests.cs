// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Bindings.Backend;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Net;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;
using Starling.Net.Fetch;

namespace Starling.Bindings.Tests;

/// <summary>
/// How a page session fetches a module graph. Each test serves module sources
/// from an in-memory map and can hold a set of fetches at a gate that opens
/// only when every one of them has started.
/// </summary>
[TestClass]
public sealed class ModuleGraphFetchTests
{
    private static readonly TimeSpan s_gateTimeout = TimeSpan.FromSeconds(10);

    [TestMethod]
    public async Task Sibling_imports_are_fetched_concurrently()
    {
        using var page = new Page();
        page.Modules["https://example.test/app/a.js"] = "export default 'a';";
        page.Modules["https://example.test/app/b.js"] = "export default 'b';";
        page.Modules["https://example.test/app/c.js"] = "export default 'c';";
        page.HoldUntilAllStarted(
            "https://example.test/app/a.js", "https://example.test/app/b.js", "https://example.test/app/c.js");

        await page.RunInlineModuleAsync(
            "import a from './a.js'; import b from './b.js'; import c from './c.js'; out(a + b + c);");

        page.Out.Should().Be("abc");
        page.Fetched.Should().BeEquivalentTo(
            "https://example.test/app/a.js", "https://example.test/app/b.js", "https://example.test/app/c.js");
    }

    [TestMethod]
    public async Task Import_mapped_siblings_are_fetched_concurrently_from_their_mapped_urls()
    {
        using var page = new Page();
        page.Modules["https://cdn.test/react.js"] = "export default 'react';";
        page.Modules["https://cdn.test/vue.js"] = "export default 'vue';";
        page.AddImportMap(
            """{"imports":{"react":"https://cdn.test/react.js","vue":"https://cdn.test/vue.js"}}""");
        page.HoldUntilAllStarted("https://cdn.test/react.js", "https://cdn.test/vue.js");

        await page.RunInlineModuleAsync("import react from 'react'; import vue from 'vue'; out(react + '|' + vue);");

        page.Out.Should().Be("react|vue");
        page.Fetched.Should().BeEquivalentTo("https://cdn.test/react.js", "https://cdn.test/vue.js");
    }

    [TestMethod]
    public async Task Unmapped_bare_specifier_beside_a_fetched_sibling_is_a_type_error_and_is_not_fetched()
    {
        using var page = new Page();
        page.Modules["https://example.test/app/a.js"] = "export default 'a';";

        var run = () => page.RunInlineModuleAsync("import a from './a.js'; import x from 'unmapped'; out(a);");

        (await run.Should().ThrowAsync<ScriptThrow>()).Which.Message.Should().Contain("TypeError");
        page.Out.Should().BeNull();
        page.Fetched.Should().Equal("https://example.test/app/a.js");
    }

    [TestMethod]
    public async Task Cancelling_the_session_while_a_module_fetch_is_pending_cancels_the_load()
    {
        using var cancellation = new CancellationTokenSource();
        using var page = new Page(cancellation.Token);
        page.Modules["https://example.test/app/a.js"] = "export default 'a';";
        page.Modules["https://example.test/app/b.js"] = "export default 'b';";
        page.HoldForever("https://example.test/app/a.js", "https://example.test/app/b.js");
        page.OnFirstHeldFetch = () => Task.Run(cancellation.Cancel);

        var run = () => page.RunInlineModuleAsync("import a from './a.js'; import b from './b.js'; out(a + b);")
            .WaitAsync(s_gateTimeout);

        await run.Should().ThrowAsync<OperationCanceledException>();
        page.Out.Should().BeNull();
    }

    private sealed class Page : IDisposable
    {
        private static readonly StarlingUrl s_documentUrl =
            UrlParser.Parse("https://example.test/app/index.html").Value;

        private readonly StarlingHttpClient _http = new();
        private readonly Element _html;
        private readonly Element _head;
        private readonly Document _document;
        private readonly IScriptSession _session;
        private readonly Lock _sync = new();
        private readonly List<string> _fetched = [];
        private readonly HashSet<string> _held = new(StringComparer.Ordinal);
        private readonly HashSet<string> _heldStarted = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource _allStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _holdForever;

        public Page(CancellationToken abortToken = default)
        {
            _document = new Document();
            _html = _document.CreateElement("html");
            _head = _document.CreateElement("head");
            _document.AppendChild(_html);
            _html.AppendChild(_head);
            _html.AppendChild(_document.CreateElement("body"));

            _session = new StarlingScriptEngineFactory(Starling.Js.Parse.ParsedSourceCache.Shared).CreateSession(new ScriptSessionOptions(
                Document: _document,
                BaseUrl: s_documentUrl,
                Fetcher: FetchAsync,
                Http: _http,
                LayoutHost: null,
                LoggerFactory: NullLoggerFactory.Instance)
            {
                CanvasHost = null,
                Clock = LoopClock.Stepped,
                WorkQueued = null,
                WindowState = WindowState.Create(s_documentUrl.ToString()),
                DevicePixelRatio = 1,
                AbortToken = abortToken,
            });
            _session.RunClassicScript(
                "globalThis.out = value => document.documentElement.setAttribute('data-out', value);", "<setup>");
        }

        /// <summary>Module sources by absolute URL.</summary>
        public Dictionary<string, string> Modules { get; } = new(StringComparer.Ordinal);

        /// <summary>Runs when the first held fetch starts.</summary>
        public Action? OnFirstHeldFetch { get; set; }

        /// <summary>Every URL the session asked the fetcher for.</summary>
        public string[] Fetched
        {
            get
            {
                lock (_sync)
                {
                    return [.. _fetched];
                }
            }
        }

        /// <summary>The last value a script passed to <c>out()</c>, or null
        /// when no script called it.</summary>
        public string? Out => _html.GetAttribute("data-out");

        /// <summary>Each fetch of <paramref name="urls"/> completes only after
        /// the session has started all of them. A session that fetches them
        /// one at a time fails with a <see cref="TimeoutException"/>.</summary>
        public void HoldUntilAllStarted(params string[] urls) => _held.UnionWith(urls);

        /// <summary>Each fetch of <paramref name="urls"/> stays pending until
        /// its cancellation token fires.</summary>
        public void HoldForever(params string[] urls)
        {
            _held.UnionWith(urls);
            _holdForever = true;
        }

        public void AddImportMap(string json)
        {
            var script = _document.CreateElement("script");
            script.SetAttribute("type", "importmap");
            script.TextContent = json;
            _head.AppendChild(script);
            _session.OnScriptElementConnected(script);
        }

        public Task RunInlineModuleAsync(string source) =>
            _session.RunModuleScriptAsync(new ModuleScriptBody.Inline(s_documentUrl, source), _document.CreateElement("script"), CancellationToken.None);

        public void Dispose()
        {
            _session.Dispose();
            _http.Dispose();
        }

        private async Task<ScriptSource?> FetchAsync(StarlingUrl url, CorsSettings cors, Starling.Net.Csp.RequestMetadata metadata, Starling.Net.Csp.CspList csp, Starling.Net.Fetch.ReferrerPolicy referrerPolicy, Starling.Net.LocalFileGuard localFiles, CancellationToken ct)
        {
            var key = url.ToString();
            var first = false;
            var held = false;
            lock (_sync)
            {
                _fetched.Add(key);
                if (_held.Contains(key))
                {
                    held = true;
                    first = _heldStarted.Count == 0;
                    _heldStarted.Add(key);
                    if (!_holdForever && _heldStarted.Count == _held.Count)
                    {
                        _allStarted.TrySetResult();
                    }
                }
            }

            if (first)
            {
                OnFirstHeldFetch?.Invoke();
            }

            if (held)
            {
                await _allStarted.Task.WaitAsync(s_gateTimeout, ct).ConfigureAwait(false);
            }

            return Modules.GetValueOrDefault(key) is { } text ? new ScriptSource(text, false, "text/javascript") : null;
        }
    }
}
