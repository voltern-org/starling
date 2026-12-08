// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Parser-inserted scripts of a live page run in the order of HTML "prepare the script element" and
/// "the end", and the document's readiness moves with them.</summary>
[TestClass]
public sealed class PageSessionScriptOrderTests
{
    private const string Scripting = "https://html.spec.whatwg.org/multipage/scripting.html";
    private const string Parsing = "https://html.spec.whatwg.org/multipage/parsing.html";

    // note() appends a tag and the readiness at that moment to a log shown as the title.
    private const string Log = """
        <title></title><script>
        var log = [];
        function note(tag) { log.push(tag + ':' + document.readyState); document.title = log.join(' '); }
        document.addEventListener('DOMContentLoaded', function () { note('dcl'); });
        addEventListener('load', function () { note('load' + (window.asyncRan ? '+async' : '')); });
        </script>
        """;

    // Larger than any size at which an engine might treat a script differently.
    private static string Large(string statement) =>
        "var padding = '" + new string('x', 300 * 1024) + "';\n" + statement;

    [SpecFact]
    [Spec("html", Scripting + "#prepare-the-script-element", "4.12.1.1")]
    [Spec("html", Parsing + "#the-end", "13.2.7")]
    public async Task Blocking_then_deferred_and_module_scripts_run_in_document_order_before_DOMContentLoaded()
    {
        using var server = RoutedHttpServer.Start();
        server.Script("/big-defer.js", Large("note('big-defer');"));
        server.Script("/defer.js", "note('defer');");
        server.Script("/big-blocking.js", Large("note('big-blocking');"));
        server.Script("/blocking.js", "note('blocking' + (document.currentScript.src.endsWith('/blocking.js') ? '' : '-wrong-current'));");
        server.Script("/async.js", "window.asyncRan = document.readyState !== 'complete';");
        server.Script("/module.js", "note('ext-module' + (document.currentScript === null ? '' : '-wrong-current'));");
        server.Script("/legacy.js", "note('legacy');");
        var page = server.Page("/page", Log + """
            <script defer src="/big-defer.js"></script>
            <script type="module">note('module');</script>
            <script defer src="/defer.js"></script>
            <script src="/big-blocking.js"></script>
            <script src="/blocking.js" onload="note('blocking-load')"></script>
            <script async src="/async.js"></script>
            <script nomodule>note('nomodule');</script>
            <script nomodule src="/legacy.js"></script>
            <script defer>note('inline-defer');</script>
            <script async>note('inline-async');</script>
            <script type="module" src="/module.js"></script>
            <script src="/missing.js" onerror="note('missing-error')"></script>
            <script>note('inline-end');</script>
            """);
        await using var session = new PageSession();

        var loaded = await session.NavigateLoadedAsync(page);

        loaded.IsOk.Should().BeTrue();
        loaded.Value.Title.Should().Be(
            "big-blocking:loading blocking:loading blocking-load:loading inline-defer:loading inline-async:loading "
            + "missing-error:loading inline-end:loading "
            + "big-defer:interactive module:interactive defer:interactive ext-module:interactive "
            + "dcl:interactive load+async:complete");
        server.Hits("/legacy.js").Should().Be(0);
    }

    [SpecFact]
    [Spec("html", Parsing + "#the-end", "13.2.7")]
    public async Task A_slow_async_script_delays_load_but_not_DOMContentLoaded()
    {
        using var server = RoutedHttpServer.Start();
        var release = server.Hold("/async.js");
        server.Script("/async.js", "note('async');");
        server.Script("/defer.js", "note('defer');");
        _ = server.FirstHit("/after-dcl").ContinueWith(_ => release.TrySetResult(), TaskScheduler.Default);
        var page = server.Page("/page", Log + """
            <script async src="/async.js"></script>
            <script defer src="/defer.js"></script>
            <script>document.addEventListener('DOMContentLoaded', function () { fetch('/after-dcl'); });</script>
            """);
        await using var session = new PageSession();

        var navigation = session.NavigateLoadedAsync(page);
        var finished = await Task.WhenAny(navigation, Task.Delay(TimeSpan.FromSeconds(20)));
        release.TrySetResult();

        finished.Should().BeSameAs(navigation);
        (await navigation).Value.Title.Should().Be("defer:interactive dcl:interactive async:interactive load:complete");
    }

