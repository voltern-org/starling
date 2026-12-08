// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Script cannot read or edit the rules of a sheet from another
/// origin unless CORS allowed it.</summary>
[TestClass]
public sealed class StyleSheetOriginTests
{
    private const string OriginClean = "https://drafts.csswg.org/cssom/#concept-css-style-sheet-origin-clean-flag";

    private static async Task<string> RunAsync(ImageRouteServer server, string body)
    {
        server.Page("/page", "<p id=out>waiting</p>" + body);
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

    [SpecFact]
    [Spec("cssom", OriginClean, "6.1.2")]
    public async Task A_cross_origin_sheet_hides_its_rules_unless_cors_allowed_it()
    {
        using var server = await ImageRouteServer.StartAsync();
        var other = server.Origin.Replace("127.0.0.1", "localhost", StringComparison.Ordinal);
        server.Raw("/closed.css", () => ImageRouteServer.Response(200, "text/css", "#a { color: red }"u8.ToArray()));
        server.Raw("/open.css", () => ImageRouteServer.Response(200, "text/css", "#b { color: red }"u8.ToArray(), "Access-Control-Allow-Origin: *\r\n"));
        server.Raw("/same.css", () => ImageRouteServer.Response(200, "text/css", "#c { color: red }"u8.ToArray()));
        var text = await RunAsync(server, $$"""
            <link id=closed rel=stylesheet href="{{other}}/closed.css">
            <link id=open rel=stylesheet crossorigin href="{{other}}/open.css">
            <link id=same rel=stylesheet href="/same.css">
            <script>
              window.onload = function () {
                var out = [];
                ['closed', 'open', 'same'].forEach(function (id) {
                  var sheet = document.getElementById(id).sheet;
                  ['rules', 'insert', 'delete'].forEach(function (op) {
                    try {
                      if (op === 'rules') { out.push(id + ':' + sheet.cssRules.length); }
                      if (op === 'insert') { sheet.insertRule('#z { color: blue }', 0); out.push(id + ':inserted'); }
                      if (op === 'delete') { sheet.deleteRule(0); out.push(id + ':deleted'); }
                    } catch (e) { out.push(id + ':' + e.name); }
                  });
                });
                document.getElementById('out').textContent = out.join(' ');
              };
            </script>
            """);

        text.Should().Be(
            "closed:SecurityError closed:SecurityError closed:SecurityError "
            + "open:1 open:inserted open:deleted "
            + "same:1 same:inserted same:deleted");
    }
}
