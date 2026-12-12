// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Bindings.Tests;

/// <summary><c>EventSource</c> against a loopback server in the test process.</summary>
[TestClass]
public sealed class EventSourceTests
{
    private const string Spec = "html";
    private const string InterfaceUrl = "https://html.spec.whatwg.org/multipage/server-sent-events.html#the-eventsource-interface";
    private const string InterfaceSection = "The EventSource interface";
    private const string ProcessingUrl = "https://html.spec.whatwg.org/multipage/server-sent-events.html#sse-processing-model";
    private const string ProcessingSection = "Processing model";
    private const string DispatchUrl = "https://html.spec.whatwg.org/multipage/server-sent-events.html#dispatchMessage";
    private const string DispatchSection = "Interpreting an event stream";

    [SpecFact]
    [Spec(Spec, InterfaceUrl, InterfaceSection)]
    public async Task Constructor_resolves_the_url_and_reads_with_credentials()
    {
        await using var server = await LocalServer.Start(ctx => { ctx.Response.StatusCode = 204; });
        using var page = new LoopbackPage(server.BaseUrl + "/app/page.html");
        page.Run("""
            var a = new EventSource('stream?x=1');
            var b = new EventSource('/s', { withCredentials: true });
            var bad = 'none', plain = 'none';
            try { new EventSource('http://[::1'); } catch (e) { bad = e.name; }
            try { EventSource('/s'); } catch (e) { plain = e.constructor.name; }
            log([a.url === location.origin + '/app/stream?x=1', a.withCredentials, b.withCredentials, a.readyState,
                 EventSource.CONNECTING, EventSource.OPEN, EventSource.CLOSED, EventSource.length, bad, plain,
                 Object.getPrototypeOf(EventSource.prototype) === EventTarget.prototype,
                 typeof Object.getOwnPropertyDescriptor(EventSource.prototype, 'onmessage').get].join('|'));
            a.close(); b.close();
            log(a.readyState);
            """);

        page.Log.Should().Equal("true|false|true|0|0|1|2|1|SyntaxError|TypeError|true|function", "2");
    }

    [SpecFact]
    [Spec(Spec, DispatchUrl, DispatchSection)]
    public async Task Stream_events_arrive_as_message_events_with_type_id_and_origin()
    {
        string? accept = null;
        await using var server = await LocalServer.Start(async ctx =>
        {
            accept = ctx.Request.Headers["Accept"];
            await WriteStreamAsync(ctx, ": hello\n\ndata: one\nid: 1\n\nevent: add\ndata: two\ndata: lines\n\n");
            await Task.Delay(5000);
        });
        using var page = new LoopbackPage(server.BaseUrl + "/");
        page.Run("""
            var es = new EventSource('/events');
            es.onopen = function (e) { log(['open', es.readyState, e.isTrusted].join(',')); };
            es.onmessage = function (e) {
                log(['message', e instanceof MessageEvent, e.data, e.lastEventId, e.origin === location.origin, e.target === es].join(','));
            };
            es.addEventListener('add', function (e) { log(['add', e.data.replace('\n', '+'), e.lastEventId].join(',')); });
            """);

        await page.PumpUntilLogged(3);
        page.Run("es.close();");

        page.Log.Should().Equal("open,1,true", "message,true,one,1,true,true", "add,two+lines,1");
        accept.Should().Be("text/event-stream");
    }

    [SpecFact]
    [Spec(Spec, ProcessingUrl, ProcessingSection)]
    public async Task End_of_stream_reconnects_after_retry_with_last_event_id()
    {
        var requests = new ConcurrentQueue<string?>();
        await using var server = await LocalServer.Start(async ctx =>
        {
            requests.Enqueue(ctx.Request.Headers["Last-Event-ID"]);
            if (requests.Count == 1)
            {
                await WriteStreamAsync(ctx, "retry: 50\nid: 42\ndata: a\n\nid: 43\ndata: lost");
                return;
            }

            await WriteStreamAsync(ctx, "data: b\n\n");
            await Task.Delay(5000);
        });
        using var page = new LoopbackPage(server.BaseUrl + "/");
        page.Run("""
            var es = new EventSource('/events');
            es.onopen = function () { log('open'); };
            es.onerror = function () { log('error,' + es.readyState); };
            es.onmessage = function (e) { log(['message', e.data, e.lastEventId].join(',')); };
            """);

        await page.PumpUntilLogged(5);
        page.Run("es.close();");

        page.Log.Should().Equal("open", "message,a,42", "error,0", "open", "message,b,42");
        requests.Should().Equal(null, "42");
    }

