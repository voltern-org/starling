// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Bindings.Backend;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Spec;
using Starling.Net.Fetch;

namespace Starling.Bindings.Tests;

/// <summary>
/// <c>requestIdleCallback</c> driven through a script session. Each
/// <see cref="IScriptSession.PumpOnce"/> that has no microtask to drain advances
/// the simulated clock by 50 ms and runs one frame. Scripts record what they
/// saw in attributes of the root element.
/// </summary>
[TestClass]
public sealed class IdleCallbackTests
{
    [SpecFact]
    [Spec("requestidlecallback", "https://w3c.github.io/requestidlecallback/#start-an-idle-period-algorithm", "5.1")]
    public void Idle_callbacks_run_in_request_order_after_the_timers_and_animation_frames_of_a_frame()
    {
        using var session = NewSession(out var html, out _);

        session.RunClassicScript("""
            var order = [];
            function record(entry) { order.push(entry); document.documentElement.setAttribute('data-order', order.join(',')); }
            var first = requestIdleCallback(function (deadline) {
                var remaining = deadline.timeRemaining();
                record('idle1:' + (deadline instanceof IdleDeadline) + ':' + deadline.didTimeout + ':' + (remaining >= 0 && remaining <= 50));
            });
            requestAnimationFrame(function () { record('raf'); });
            setTimeout(function () { record('timer'); }, 10);
            var second = requestIdleCallback(function () { record('idle2'); });
            document.documentElement.setAttribute('data-handles', [typeof first, first > 0, second > first].join(','));
            """, "<test>");
        html.GetAttribute("data-order").Should().BeNull();
        Pump(session, frames: 1);

        html.GetAttribute("data-handles").Should().Be("number,true,true");
        html.GetAttribute("data-order").Should().Be("timer,raf,idle1:true:false:true,idle2");
        session.PumpOnce().Should().BeFalse();
    }

    [SpecFact]
    [Spec("requestidlecallback", "https://w3c.github.io/requestidlecallback/#start-an-idle-period-algorithm", "5.1")]
    public void A_request_made_by_an_idle_callback_waits_for_the_next_idle_period()
    {
        using var session = NewSession(out var html, out _);

        session.RunClassicScript("""
            var runs = 0;
            function again() {
                runs++;
                document.documentElement.setAttribute('data-runs', runs);
                requestIdleCallback(again);
            }
            requestIdleCallback(again);
            """, "<test>");

        Pump(session, frames: 1);
        html.GetAttribute("data-runs").Should().Be("1");
        Pump(session, frames: 2);
        html.GetAttribute("data-runs").Should().Be("3");

        // The load-time settle bounds work that reports itself this way with
        // its clock budget, so the page still settles.
        session.OnlyClockWorkPending.Should().BeTrue();
    }

    [SpecFact]
    [Spec("requestidlecallback", "https://w3c.github.io/requestidlecallback/#the-cancelidlecallback-method", "4.2")]
    public void CancelIdleCallback_removes_a_pending_request_and_ignores_an_unknown_handle()
    {
        using var session = NewSession(out var html, out _);

        session.RunClassicScript("""
            var cancelled = requestIdleCallback(function () { document.documentElement.setAttribute('data-cancelled', 'ran'); });
            requestIdleCallback(function () {
                cancelIdleCallback(later);
                document.documentElement.setAttribute('data-kept', 'ran');
            });
            var later = requestIdleCallback(function () { document.documentElement.setAttribute('data-later', 'ran'); });
            cancelIdleCallback(cancelled);
            cancelIdleCallback(123456);
            """, "<test>");
        Pump(session, frames: 1);

        html.GetAttribute("data-kept").Should().Be("ran");
        html.GetAttribute("data-cancelled").Should().BeNull();
        html.GetAttribute("data-later").Should().BeNull();
        session.PumpOnce().Should().BeFalse();
    }

    [SpecFact]
    [Spec("requestidlecallback", "https://w3c.github.io/requestidlecallback/#the-idledeadline-interface", "4.3")]
    public void The_idle_period_ends_when_the_next_timer_is_due()
    {
        using var session = NewSession(out var html, out _);

        // The frame runs at 50 ms and the timer is due at 70 ms.
        session.RunClassicScript("""
            setTimeout(function () {}, 70);
            requestIdleCallback(function (deadline) {
                var remaining = deadline.timeRemaining();
                document.documentElement.setAttribute('data-remaining', [deadline.didTimeout, remaining >= 0, remaining <= 20].join(','));
            });
            """, "<test>");
        Pump(session, frames: 1);

        html.GetAttribute("data-remaining").Should().Be("false,true,true");
    }

