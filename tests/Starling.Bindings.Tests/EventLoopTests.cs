// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Dom.Events;
using Starling.Spec;

namespace Starling.Bindings.Tests;

/// <summary>
/// The HTML event loop as a page script sees it, driven through a script
/// session. Each <c>PumpOnce</c> without microtasks to drain advances the
/// simulated clock by 50 ms.
/// </summary>
[TestClass]
public sealed class EventLoopTests
{
    private const string CleanUpAfterRunningScript = "https://html.spec.whatwg.org/multipage/webappapis.html#clean-up-after-running-script";
    private const string TimerSteps = "https://html.spec.whatwg.org/multipage/timers-and-user-prompts.html#timer-initialisation-steps";

    [SpecFact]
    [Spec("html", CleanUpAfterRunningScript, "8.1.4.4")]
    public void Microtasks_run_between_listeners_of_a_host_dispatched_event_but_not_a_script_dispatched_one()
    {
        using var page = new SessionPage();
        page.Run("""
            document.body.addEventListener('ping', function () {
                Promise.resolve().then(function () { log('micro'); });
                log('first');
            });
            document.body.addEventListener('ping', function () { log('second'); });
            """);

        page.Session.DispatchEvent(page.Document.Body!, new Event("ping"));
        page.Log.Should().Equal("first", "micro", "second");

        page.Run("document.body.dispatchEvent(new Event('ping')); log('end');");
        page.Log.Skip(3).Should().Equal("first", "second", "end", "micro");
    }

    [TestMethod]
    public void A_canceled_host_stops_an_event_listener_without_reporting_an_error()
    {
        using var abort = new CancellationTokenSource();
        using var page = new SessionPage(abort.Token);
        page.Run("document.body.addEventListener('ping', function () { while (true) {} });");
        abort.Cancel();

        var dispatch = () => page.Session.DispatchEvent(page.Document.Body!, new Event("ping"));

        dispatch.Should().Throw<OperationCanceledException>();
        page.Errors.Should().BeEmpty();
    }