    [SpecFact]
    [Spec(Spec, ProcessingUrl, ProcessingSection)]
    [DataRow(204, "text/event-stream")]
    [DataRow(500, "text/event-stream")]
    [DataRow(200, "text/plain")]
    [DataRow(200, "text/event-streams")]
    public async Task Wrong_status_or_content_type_fails_without_reconnecting(int status, string type)
    {
        var count = 0;
        await using var server = await LocalServer.Start(async ctx =>
        {
            Interlocked.Increment(ref count);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = type;
            await ctx.Response.OutputStream.WriteAsync("data: x\n\n"u8.ToArray());
        });
        using var page = new LoopbackPage(server.BaseUrl + "/");
        page.Run("""
            var es = new EventSource('/events');
            es.onopen = function () { log('open'); };
            es.onmessage = function () { log('message'); };
            es.onerror = function () { log('error,' + es.readyState); };
            """);

        await page.PumpUntilLogged(1);
        await page.PumpFor(300);

        page.Log.Should().Equal("error,2");
        count.Should().Be(1);
    }

    [SpecFact]
    [Spec(Spec, ProcessingUrl, ProcessingSection)]
    public async Task Content_type_parameters_and_case_are_accepted()
    {
        await using var server = await LocalServer.Start(async ctx =>
        {
            ctx.Response.ContentType = "Text/Event-Stream; charset=utf-8";
            await WriteStreamAsync(ctx, "data: ok\n\n", contentType: null);
            await Task.Delay(5000);
        });
        using var page = new LoopbackPage(server.BaseUrl + "/");
        page.Run("""
            var es = new EventSource('/events');
            es.onmessage = function (e) { log(e.data); es.close(); };
            """);

        await page.PumpUntilLogged(1);

        page.Log.Should().Equal("ok");
    }

    [SpecFact]
    [Spec(Spec, InterfaceUrl, InterfaceSection)]
    public async Task Close_stops_queued_events_and_reconnection()
    {
        var count = 0;
        await using var server = await LocalServer.Start(async ctx =>
        {
            Interlocked.Increment(ref count);
            await WriteStreamAsync(ctx, "retry: 10\ndata: 1\n\ndata: 2\n\ndata: 3\n\n");
        });
        using var page = new LoopbackPage(server.BaseUrl + "/");
        page.Run("""
            var es = new EventSource('/events');
            es.onmessage = function (e) { log(e.data); es.close(); };
            es.onerror = function () { log('error'); };
            """);

        await page.PumpUntilLogged(1);
        await page.PumpFor(300);

        page.Log.Should().Equal("1");
        count.Should().Be(1);
    }

    [SpecFact]
    [Spec(Spec, ProcessingUrl, ProcessingSection)]
    public async Task Redirect_is_followed_and_origin_is_the_final_url()
    {
        await using var target = await LocalServer.Start(async ctx =>
        {
            ctx.Response.Headers["Access-Control-Allow-Origin"] = ctx.Request.Headers["Origin"];
            await WriteStreamAsync(ctx, "data: moved\n\n");
            await Task.Delay(5000);
        });
        await using var server = await LocalServer.Start(ctx =>
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers["Location"] = target.BaseUrl + "/final";
        });
        using var page = new LoopbackPage(server.BaseUrl + "/");
        page.Run("""
            var es = new EventSource('/start');
            es.onmessage = function (e) { log([e.data, e.origin].join(',')); es.close(); };
            es.onerror = function () { log('error'); };
            """);

        await page.PumpUntilLogged(1);

        page.Log.Should().Equal("moved," + target.BaseUrl);
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#cors-check", "CORS check")]
    [DataRow(null, null, false, "error,2")]
    [DataRow("origin", null, false, "message")]
    [DataRow("*", null, false, "message")]
    [DataRow("*", "true", true, "error,2")]
    [DataRow("origin", null, true, "error,2")]
    [DataRow("origin", "true", true, "message")]
    public async Task Cross_origin_stream_requires_cors_headers(string? allowOrigin, string? allowCredentials, bool withCredentials, string expected)
    {
        var seen = new ConcurrentDictionary<string, string?>();
        await using var other = await LocalServer.Start(async ctx =>
        {
            seen["Origin"] = ctx.Request.Headers["Origin"];
            seen["Cookie"] = ctx.Request.Headers["Cookie"];
            if (allowOrigin is not null)
            {
                ctx.Response.Headers["Access-Control-Allow-Origin"] = allowOrigin == "origin" ? ctx.Request.Headers["Origin"] : allowOrigin;
            }

            if (allowCredentials is not null)
            {
                ctx.Response.Headers["Access-Control-Allow-Credentials"] = allowCredentials;
            }

            await WriteStreamAsync(ctx, "data: x\n\n");
            await Task.Delay(5000);
        });
        await using var server = await LocalServer.Start(_ => { });
        using var page = new LoopbackPage(server.BaseUrl + "/");
        page.Http.CookieJar!.StoreFromHeaders(Url.UrlParser.Parse(other.BaseUrl + "/").Value, ["other=1; Path=/"]);
        page.Run($$"""
            var es = new EventSource('{{other.BaseUrl}}/events', { withCredentials: {{(withCredentials ? "true" : "false")}} });
            es.onmessage = function () { log('message'); es.close(); };
            es.onerror = function () { log('error,' + es.readyState); };
            """);

        await page.PumpUntilLogged(1);

        page.Log.Should().Equal(expected);
        seen["Origin"].Should().Be(server.BaseUrl);
        seen["Cookie"].Should().Be(withCredentials ? "other=1" : null);
    }

