// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Html;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>HTML §8.4.3 <c>document.write()</c> from scripts that the page
/// parser runs: the markup lands just after the script, and scripts it
/// inserts run before the page's next script.</summary>
[TestClass]
[Spec("html", "https://html.spec.whatwg.org/multipage/dynamic-markup-insertion.html#document-write-steps", "8.4.3")]
public sealed class DocumentWriteTests
{
    private static readonly RenderOptions DefaultOptions = new(new ViewportSize(800, 600), 16f);

    [SpecFact]
    public async Task Write_from_a_parser_script_inserts_markup_just_after_the_script()
    {
        var body = await BodyAfterLoadAsync("""
            <p id=a>A</p><script>document.write('<p id=w>W</p>'); document.write('<b>' + document.getElementById('w').textContent + '</b>');</script><p id=b>B</p>
            """);

        body.Should().Contain("<p id=\"a\">A</p><script>").And.Contain("</script><p id=\"w\">W</p><b>W</b><p id=\"b\">B</p>");
    }

    [SpecFact]
    public async Task Markup_split_across_writes_parses_as_one_stream()
    {
        var body = await BodyAfterLoadAsync("""
            <script>var s = '<div class="x">a &amp; b<!-- c --></div>'; for (var i = 0; i < s.length; i++) document.write(s[i]);</script><p>after</p>
            """);

        body.Should().EndWith("</script><div class=\"x\">a &amp; b<!-- c --></div><p>after</p>");
    }