    [TestMethod]
    public void A_canceled_host_stops_an_inserted_script_event_handler_without_reporting_an_error()
    {
        using var abort = new CancellationTokenSource();
        using var page = new SessionPage(abort.Token);
        page.Run("""
            var s = document.createElement('script');
            s.onerror = function () { while (true) {} };
            s.src = 'missing.js';
            document.head.appendChild(s);
            """);
        abort.Cancel();

        var pump = () => page.Session.PumpOnce();

        pump.Should().Throw<OperationCanceledException>();
        page.Errors.Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", TimerSteps, "8.6")]
    public void An_endless_zero_delay_timer_chain_returns_control_after_each_pump()
    {
        using var page = new SessionPage();

        page.Run("""
            var hops = 0;
            setTimeout(function hop() { hops++; if (hops < 100000) setTimeout(hop, 0); }, 0);
            """);
        page.Session.PumpOnce().Should().BeTrue();
        page.Run("log(hops)");

        // At most six unclamped hops, then one every 4 ms of the 50 ms step. Real time that a hop's script
        // takes also passes on the clock, so it moves the next hop later.
        int.Parse(page.Log.Single(), System.Globalization.CultureInfo.InvariantCulture).Should().BeInRange(7, 18);
    }

    [SpecFact]
    [Spec("html", TimerSteps, "8.6")]
    public void An_endless_zero_delay_interval_returns_control_after_each_pump()
    {
        using var page = new SessionPage();

        page.Run("""
            var ticks = 0;
            var id = setInterval(function () { ticks++; if (ticks >= 100000) clearInterval(id); }, 0);
            """);
        page.Session.PumpOnce().Should().BeTrue();
        page.Run("log(ticks)");

        int.Parse(page.Log.Single(), System.Globalization.CultureInfo.InvariantCulture).Should().BeInRange(7, 18);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#perform-a-microtask-checkpoint", "8.1.7.3")]
    public void An_endless_promise_chain_stops_at_the_checkpoint_budget_and_resumes_on_the_next_pump()
    {
        using var page = new SessionPage();

        page.Run("""
            var jobs = 0;
            (function next() { jobs++; if (jobs < 300000) Promise.resolve().then(next); })();
            """);
        page.Run("log(jobs)");
        var pumped = page.Session.PumpOnce();
        page.Run("log(jobs)");

        page.Log.Should().Equal("100001", "300000");
        pumped.Should().BeTrue();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#perform-a-microtask-checkpoint", "8.1.7.3")]
    public void A_long_queueMicrotask_chain_runs_in_one_checkpoint_without_nesting()
    {
        using var page = new SessionPage();

        page.Run("""
            var count = 0;
            (function next() { count++; if (count < 20000) queueMicrotask(next); })();
            """);
        page.Run("log(count)");

        page.Log.Should().Equal("20000");
        page.Errors.Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#perform-a-microtask-checkpoint", "8.1.7.3")]
    public void A_rejection_handled_later_in_the_same_checkpoint_is_not_reported()
    {
        using var page = new SessionPage();

        page.Run("""
            setTimeout(function () {
                var p = Promise.reject(new Error('late'));
                queueMicrotask(function () {});
                queueMicrotask(function () { p.catch(function () { log('caught'); }); });
            }, 0);
            setTimeout('break', 0);
            setTimeout('let a; let a;', 0);
            """);
        page.PumpUntilIdle();

        page.Log.Should().Equal("caught");
        page.Errors.Should().HaveCount(2).And.OnlyContain(error => error.Contains("SyntaxError"));
    }

    [SpecFact]
    [Spec("html", TimerSteps, "8.6")]
    public void Elapsed_time_measured_across_a_timer_is_at_least_its_delay_on_every_clock()
    {
        using var page = new SessionPage();

        page.Run("""
            var start = performance.now(), wall = Date.now();
            setTimeout(function () {
                log((performance.now() - start >= 120) + ':' + (Date.now() - wall >= 120));
                requestAnimationFrame(function (stamp) { log((stamp <= performance.now()) + ':' + (stamp >= start + 120)); });
            }, 120);
            """);
        page.PumpUntilIdle();

        page.Log.Should().Equal("true:true", "true:true");
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#dom-abortsignal-timeout", "3.2")]
    public void AbortSignal_timeout_fires_even_when_the_page_replaces_setTimeout()
    {
        using var page = new SessionPage();

        page.Run("""
            globalThis.setTimeout = function () { log('page setTimeout'); return 0; };
            var signal = AbortSignal.timeout(10);
            signal.onabort = function () { log(signal.reason.name); };
            """);
        page.PumpUntilIdle();

        page.Log.Should().Equal("TimeoutError");
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#dom-abortsignal-timeout", "3.2")]
    public void AbortSignal_timeout_enforces_the_range_of_its_argument()
    {
        using var page = new SessionPage();

        page.Run("""
            [-1, NaN, Infinity, 2 ** 53].forEach(function (ms) {
                try { AbortSignal.timeout(ms); log('no throw'); } catch (e) { log(e.name); }
            });
            """);

        page.Log.Should().Equal("TypeError", "TypeError", "TypeError", "TypeError");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#unloading-document-cleanup-steps", "7.6.3")]
    public void Timers_of_a_discarded_document_never_fire()
    {
        using var page = new SessionPage();
        page.Run("setTimeout(function () { log('fired'); }, 10); requestAnimationFrame(function () { log('frame'); });");

        page.Session.Dispose();
        page.Session.PumpOnce().Should().BeFalse();

        page.Log.Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", TimerSteps, "8.6")]
    public void A_throwing_timer_is_reported_as_an_error_event_and_other_timers_still_fire()
    {
        using var page = new SessionPage();

        page.Run("""
            addEventListener('error', function (e) { log('error:' + e.error.name); e.preventDefault(); });
            setTimeout(function () { throw new RangeError('boom'); }, 0);
            setTimeout('(', 0);
            setTimeout(function () { log('next'); }, 0);
            """);
        page.PumpUntilIdle();

        page.Log.Should().Equal("error:RangeError", "error:SyntaxError", "next");
        page.Errors.Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#dom-reporterror", "8.1.4.6")]
    public void ReportError_fires_an_error_event_without_throwing()
    {
        using var page = new SessionPage();

        page.Run("""
            addEventListener('error', function (e) { log(e.error.message + ':' + e.message); e.preventDefault(); });
            reportError(new Error('reported'));
            log('after');
            """);

        page.Log.Should().Equal("reported:Uncaught Error: reported", "after");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/imagebitmap-and-animations.html#run-the-animation-frame-callbacks", "8.10")]
    public void Animation_frame_callbacks_share_a_timestamp_and_defer_new_requests_to_the_next_frame()
    {
        using var page = new SessionPage();

        page.Run("""
            var stamps = [];
            requestAnimationFrame(function (a) {
                stamps.push(a);
                requestAnimationFrame(function (c) { log((c > a) + ':' + (stamps.length === 2)); });
            });
            var cancelled = 0;
            requestAnimationFrame(function (b) { stamps.push(b); cancelAnimationFrame(cancelled); log(stamps[0] === b); });
            cancelled = requestAnimationFrame(function () { log('cancelled ran'); });
            """);
        page.Session.PumpOnce();
        page.Log.Should().Equal("true");
        page.Session.PumpOnce();
        page.Log.Should().Equal("true", "true:true");
    }
}