    [SpecFact]
    [Spec(Spec, ProcessingUrl, ProcessingSection)]
    public async Task Same_origin_stream_sends_cookies_and_no_origin_header()
    {
        var seen = new ConcurrentDictionary<string, string?>();
        await using var server = await LocalServer.Start(async ctx =>
        {
            seen["Origin"] = ctx.Request.Headers["Origin"];
            seen["Cookie"] = ctx.Request.Headers["Cookie"];
            await WriteStreamAsync(ctx, "data: x\n\n");
            await Task.Delay(5000);
        });
        using var page = new LoopbackPage(server.BaseUrl + "/");
        page.Run("""
            document.cookie = 'sid=7; path=/';
            var es = new EventSource('/events');
            es.onmessage = function () { log('message'); es.close(); };
            """);

        await page.PumpUntilLogged(1);

        seen["Origin"].Should().BeNull();
        seen["Cookie"].Should().Be("sid=7");
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#http-redirect-fetch", "HTTP-redirect fetch")]
    [DataRow("page", "error,2")]
    [DataRow("null", "message")]
    [DataRow("*", "message")]
    public async Task Redirect_between_two_other_origins_makes_the_request_origin_opaque(string allowOrigin, string expected)
    {
        var origins = new ConcurrentDictionary<string, string?>();
        await using var page = await LocalServer.Start(_ => { });
        await using var final = await LocalServer.Start(async ctx =>
        {
            origins["final"] = ctx.Request.Headers["Origin"];
            ctx.Response.Headers["Access-Control-Allow-Origin"] = allowOrigin == "page" ? page.BaseUrl : allowOrigin;
            await WriteStreamAsync(ctx, "data: x\n\n");
            await Task.Delay(5000);
        });
        await using var first = await LocalServer.Start(ctx =>
        {
            origins["first"] = ctx.Request.Headers["Origin"];
            ctx.Response.StatusCode = 307;
            ctx.Response.Headers["Location"] = final.BaseUrl + "/events";
            ctx.Response.Headers["Access-Control-Allow-Origin"] = page.BaseUrl;
        });
        using var session = new LoopbackPage(page.BaseUrl + "/");
        session.Run($$"""
            var es = new EventSource('{{first.BaseUrl}}/start');
            es.onmessage = function () { log('message'); es.close(); };
            es.onerror = function () { log('error,' + es.readyState); };
            """);

        await session.PumpUntilLogged(1);

        session.Log.Should().Equal(expected);
        origins["first"].Should().Be(page.BaseUrl);
        origins["final"].Should().Be("null");
    }

    [TestMethod]
    public async Task Disposing_the_session_stops_reconnection()
    {
        var count = 0;
        await using var server = await LocalServer.Start(async ctx =>
        {
            Interlocked.Increment(ref count);
            await WriteStreamAsync(ctx, "retry: 20\ndata: x\n\n");
        });
        var page = new LoopbackPage(server.BaseUrl + "/");
        page.Run("""
            var es = new EventSource('/events');
            es.onmessage = function () { log('message'); };
            """);
        await page.PumpUntilLogged(1);

        page.Session.Dispose();
        var atDispose = Volatile.Read(ref count);
        await Task.Delay(300);
        page.Http.Dispose();

        Volatile.Read(ref count).Should().BeLessThanOrEqualTo(atDispose + 1);
    }

    [TestMethod]
    public async Task Open_stream_does_not_keep_the_session_busy()
    {
        var send = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await LocalServer.Start(async ctx =>
        {
            await send.Task;
            await WriteStreamAsync(ctx, "data: x\n\n");
            await close.Task;
        });
        using var page = new LoopbackPage(server.BaseUrl + "/");
        try
        {
            page.Run("""
                var es = new EventSource('/events');
                es.onmessage = function () { log('message'); };
                """);
            page.Session.HasPendingHostAsyncWork.Should().BeTrue();

            send.SetResult();
            await page.PumpUntilLogged(1);

            page.Session.HasPendingHostAsyncWork.Should().BeFalse();
            page.Session.PumpOnce().Should().BeFalse();
        }
        finally
        {
            send.TrySetResult();
            close.SetResult();
        }
    }

    private static async Task WriteStreamAsync(HttpListenerContext ctx, string body, string? contentType = "text/event-stream")
    {
        if (contentType is not null)
        {
            ctx.Response.ContentType = contentType;
        }

        ctx.Response.SendChunked = true;
        await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
        await ctx.Response.OutputStream.FlushAsync();
    }
}
