// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests.Csp;

/// <summary>base-uri, form-action and frame-ancestors decide what a document may do with its base URL, its forms and its embedders.</summary>
[TestClass]
public sealed class CspDocumentDirectiveTests
{
    private static readonly RenderOptions Options = new(new ViewportSize(800, 600), 16f);

    [SpecFact]
    [Spec("csp3", "https://w3c.github.io/webappsec-csp/#allow-base-for-document", "6.3.1.1 Is base allowed for document?")]
    public async Task Base_uri_self_keeps_an_injected_base_element_from_moving_relative_urls()
    {
        await using var page = CspTestServer.Start();
        page.Page("/", """
            <!doctype html><head><base href="https://evil.example/"></head><body>
            <script>document.body.dataset.base = document.baseURI;</script>
            """, ("Content-Security-Policy", "base-uri 'self'"));
        page.Page("/open", """
            <!doctype html><head><base href="https://evil.example/"></head><body>
            <script>document.body.dataset.base = document.baseURI;</script>
            """);

        using var strict = await LoadAsync(page.Origin + "/");
        using var open = await LoadAsync(page.Origin + "/open");

        strict.Document.Body!.GetAttribute("data-base").Should().Be(page.Origin + "/");
        open.Document.Body!.GetAttribute("data-base").Should().Be("https://evil.example/");
    }

    [SpecFact]
    [Spec("csp3", "https://w3c.github.io/webappsec-csp/#form-action-pre-navigate", "6.4.1.1 form-action Pre-Navigation Check")]
    public async Task Form_action_self_keeps_a_form_from_submitting_to_another_origin()
    {
        await using var page = CspTestServer.Start();
        await using var other = CspTestServer.Start();
        other.Page("/steal", "<!doctype html>stolen");
        var html = $"""
            <!doctype html><body><form action="{other.Origin}/steal" method=post><input name=secret value=1><button id=go>Go</button></form>
            """;
        page.Page("/", html, ("Content-Security-Policy", "form-action 'self'"));
        page.Page("/open", html);
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(page.Origin + "/open")).IsOk.Should().BeTrue();
        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        var controlHits = other.Hits("/steal");
        (await session.NavigateLoadedAsync(page.Origin + "/")).IsOk.Should().BeTrue();
        await session.ClickAsync("#go");

        controlHits.Should().Be(1);
        other.Hits("/steal").Should().Be(controlHits);
    }

    [SpecFact]
    [Spec("csp3", "https://w3c.github.io/webappsec-csp/#frame-ancestors-navigation-response", "6.4.2.1 frame-ancestors Navigation Response Check")]
    public async Task Frame_ancestors_decides_embedding_and_overrides_x_frame_options()
    {
        await using var page = CspTestServer.Start();
        await using var other = CspTestServer.Start();
        other.Serve("/a.js", new CspTestServer.Route("text/javascript", "1"));
        other.Serve("/b.js", new CspTestServer.Route("text/javascript", "1"));
        other.Page("/refuses", $"<!doctype html><script src='{other.Origin}/a.js'></script>",
            ("Content-Security-Policy", "frame-ancestors 'none'"));
        other.Page("/allows", $"<!doctype html><script src='{other.Origin}/b.js'></script>",
            ("Content-Security-Policy", "frame-ancestors *"), ("X-Frame-Options", "DENY"));
        page.Page("/", $"<!doctype html><body><iframe src='{other.Origin}/refuses'></iframe><iframe src='{other.Origin}/allows'></iframe><script>1</script>");

        using var laidOut = await LoadAsync(page.Origin + "/");

        other.Hits("/refuses").Should().Be(1);
        other.Hits("/a.js").Should().Be(0);
        other.Hits("/b.js").Should().Be(1);
    }

    private static async Task<LaidOutPage> LoadAsync(string url)
    {
        var result = await new StarlingEngine().LayoutPageAsync(url, Options, CancellationToken.None);
        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
        return result.Value;
    }
}