    [SpecFact]
    public async Task Written_markup_from_a_head_script_goes_to_the_start_of_the_body()
    {
        var page = await LoadAsync("""
            <!doctype html><html><head><script>document.write('<p id=w>W</p>')</script></head><body><p id=b>B</p></body></html>
            """);

        using (page)
        {
            page.Document.Body!.InnerHTML.Should().Be("<p id=\"w\">W</p><p id=\"b\">B</p>");
            page.Document.Head!.InnerHTML.Should().Be("<script>document.write('<p id=w>W</p>')</script>");
        }
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/parsing.html#scriptEndTag", "13.2.6.4.8")]
    public async Task Written_inline_script_runs_during_the_write()
    {
        var body = await BodyAfterLoadAsync("""
            <script>var order = ['before']; document.write('<script>order.push("written")<\/script>'); order.push('after');</script>
            <script>document.body.setAttribute('data-order', order.join());</script>
            """, bodyAttribute: "data-order");

        body.Should().Be("before,written,after");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/parsing.html#scriptEndTag", "13.2.6.4.8")]
    public async Task Written_external_script_runs_after_the_writer_and_before_the_next_page_script()
    {
        var dir = Directory.CreateTempSubdirectory("starling-write-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "lib.js"),
                "window.libRan = true; order.push('lib:' + (document.currentScript && document.currentScript.id)); document.write('<i id=fromlib></i>');");
            using var page = await LoadAsync("""
                <!doctype html><body><script>var order = []; document.write('<script id=lib src="lib.js"><\/script><p id=tail></p>'); order.push('writer:' + typeof window.libRan);</script>
                <script>order.push('next:' + !!document.getElementById('fromlib')); document.body.setAttribute('data-order', order.join());</script></body>
                """, dir.FullName);

            page.Document.Body!.GetAttribute("data-order").Should().Be("writer:undefined,lib:lib,next:true");
            page.Document.Body!.InnerHTML.Should().Contain("<script id=\"lib\" src=\"lib.js\"></script><i id=\"fromlib\"></i><p id=\"tail\"></p>");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/parsing.html#scriptEndTag", "13.2.6.4.8")]
    public async Task The_page_parser_waits_for_a_written_script_while_the_event_loop_runs()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/ping", "");
        origins.OnA("/release", "");
        origins.OnA("/lib.js", "order.push('lib');");
        origins.HoldUntil("/lib.js", releasedBy: "/release");
        var page = origins.OnA("/page.html", """
            <!doctype html><body><script>var order = [];
            fetch('/ping').then(function () { order.push('task'); return fetch('/release'); });
            document.write('<script src="/lib.js"><\/script>'); order.push('writer');</script>
            <script>order.push('next'); document.title = order.join(' ');</script></body>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(page);

        loaded.Value.Title.Should().Be("writer task lib next");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/scripting.html#list-of-scripts-that-will-execute-when-the-document-has-finished-parsing", "4.12.1.1")]
    public async Task Written_defer_and_module_scripts_join_the_parser_list_at_the_writer()
    {
        var dir = Directory.CreateTempSubdirectory("starling-write-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "d1.js"), "order.push('d1');");
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "w.js"), "order.push('w');");
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "d2.js"), "order.push('d2');");
            using var page = await LoadAsync("""
                <!doctype html><body><script>var order = [];
                document.addEventListener('DOMContentLoaded', function () { order.push('dcl'); });
                addEventListener('load', function () { document.body.setAttribute('data-order', order.join()); });</script>
                <script defer src="d1.js"></script>
                <script>document.write('<script defer src="w.js"><\/script><script type=module>order.push("m")<\/script>'); order.push('writer');</script>
                <script>order.push('parsed:' + order.indexOf('w'));</script>
                <script defer src="d2.js"></script></body>
                """, dir.FullName);

            page.Document.Body!.GetAttribute("data-order").Should().Be("writer,parsed:-1,d1,w,m,d2,dcl");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/scripting.html#set-of-scripts-that-will-execute-as-soon-as-possible", "4.12.1.1")]
    public async Task Written_async_script_runs_after_the_writer_and_before_load()
    {
        var dir = Directory.CreateTempSubdirectory("starling-write-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "a.js"), "order.push('async');");
            using var page = await LoadAsync("""
                <!doctype html><body><script>var order = [];
                addEventListener('load', function () { order.push('load'); document.body.setAttribute('data-order', order.join()); });
                document.write('<script async src="a.js"><\/script>'); order.push('writer');</script></body>
                """, dir.FullName);

            page.Document.Body!.GetAttribute("data-order").Should().Be("writer,async,load");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/scripting.html#prepare-the-script-element", "4.12.1.1")]
    public async Task Written_scripts_follow_the_type_nomodule_and_event_rules()
    {
        var page = await LoadAsync("""
            <!doctype html><body><script>var order = [];
            document.write('<script nomodule>order.push("nomodule")<\/script>');
            document.write('<script event="onclick" for="window">order.push("event")<\/script>');
            document.write('<script type="text/plain">order.push("data")<\/script>');
            document.write('<script language="vbscript">order.push("language")<\/script>');
            document.write('<script type="text/javascript">order.push("classic")<\/script>');</script>
            <script>document.body.setAttribute('data-order', order.join());</script></body>
            """);

        using (page)
        {
            page.Document.Body!.GetAttribute("data-order").Should().Be("classic");
        }
    }

    [SpecFact]
    public async Task Write_from_an_external_script_also_inserts_after_it()
    {
        var dir = Directory.CreateTempSubdirectory("starling-write-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "ad.js"), "document.write('<div id=ad>ad</div>');");
            var body = await BodyAfterLoadAsync("""
                <p>a</p><script src="ad.js"></script><p>b</p>
                """, directory: dir.FullName);

            body.Should().Contain("<script src=\"ad.js\"></script><div id=\"ad\">ad</div><p>b</p>");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/dynamic-markup-insertion.html#ignore-destructive-writes-counter", "8.4")]
    public async Task Write_from_an_async_or_injected_external_script_is_ignored()
    {
        var dir = Directory.CreateTempSubdirectory("starling-write-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "late.js"), "document.write('<p id=late>late</p>'); document.body.setAttribute('data-late', 'ran');");
            var page = await LoadAsync("""
                <!doctype html><body><p id=keep>keep</p><script async src="late.js"></script>
                <script>var s = document.createElement('script'); s.src = 'late.js'; document.body.appendChild(s);</script></body>
                """, dir.FullName);

            using (page)
            {
                page.Document.Body!.GetAttribute("data-late").Should().Be("ran");
                page.Document.GetElementById("keep").Should().NotBeNull();
                page.Document.GetElementById("late").Should().BeNull();
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/dynamic-markup-insertion.html#document-open-steps", "8.4.1")]
    public async Task Open_from_a_parser_script_does_nothing()
    {
        var body = await BodyAfterLoadAsync("""
            <p id=a>A</p><script>document.open(); document.write('<p id=w>W</p>'); document.close();</script>
            """);

        body.Should().Contain("<p id=\"a\">A</p>").And.Contain("</script><p id=\"w\">W</p>");
    }

    [SpecFact]
    public async Task A_script_that_writes_itself_forever_stops_at_the_nesting_limit()
    {
        var page = await LoadAsync("""
            <!doctype html><body><script id=s>window.depth = (window.depth || 0) + 1; document.write('<script>' + document.getElementById('s').textContent + '<\/script>');</script>
            <script>document.body.setAttribute('data-depth', window.depth);</script></body>
            """);

        using (page)
        {
            var depth = int.Parse(page.Document.Body!.GetAttribute("data-depth")!, System.Globalization.CultureInfo.InvariantCulture);
            depth.Should().Be(DynamicMarkupInsertion.MaxScriptNestingLevel);
        }
    }

    private static async Task<string> BodyAfterLoadAsync(string bodyMarkup, string? bodyAttribute = null, string? directory = null)
    {
        using var page = await LoadAsync("<!doctype html><body>" + bodyMarkup.Trim() + "</body>", directory);
        return bodyAttribute is null ? page.Document.Body!.InnerHTML : page.Document.Body!.GetAttribute(bodyAttribute) ?? "";
    }

    private static async Task<LaidOutPage> LoadAsync(string html, string? directory = null)
    {
        var fixture = Path.Combine(directory ?? Path.GetTempPath(), $"starling-write-{Guid.NewGuid():N}.html");
        await File.WriteAllTextAsync(fixture, html);
        try
        {
            var result = await new StarlingEngine().LayoutPageAsync(
                new Uri(fixture).AbsoluteUri, DefaultOptions, CancellationToken.None);
            result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
            return result.Value;
        }
        finally
        {
            File.Delete(fixture);
        }
    }
}
