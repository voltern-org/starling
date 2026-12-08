// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A script whose fetch fails fires <c>error</c> at its element and
/// the parser goes on. One that loads fires <c>load</c> after it runs.</summary>
[TestClass]
public sealed class ScriptErrorEventTests
{
    private const string Execute = "https://html.spec.whatwg.org/multipage/scripting.html#execute-the-script-element";

    private const string Report = """
        <script>
          var events = [];
          function ev(e) { events.push(e); }
          window.onload = function () { document.getElementById('out').textContent = events.join(' '); };
        </script>
        """;

    private static async Task<string> RunAsync(ImageRouteServer server, string body)
    {
        server.Page("/page", "<p id=out>waiting</p>" + Report + body);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        var text = "";
        for (var step = 0; step < 20 && (text = (await session.QueryAsync("#out")).Single().Text) == "waiting"; step++)
        {
            await session.WaitForResourceFetchesAsync();
            await session.AdvanceAsync();
        }

        return text;
    }

    private static string CrossOrigin(ImageRouteServer server) => server.Origin.Replace("127.0.0.1", "localhost", StringComparison.Ordinal);

    private static void AddScripts(ImageRouteServer server)
    {
        server.Raw("/ok.js", () => ImageRouteServer.Response(200, "text/javascript", "ev('ran');"u8.ToArray()));
        server.Raw("/throws.js", () => ImageRouteServer.Response(200, "text/javascript", "ev('threw'); throw new Error('x');"u8.ToArray()));
        server.Raw("/big.js", () =>
        {
            var body = new byte[Starling.Net.GuardedFetch.MaxResponseBytes + 1];
            Array.Fill(body, (byte)' ');
            return ImageRouteServer.Response(200, "text/javascript", body);
        });
    }

    private static string FailingSrc(ImageRouteServer server, string cause) => cause switch
    {
        "file" => "src=\"" + new Uri(Path.Combine(Path.GetTempPath(), "starling-absent.js")).AbsoluteUri + "\"",
        "status" => "src=/missing.js",
        "refused" => "src=\"http://127.0.0.1:1/x.js\"",
        "cors" => $"crossorigin src=\"{CrossOrigin(server)}/ok.js\"",
        "size" => "src=/big.js",
        _ => throw new ArgumentOutOfRangeException(nameof(cause)),
    };

    [SpecFact]
    [Spec("html", Execute, "4.12.1.1")]
    [DataRow("file")]
    [DataRow("status")]
    [DataRow("refused")]
    [DataRow("cors")]
    [DataRow("size")]
    public async Task A_parsed_script_whose_fetch_fails_fires_error_and_the_parser_continues(string cause)
    {
        using var server = await ImageRouteServer.StartAsync();
        AddScripts(server);
        var text = await RunAsync(server, $$"""
            <script {{FailingSrc(server, cause)}} onload="ev('load')" onerror="ev('error')"></script>
            <script>ev('next');</script>
            <script defer {{FailingSrc(server, cause)}} onload="ev('defer:load')" onerror="ev('defer:error')"></script>
            """);

        text.Should().Be("error next defer:error");
    }

    [SpecFact]
    [Spec("html", Execute, "4.12.1.1")]
    public async Task A_parsed_external_script_fires_load_after_it_runs_even_when_it_throws()
    {
        using var server = await ImageRouteServer.StartAsync();
        AddScripts(server);
        var text = await RunAsync(server, """
            <script src=/ok.js onload="ev('ok:load')" onerror="ev('ok:error')"></script>
            <script src=/throws.js onload="ev('throws:load')" onerror="ev('throws:error')"></script>
            """);

        text.Should().Be("ran ok:load threw throws:load");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#fetch-a-module-script-tree", "8.1.4.2")]
    public async Task A_parsed_module_fires_error_when_its_graph_cannot_be_fetched_and_load_when_it_runs()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/ok.mjs", () => ImageRouteServer.Response(200, "text/javascript", "ev('ok:ran');"u8.ToArray()));
        server.Raw("/dep.mjs", () => ImageRouteServer.Response(200, "text/javascript", "import './gone.mjs'; ev('dep:ran');"u8.ToArray()));
        var text = await RunAsync(server, $$"""
            <script type=module src=/missing.mjs onload="ev('missing:load')" onerror="ev('missing:error')"></script>
            <script type=module src=/dep.mjs onload="ev('dep:load')" onerror="ev('dep:error')"></script>
            <script type=module src="{{CrossOrigin(server)}}/ok.mjs" onload="ev('cors:load')" onerror="ev('cors:error')"></script>
            <script type=module onerror="ev('inline:error')">import '/gone.mjs'; ev('inline:ran');</script>
            <script type=module src=/ok.mjs onload="ev('ok:load')" onerror="ev('ok:error')"></script>
            """);

        text.Should().Be("missing:error dep:error cors:error inline:error ok:ran ok:load");
    }