    [SpecFact]
    [Spec("html", Scripting + "#prepare-the-script-element", "4.12.1.1")]
    public async Task Only_JavaScript_types_and_languages_run_as_classic_scripts()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", """
            <title></title><script>var ran = []; function note(tag) { ran.push(tag); document.title = ran.join(' '); }</script>
            <script type="">note('empty-type');</script>
            <script type=" TEXT/JavaScript ">note('padded-type');</script>
            <script type="application/x-javascript">note('x-javascript');</script>
            <script type="text/javascript1.5">note('javascript1.5');</script>
            <script type="text/jscript">note('jscript');</script>
            <script type="text/livescript">note('livescript');</script>
            <script type="text/x-ecmascript">note('x-ecmascript');</script>
            <script language="JavaScript">note('language');</script>
            <script language="">note('empty-language');</script>
            <script type="" language="vbscript">note('empty-type-wins');</script>
            <script type="text/javascript1.6">note('javascript1.6');</script>
            <script type="javascript">note('bare');</script>
            <script type=" ">note('space-type');</script>
            <script type="text/javascript; charset=utf-8">note('parameter');</script>
            <script language="vbscript">note('vbscript');</script>
            <script language=" javascript">note('padded-language');</script>
            <script type="text/plain">note('plain');</script>
            <script type="speculationrules">note('speculationrules');</script>
            <script event="onload" for="window">note('event-for');</script>
            <script event="onclick" for="window">note('event-onclick');</script>
            <script event="onload" for="document">note('for-document');</script>
            <script event="onload">note('event-only');</script>
            """);
        await using var session = new PageSession();

        var loaded = await session.NavigateLoadedAsync(page);

        loaded.Value.Title.Should().Be(
            "empty-type padded-type x-javascript javascript1.5 jscript livescript x-ecmascript language empty-language "
            + "empty-type-wins event-for event-only");
    }

    [SpecFact]
    [Spec("html", Scripting + "#prepare-the-script-element", "4.12.1.1")]
    public async Task An_async_inline_module_does_not_wait_for_deferred_scripts_it_precedes()
    {
        using var server = RoutedHttpServer.Start();
        var release = server.Hold("/defer.js");
        server.Script("/defer.js", "note('defer');");
        _ = server.FirstHit("/after-module").ContinueWith(_ => release.TrySetResult(), TaskScheduler.Default);
        var page = server.Page("/page", Log + """
            <script defer src="/defer.js"></script>
            <script type="module" async>note('async-module'); fetch('/after-module');</script>
            """);
        await using var session = new PageSession();

        var navigation = session.NavigateLoadedAsync(page);
        var finished = await Task.WhenAny(navigation, Task.Delay(TimeSpan.FromSeconds(20)));
        release.TrySetResult();

        finished.Should().BeSameAs(navigation);
        (await navigation).Value.Title.Should().Be("async-module:interactive defer:interactive dcl:interactive load:complete");
    }

    [SpecFact]
    [Spec("html", Scripting + "#prepare-the-script-element", "4.12.1.1")]
    public async Task A_parser_script_moved_by_an_earlier_script_runs_once_at_its_own_turn()
    {
        using var server = RoutedHttpServer.Start();
        server.Script("/defer.js", "note('defer');");
        var page = server.Page("/page", Log + """
            <div id="host"></div>
            <script>document.getElementById('host').appendChild(document.getElementById('late')); note('mover');</script>
            <script id="late" defer src="/defer.js"></script>
            """);
        await using var session = new PageSession();

        var loaded = await session.NavigateLoadedAsync(page);

        loaded.Value.Title.Should().Be("mover:loading defer:interactive dcl:interactive load:complete");
    }
}