    [SpecFact]
    [Spec("requestidlecallback", "https://w3c.github.io/requestidlecallback/#invoke-idle-callback-timeout-algorithm", "5.3")]
    public void A_callback_that_gets_no_idle_period_runs_at_its_timeout_with_didTimeout_set()
    {
        using var session = NewSession(out var html, out _);

        // Every frame leaves a timer that is already due, so no frame has idle time.
        session.RunClassicScript("""
            function starve() { setTimeout(function () {}, 0); requestAnimationFrame(starve); }
            requestAnimationFrame(starve);
            requestIdleCallback(function (deadline) {
                document.documentElement.setAttribute('data-unbounded', 'ran');
            });
            requestIdleCallback(function (deadline) {
                document.documentElement.setAttribute('data-bounded', deadline.didTimeout + ':' + deadline.timeRemaining());
            }, { timeout: 100 });
            """, "<test>");

        Pump(session, frames: 1);
        html.GetAttribute("data-bounded").Should().BeNull();
        Pump(session, frames: 1);
        html.GetAttribute("data-bounded").Should().Be("true:0");
        html.GetAttribute("data-unbounded").Should().BeNull();
    }

    [SpecFact]
    [Spec("requestidlecallback", "https://w3c.github.io/requestidlecallback/#the-requestidlecallback-method", "4.1")]
    public void Idle_callback_methods_reject_missing_arguments_and_a_non_callable_callback()
    {
        using var session = NewSession(out var html, out _);

        session.RunClassicScript("""
            function attempt(call) {
                try { call(); return 'no-throw'; } catch (e) { return e.constructor.name; }
            }
            document.documentElement.setAttribute('data-thrown', [
                attempt(function () { requestIdleCallback(); }),
                attempt(function () { requestIdleCallback(5); }),
                attempt(function () { cancelIdleCallback(); }),
                attempt(function () { new IdleDeadline(); }),
                requestIdleCallback.length, cancelIdleCallback.length
            ].join(','));
            """, "<test>");

        html.GetAttribute("data-thrown").Should().Be("TypeError,TypeError,TypeError,TypeError,1,1");
        session.PumpOnce().Should().BeFalse();
    }

    [SpecFact]
    [Spec("requestidlecallback", "https://w3c.github.io/requestidlecallback/#invoke-idle-callbacks-algorithm", "5.2")]
    public void An_exception_in_an_idle_callback_is_reported_and_later_callbacks_still_run()
    {
        using var session = NewSession(out var html, out var errors);

        session.RunClassicScript("""
            requestIdleCallback(function () { throw new Error('boom'); });
            requestIdleCallback(function () { document.documentElement.setAttribute('data-after', 'ran'); });
            """, "<test>");
        Pump(session, frames: 1);

        errors.Should().ContainSingle(message => message.Contains("boom"));
        html.GetAttribute("data-after").Should().Be("ran");
    }

    /// <summary>Runs <paramref name="frames"/> clock-advancing pumps, draining the
    /// microtasks between them.</summary>
    private static void Pump(IScriptSession session, int frames)
    {
        for (var frame = 0; frame < frames; frame++)
        {
            session.DrainMicrotasks();
            session.PumpOnce().Should().BeTrue();
        }

        session.DrainMicrotasks();
    }

    private static IScriptSession NewSession(out Element html, out List<string> errors)
    {
        var doc = new Document();
        html = doc.CreateElement("html");
        doc.AppendChild(html);
        html.AppendChild(doc.CreateElement("body"));

        var url = global::Starling.Url.UrlParser.Parse("https://example.com/").Value!;

        static Task<ScriptSource?> Fetch(global::Starling.Url.Url url, CorsSettings cors, Starling.Net.Csp.RequestMetadata metadata, Starling.Net.Csp.CspList csp, Starling.Net.Fetch.ReferrerPolicy referrerPolicy, Starling.Net.LocalFileGuard localFiles, CancellationToken ct)
            => Task.FromResult<ScriptSource?>(null);

        var options = new ScriptSessionOptions(
            Document: doc,
            BaseUrl: url,
            Fetcher: Fetch,
            Http: new global::Starling.Net.StarlingHttpClient(),
            LayoutHost: null,
            LoggerFactory: NullLoggerFactory.Instance)
        {
            CanvasHost = null,
            Clock = LoopClock.Stepped,
            WorkQueued = null,
            WindowState = WindowState.Create(url.ToString()),
            DevicePixelRatio = 1,
        };

        var session = new StarlingScriptEngineFactory(Starling.Js.Parse.ParsedSourceCache.Shared).CreateSession(options);
        var captured = new List<string>();
        session.ConsoleSink = (level, message) =>
        {
            if (level == ConsoleLevel.Error)
            {
                captured.Add(message);
            }
        };
        errors = captured;
        return session;
    }
}