    [SpecFact]
    [Spec("html", Execute, "4.12.1.1")]
    [DataRow("file")]
    [DataRow("status")]
    [DataRow("refused")]
    [DataRow("cors")]
    [DataRow("size")]
    public async Task An_inserted_script_whose_fetch_fails_fires_error(string cause)
    {
        using var server = await ImageRouteServer.StartAsync();
        AddScripts(server);
        var attribute = FailingSrc(server, cause);
        var text = await RunAsync(server, $$"""
            <div id=host><script {{attribute}}></script></div>
            <script>
              window.onload = null;
              var parsed = document.querySelector('#host script');
              var s = document.createElement('script');
              if (parsed.hasAttribute('crossorigin')) { s.crossOrigin = 'anonymous'; }
              s.src = parsed.src;
              s.onload = function () { document.getElementById('out').textContent = 'load'; };
              s.onerror = function () { document.getElementById('out').textContent = 'error'; };
              document.head.appendChild(s);
            </script>
            """);

        text.Should().Be("error");
    }

    [SpecFact]
    [Spec("html", Execute, "4.12.1.1")]
    public async Task An_inserted_script_fires_load_after_it_runs_even_when_it_throws()
    {
        using var server = await ImageRouteServer.StartAsync();
        AddScripts(server);
        var text = await RunAsync(server, """
            <script>
              window.onload = null;
              var s = document.createElement('script');
              s.src = '/throws.js';
              s.onload = function () { ev('load'); document.getElementById('out').textContent = events.join(' '); };
              s.onerror = function () { ev('error'); document.getElementById('out').textContent = events.join(' '); };
              document.head.appendChild(s);
            </script>
            """);

        text.Should().Be("threw load");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#fetch-a-module-script-tree", "8.1.4.2")]
    public async Task An_inserted_module_fires_error_when_its_graph_cannot_be_fetched_and_load_when_it_runs()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/ok.mjs", () => ImageRouteServer.Response(200, "text/javascript", "window.okRan = 'ran';"u8.ToArray()));
        server.Raw("/dep.mjs", () => ImageRouteServer.Response(200, "text/javascript", "import './gone.mjs'; window.depRan = 'ran';"u8.ToArray()));
        var text = await RunAsync(server, $$"""
            <script>
              var results = [];
              function add(e) {
                results.push(e);
                if (results.length === 5) {
                  document.getElementById('out').textContent = results.sort().join(' ') + ' ' + window.okRan + ' ' + window.depRan;
                }
              }
              function insert(name, src, text) {
                var s = document.createElement('script');
                s.type = 'module';
                if (src) { s.src = src; } else { s.textContent = text; }
                s.onload = function () { add(name + ':load'); };
                s.onerror = function () { add(name + ':error'); };
                document.head.appendChild(s);
              }
              window.onload = function () {
                insert('missing', '/missing.mjs');
                insert('dep', '/dep.mjs');
                insert('cors', '{{CrossOrigin(server)}}/ok.mjs');
                insert('inline', null, "import '/gone.mjs';");
                insert('ok', '/ok.mjs');
              };
            </script>
            """);

        text.Should().Be("cors:error dep:error inline:error missing:error ok:load ran undefined");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/scripting.html#already-started", "4.12.1.1")]
    public async Task A_module_inserted_while_parsing_runs_once_and_fires_load_once()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/count.mjs", () => ImageRouteServer.Response(200, "text/javascript", "window.runs = (window.runs || 0) + 1;"u8.ToArray()));
        var text = await RunAsync(server, """
            <script>
              var s = document.createElement('script');
              s.type = 'module';
              s.src = '/count.mjs';
              s.onload = function () { ev('load'); };
              document.head.appendChild(s);
              window.onload = function () {
                setTimeout(function () { document.getElementById('out').textContent = events.join(' ') + ' ' + window.runs; }, 50);
              };
            </script>
            """);

        text.Should().Be("load 1");
    }
}
