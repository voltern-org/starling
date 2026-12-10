// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A script that does not parse reports a <c>SyntaxError</c> at its global, as a script that
/// throws does.</summary>
[TestClass]
public sealed class PageSessionParseErrorTests
{
    private const string Webappapis = "https://html.spec.whatwg.org/multipage/webappapis.html";

    // Each onerror call adds "file:line:col:isSyntaxError:messageNamesIt", sorted, and each error
    // listener call adds the name of the event's error after the bar.
    private const string Recorder = """
        <title></title><script>
        var seen = [], events = [];
        function show() { document.title = seen.slice().sort().join(' ') + ' | ' + events.join(','); }
        window.onerror = function (message, filename, lineno, colno, error) {
          var file = /\.js$/.test(filename) ? filename.split('/').pop() : 'page';
          seen.push([file, lineno, colno, error instanceof SyntaxError, message.indexOf('SyntaxError') >= 0].join(':'));
          show();
          return true;
        };
        window.addEventListener('error', function (e) { events.push(e.error === null ? 'null' : e.error.name); show(); });
        </script>
        """;

    [SpecFact]
    [Spec("html", Webappapis + "#run-a-classic-script", "8.1.4.4")]
    [Spec("html", Webappapis + "#run-a-module-script", "8.1.4.4")]
    [Spec("html", Webappapis + "#report-the-exception", "8.1.4.6")]
    public async Task Scripts_that_do_not_parse_report_a_SyntaxError_to_window_onerror()
    {
        using var server = RoutedHttpServer.Start();
        server.Script("/bad.js", "var a = 1;\nnote( ;");
        server.Script("/inserted.js", "if (;");
        server.Script("/root.js", "import '/dep.js';");
        server.Script("/dep.js", "export const = 1;");
        var page = server.Page("/page", Recorder + """
            <script src="/bad.js"></script>
            <script>
            let x = ;</script>
            <script>var s = document.createElement('script'); s.src = '/inserted.js'; document.head.appendChild(s);</script>
            <script type="module" src="/root.js"></script>
            """);
        var logs = new WarningRecorder();
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, loggerFactory: logs);

        var loaded = await session.NavigateLoadedAsync(page);
        var state = await session.AdvanceAsync(clock, 16);

        loaded.IsOk.Should().BeTrue();
        state.Title.Should().Be("bad.js:2:7:true:true dep.js:1:14:true:true inserted.js:1:5:true:true page:2:9:true:true"
            + " | SyntaxError,SyntaxError,SyntaxError,SyntaxError");
        logs.Warnings().Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", Webappapis + "#report-the-exception", "8.1.4.6")]
    public async Task A_worker_script_that_does_not_parse_reports_to_its_Worker_object()
    {
        using var server = RoutedHttpServer.Start();
        server.Script("/worker.js", "var ok = 1;\nfunction (;");
        var page = server.Page("/page", """
            <title></title><script>
            var w = new Worker('/worker.js');
            w.onerror = function (e) { document.title = [e.filename.split('/').pop(), e.lineno, e.message.indexOf('SyntaxError') >= 0].join(':'); e.preventDefault(); };
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        await session.NavigateLoadedAsync(page);

        var title = "";
        for (var frame = 1; frame <= 200 && title.Length == 0; frame++)
        {
            await session.WaitForResourceFetchesAsync();
            title = (await session.AdvanceAsync(clock, frame * 16)).Title ?? "";
        }

        title.Should().Be("worker.js:2:true");
    }

    private sealed class WarningRecorder : ILoggerFactory
    {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings()
        {
            lock (_warnings)
            {
                return [.. _warnings];
            }
        }

        public ILogger CreateLogger(string categoryName) => new Recorder(this);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Recorder(WarningRecorder owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var message = formatter(state, exception);
                if (logLevel >= LogLevel.Warning && message.Contains("SyntaxError", StringComparison.Ordinal))
                {
                    lock (owner._warnings)
                    {
                        owner._warnings.Add(message);
                    }
                }
            }
        }
    }
}
