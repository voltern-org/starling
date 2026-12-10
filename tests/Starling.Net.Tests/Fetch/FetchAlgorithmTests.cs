// SPDX-License-Identifier: Apache-2.0
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Starling.Common;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Starling.Net.Http.Cookies;
using Starling.Spec;
using UrlParser = global::Starling.Url.UrlParser;

namespace Starling.Net.Tests.Fetch;

/// <summary><see cref="StarlingHttpClient.FetchAsync"/> across two loopback origins.</summary>
[TestClass]
public sealed class FetchAlgorithmTests
{
    private const string Spec = "fetch";
    private const string MainFetch = "https://fetch.spec.whatwg.org/#main-fetch";
    private const string MainFetchSection = "Main fetch";
    private const string HttpFetch = "https://fetch.spec.whatwg.org/#http-fetch";
    private const string HttpFetchSection = "HTTP fetch";
    private const string Redirect = "https://fetch.spec.whatwg.org/#http-redirect-fetch";
    private const string RedirectSection = "HTTP-redirect fetch";
    private const string Preflight = "https://fetch.spec.whatwg.org/#cors-preflight-fetch";
    private const string PreflightSection = "CORS-preflight fetch";
    private const string Filtered = "https://fetch.spec.whatwg.org/#concept-filtered-response";
    private const string FilteredSection = "Responses";

    private const string PageOrigin = "http://127.0.0.1:1";

    [SpecFact]
    [Spec(Spec, HttpFetch, HttpFetchSection)]
    public async Task A_cross_origin_response_without_allow_origin_is_blocked()
    {
        await using var other = FetchServer.Start(ctx => Write(ctx, "secret"));
        using var client = new StarlingHttpClient();

        var result = await client.FetchAsync(Request(other.Origin + "/data"), CancellationToken.None);

        result.IsErr.Should().BeTrue();
        result.Error.Kind.Should().Be(FetchFailureKind.Blocked);
        other.Requests.Single().Headers["Origin"].Should().Be(PageOrigin);
    }

    [SpecFact]
    [Spec(Spec, Filtered, FilteredSection)]
    public async Task A_cors_response_exposes_only_safelisted_and_exposed_headers()
    {
        await using var other = FetchServer.Start(ctx =>
        {
            ctx.Response.Headers["Access-Control-Allow-Origin"] = "*";
            ctx.Response.Headers["Access-Control-Expose-Headers"] = "X-Shown, Set-Cookie";
            ctx.Response.Headers["X-Shown"] = "1";
            ctx.Response.Headers["X-Hidden"] = "2";
            ctx.Response.Headers["Set-Cookie"] = "a=1";
            Write(ctx, "ok");
        });
        using var client = new StarlingHttpClient();

        await using var response = (await client.FetchAsync(Request(other.Origin + "/data"), CancellationToken.None)).Value;

        response.Type.Should().Be(ResponseType.Cors);
        response.Status.Should().Be(200);
        response.Headers.Get("X-Shown").Should().Be("1");
        response.Headers.Get("Content-Type").Should().Be("text/plain");
        response.Headers.Contains("X-Hidden").Should().BeFalse();
        response.Headers.Contains("Set-Cookie").Should().BeFalse();
        (await ReadAsync(response)).Should().Be("ok");
    }

    [SpecFact]
    [Spec(Spec, Filtered, FilteredSection)]
    public async Task Wildcard_expose_headers_exposes_all_but_set_cookie_without_credentials_only()
    {
        await using var other = FetchServer.Start(ctx =>
        {
            ctx.Response.Headers["Access-Control-Allow-Origin"] = ctx.Request.Headers["Origin"];
            ctx.Response.Headers["Access-Control-Allow-Credentials"] = "true";
            ctx.Response.Headers["Access-Control-Expose-Headers"] = "*";
            ctx.Response.Headers["X-Any"] = "1";
        });
        using var client = new StarlingHttpClient();

        await using var plain = (await client.FetchAsync(Request(other.Origin + "/"), CancellationToken.None)).Value;
        await using var credentialed = (await client.FetchAsync(
            Request(other.Origin + "/") with { Credentials = RequestCredentials.Include }, CancellationToken.None)).Value;

        plain.Headers.Get("X-Any").Should().Be("1");
        credentialed.Headers.Contains("X-Any").Should().BeFalse();
    }

    [SpecFact]
    [Spec(Spec, Filtered, FilteredSection)]
    public async Task A_same_origin_response_is_basic_without_set_cookie()
    {
        await using var server = FetchServer.Start(ctx =>
        {
            ctx.Response.Headers["Set-Cookie"] = "a=1";
            ctx.Response.Headers["X-Any"] = "1";
        });
        using var client = new StarlingHttpClient();

        await using var response = (await client.FetchAsync(Request(server.Origin + "/", origin: server.Origin), CancellationToken.None)).Value;

        response.Type.Should().Be(ResponseType.Basic);
        response.Headers.Get("X-Any").Should().Be("1");
        response.Headers.Contains("Set-Cookie").Should().BeFalse();
        server.Requests.Single().Headers["Origin"].Should().BeNull();
    }

    [SpecFact]
    [Spec(Spec, MainFetch, MainFetchSection)]
    public async Task A_no_cors_response_is_opaque()
    {
        await using var other = FetchServer.Start(ctx =>
        {
            ctx.Response.Headers["X-Any"] = "1";
            Write(ctx, "secret");
        });
        using var client = new StarlingHttpClient();

        await using var response = (await client.FetchAsync(Request(other.Origin + "/") with { Mode = RequestMode.NoCors },
            CancellationToken.None)).Value;
        var redirectError = await client.FetchAsync(
            Request(other.Origin + "/") with { Mode = RequestMode.NoCors, Redirect = RequestRedirect.Error }, CancellationToken.None);

        response.Type.Should().Be(ResponseType.Opaque);
        response.Status.Should().Be(0);
        response.StatusText.Should().BeEmpty();
        response.Headers.Count.Should().Be(0);
        response.Body.Should().BeNull();
        response.UrlList.Should().BeEmpty();
        redirectError.IsErr.Should().BeTrue();
    }

    [SpecFact]
    [Spec(Spec, MainFetch, MainFetchSection)]
    public async Task Same_origin_mode_refuses_a_cross_origin_url()
    {
        await using var other = FetchServer.Start(_ => { });
        using var client = new StarlingHttpClient();

        var result = await client.FetchAsync(Request(other.Origin + "/") with { Mode = RequestMode.SameOrigin }, CancellationToken.None);

        result.Error.Kind.Should().Be(FetchFailureKind.Blocked);
        other.Requests.Should().BeEmpty();
    }

    [SpecFact]
    [Spec(Spec, "https://fetch.spec.whatwg.org/#concept-request-credentials-mode", "Requests")]
    [DataRow(RequestCredentials.Omit, false, null, null)]
    [DataRow(RequestCredentials.SameOrigin, false, null, null)]
    [DataRow(RequestCredentials.Include, false, "other=1", "set=2")]
    [DataRow(RequestCredentials.Omit, true, null, null)]
    [DataRow(RequestCredentials.SameOrigin, true, "other=1", "set=2")]
    public async Task Credentials_mode_decides_whether_cookies_are_sent_and_stored(
        RequestCredentials credentials, bool sameOrigin, string? sent, string? stored)
    {
        await using var server = FetchServer.Start(ctx =>
        {
            ctx.Response.Headers["Access-Control-Allow-Origin"] = ctx.Request.Headers["Origin"];
            ctx.Response.Headers["Access-Control-Allow-Credentials"] = "true";
            ctx.Response.Headers["Set-Cookie"] = "set=2; Path=/";
        });
        var jar = new CookieJar();
        var url = UrlParser.Parse(server.Origin + "/").Value;
        jar.StoreFromHeaders(url, ["other=1; Path=/"]);
        using var client = new StarlingHttpClient(new StarlingHttpClientOptions { CookieJar = jar });

        await using var response = (await client.FetchAsync(
            Request(server.Origin + "/", origin: sameOrigin ? server.Origin : PageOrigin) with { Credentials = credentials },
            CancellationToken.None)).Value;

        server.Requests.Single().Headers["Cookie"].Should().Be(sent);
        var cookies = jar.BuildCookieHeader(url);
        if (stored is null)
        {
            cookies.Should().Be("other=1");
        }
        else
        {
            cookies.Should().Contain(stored);
        }
    }

    [SpecFact]
    [Spec(Spec, Redirect, RedirectSection)]
    public async Task Redirects_are_followed_and_recorded_in_the_url_list()
    {
        await using var server = FetchServer.Start(ctx =>
        {
            if (ctx.Request.Url!.AbsolutePath == "/final")
            {
                Write(ctx, "done");
                return;
            }

            ctx.Response.StatusCode = 301;
            ctx.Response.Headers["Location"] = "/final";
        });
        using var client = new StarlingHttpClient();

        await using var response = (await client.FetchAsync(Request(server.Origin + "/start#frag", origin: server.Origin),
            CancellationToken.None)).Value;

        response.Status.Should().Be(200);
        response.Redirected.Should().BeTrue();
        response.UrlList.Select(u => u.ToString()).Should().Equal(server.Origin + "/start#frag", server.Origin + "/final#frag");
        (await ReadAsync(response)).Should().Be("done");
    }

    [SpecFact]
    [Spec(Spec, Redirect, RedirectSection)]
    [DataRow(301, "POST", "GET", "")]
    [DataRow(302, "POST", "GET", "")]
    [DataRow(303, "PUT", "GET", "")]
    [DataRow(303, "HEAD", "HEAD", "")]
    [DataRow(307, "POST", "POST", "body")]
    [DataRow(308, "PUT", "PUT", "body")]
    [DataRow(302, "PUT", "PUT", "body")]
    public async Task Redirect_status_decides_the_method_and_body_of_the_next_hop(int status, string method, string nextMethod, string nextBody)
    {
        string? receivedBody = null;
        string? receivedType = null;
        await using var server = FetchServer.Start(ctx =>
        {
            if (ctx.Request.Url!.AbsolutePath == "/next")
            {
                receivedType = ctx.Request.Headers["Content-Type"];
                using var reader = new StreamReader(ctx.Request.InputStream);
                receivedBody = reader.ReadToEnd();
                return;
            }

            ctx.Response.StatusCode = status;
            ctx.Response.Headers["Location"] = "/next";
        });
        using var client = new StarlingHttpClient();
        var headers = new HttpHeaders();
        headers.Set("Content-Type", "text/plain");
        var request = Request(server.Origin + "/", origin: server.Origin) with
        {
            Method = method,
            Headers = headers,
            Body = method == "HEAD" ? null : Encoding.UTF8.GetBytes("body"),
        };

        await using var response = (await client.FetchAsync(request, CancellationToken.None)).Value;

        server.Requests.Last().Method.Should().Be(nextMethod);
        receivedBody.Should().Be(nextBody);
        receivedType.Should().Be(nextBody.Length > 0 ? "text/plain" : null);
    }

    [SpecFact]
    [Spec(Spec, Redirect, RedirectSection)]
    public async Task A_cross_origin_redirect_drops_authorization()
    {
        await using var other = FetchServer.Start(ctx => ctx.Response.Headers["Access-Control-Allow-Origin"] = "*");
        await using var server = FetchServer.Start(ctx =>
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers["Location"] = other.Origin + "/";
        });
        using var client = new StarlingHttpClient();
        var headers = new HttpHeaders();
        headers.Set("Authorization", "Bearer x");

        await using var response = (await client.FetchAsync(
            Request(server.Origin + "/", origin: server.Origin) with { Headers = headers }, CancellationToken.None)).Value;

        server.Requests.Single().Headers["Authorization"].Should().Be("Bearer x");
        other.Requests.Single().Headers["Authorization"].Should().BeNull();
        response.Type.Should().Be(ResponseType.Cors);
    }

    [SpecFact]
    [Spec(Spec, Redirect, RedirectSection)]
    public async Task Redirect_mode_error_and_manual()
    {
        await using var server = FetchServer.Start(ctx =>
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers["Location"] = "/elsewhere";
        });
        using var client = new StarlingHttpClient();
        var request = Request(server.Origin + "/", origin: server.Origin);

        var error = await client.FetchAsync(request with { Redirect = RequestRedirect.Error }, CancellationToken.None);
        await using var manual = (await client.FetchAsync(request with { Redirect = RequestRedirect.Manual }, CancellationToken.None)).Value;

        error.Error.Kind.Should().Be(FetchFailureKind.Blocked);
        manual.Type.Should().Be(ResponseType.OpaqueRedirect);
        manual.Status.Should().Be(0);
        manual.Headers.Count.Should().Be(0);
        manual.Body.Should().BeNull();
        manual.Url!.ToString().Should().Be(server.Origin + "/");
        server.Requests.Should().HaveCount(2);
    }

    [SpecFact]
    [Spec(Spec, Redirect, RedirectSection)]
    [DataRow(20, true)]
    [DataRow(21, false)]
    public async Task At_most_twenty_redirects_are_followed(int redirects, bool succeeds)
    {
        await using var server = FetchServer.Start(ctx =>
        {
            var hop = int.Parse(ctx.Request.Url!.AbsolutePath.TrimStart('/'), System.Globalization.CultureInfo.InvariantCulture);
            if (hop < redirects)
            {
                ctx.Response.StatusCode = 307;
                ctx.Response.Headers["Location"] = "/" + (hop + 1);
            }
        });
        using var client = new StarlingHttpClient();

        var result = await client.FetchAsync(Request(server.Origin + "/0", origin: server.Origin), CancellationToken.None);

        result.IsOk.Should().Be(succeeds);
        if (succeeds)
        {
            result.Value.UrlList.Should().HaveCount(21);
            await result.Value.DisposeAsync();
        }
    }

    [SpecFact]
    [Spec(Spec, Redirect, RedirectSection)]
    public async Task A_redirect_to_a_url_with_credentials_is_refused_for_cors()
    {
        await using var other = FetchServer.Start(ctx => ctx.Response.Headers["Access-Control-Allow-Origin"] = "*");
        await using var server = FetchServer.Start(ctx =>
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers["Access-Control-Allow-Origin"] = "*";
            ctx.Response.Headers["Location"] = other.Origin.Replace("http://", "http://user:pass@", StringComparison.Ordinal) + "/";
        });
        using var client = new StarlingHttpClient();

        var result = await client.FetchAsync(Request(server.Origin + "/"), CancellationToken.None);

        result.Error.Kind.Should().Be(FetchFailureKind.Blocked);
        other.Requests.Should().BeEmpty();
    }

    [SpecFact]
    [Spec(Spec, Preflight, PreflightSection)]
    public async Task An_unsafe_request_is_preflighted_and_the_result_is_cached()
    {
        var time = new ManualTime();
        await using var other = FetchServer.Start(ctx =>
        {
            ctx.Response.Headers["Access-Control-Allow-Origin"] = PageOrigin;
            if (ctx.Request.HttpMethod == "OPTIONS")
            {
                ctx.Response.Headers["Access-Control-Allow-Methods"] = "PUT";
                ctx.Response.Headers["Access-Control-Allow-Headers"] = "x-one, X-Two";
                ctx.Response.Headers["Access-Control-Max-Age"] = "60";
            }
        });
        using var client = new StarlingHttpClient(new StarlingHttpClientOptions { TimeProvider = time });
        var headers = new HttpHeaders();
        headers.Set("X-Two", "2");
        headers.Set("X-One", "1");
        headers.Set("Content-Type", "text/plain");
        var request = Request(other.Origin + "/r") with { Method = "PUT", Headers = headers, Body = "x"u8.ToArray() };

        await (await client.FetchAsync(request, CancellationToken.None)).Value.DisposeAsync();
        await (await client.FetchAsync(request, CancellationToken.None)).Value.DisposeAsync();
        time.Advance(TimeSpan.FromSeconds(61));
        await (await client.FetchAsync(request, CancellationToken.None)).Value.DisposeAsync();

        other.Requests.Select(r => r.Method).Should().Equal("OPTIONS", "PUT", "PUT", "OPTIONS", "PUT");
        var preflight = other.Requests.First();
        preflight.Headers["Access-Control-Request-Method"].Should().Be("PUT");
        preflight.Headers["Access-Control-Request-Headers"].Should().Be("x-one,x-two");
        preflight.Headers["Origin"].Should().Be(PageOrigin);
        preflight.Headers["X-One"].Should().BeNull();
    }

    [SpecFact]
    [Spec(Spec, Preflight, PreflightSection)]
    public async Task One_opaque_origin_does_not_reuse_another_opaque_origin_preflight()
    {
        await using var other = FetchServer.Start(ctx =>
        {
            ctx.Response.Headers["Access-Control-Allow-Origin"] = "null";
            if (ctx.Request.HttpMethod == "OPTIONS")
            {
                ctx.Response.Headers["Access-Control-Allow-Methods"] = "PUT";
                ctx.Response.Headers["Access-Control-Max-Age"] = "60";
            }
        });
        using var client = new StarlingHttpClient();
        var first = Request(other.Origin + "/r") with { Method = "PUT", Origin = Starling.Url.Origin.NewOpaque() };
        var second = first with { Origin = Starling.Url.Origin.NewOpaque() };

        await (await client.FetchAsync(first, CancellationToken.None)).Value.DisposeAsync();
        await (await client.FetchAsync(second, CancellationToken.None)).Value.DisposeAsync();

        other.Requests.Select(r => r.Method).Should().Equal("OPTIONS", "PUT", "OPTIONS", "PUT");
        other.Requests.Select(r => r.Headers["Origin"]).Should().AllBe("null");
    }

    [SpecFact]
    [Spec(Spec, Preflight, PreflightSection)]
    [DataRow("PUT", "", "DELETE", "", false)]
    [DataRow("*", "", "DELETE", "", true)]
    [DataRow("", "", "POST", "", true)]
    [DataRow("", "x-a", "GET", "X-A", true)]
    [DataRow("", "", "GET", "X-A", false)]
    [DataRow("", "*", "GET", "X-A", true)]
    [DataRow("", "*", "GET", "Authorization", false)]
    [DataRow("", "authorization", "GET", "Authorization", true)]
    public async Task Preflight_allow_lists_decide_the_actual_request(string allowMethods, string allowHeaders, string method, string header, bool allowed)
    {
        await using var other = FetchServer.Start(ctx =>
        {
            ctx.Response.Headers["Access-Control-Allow-Origin"] = "*";
            if (ctx.Request.HttpMethod == "OPTIONS")
            {
                ctx.Response.Headers["Access-Control-Allow-Methods"] = allowMethods;
                ctx.Response.Headers["Access-Control-Allow-Headers"] = allowHeaders;
            }
        });
        using var client = new StarlingHttpClient();
        var headers = new HttpHeaders();
        if (header.Length > 0)
        {
            headers.Set(header, "v");
        }

        var unsafeMethod = !FetchHeaderRules.IsCorsSafelistedMethod(method);
        var request = Request(other.Origin + "/") with { Method = method, Headers = headers };
        if (!unsafeMethod && header.Length == 0)
        {
            headers.Set("X-Force", "1");
            allowHeaders += allowHeaders.Length > 0 ? ",x-force" : "x-force";
        }

        var result = await client.FetchAsync(request, CancellationToken.None);

        result.IsOk.Should().Be(allowed, result.IsErr ? result.Error.Message : "the request succeeded");
        other.Requests.Last().Method.Should().Be(allowed ? method : "OPTIONS");
        if (result.IsOk)
        {
            await result.Value.DisposeAsync();
        }
    }

    [SpecFact]
    [Spec(Spec, Preflight, PreflightSection)]
    public async Task A_preflight_must_have_an_ok_status_and_pass_the_cors_check()
    {
        await using var redirecting = FetchServer.Start(ctx =>
        {
            ctx.Response.Headers["Access-Control-Allow-Origin"] = "*";
            ctx.Response.Headers["Access-Control-Allow-Methods"] = "PUT";
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers["Location"] = "/";
        });
        await using var noCors = FetchServer.Start(ctx => ctx.Response.Headers["Access-Control-Allow-Methods"] = "PUT");
        using var client = new StarlingHttpClient();

        var first = await client.FetchAsync(Request(redirecting.Origin + "/") with { Method = "PUT" }, CancellationToken.None);
        var second = await client.FetchAsync(Request(noCors.Origin + "/") with { Method = "PUT" }, CancellationToken.None);

        first.Error.Kind.Should().Be(FetchFailureKind.Blocked);
        second.Error.Kind.Should().Be(FetchFailureKind.Blocked);
        redirecting.Requests.Select(r => r.Method).Should().Equal("OPTIONS");
        noCors.Requests.Select(r => r.Method).Should().Equal("OPTIONS");
    }

    [SpecFact]
    [Spec(Spec, Preflight, PreflightSection)]
    public async Task A_safe_request_sends_no_preflight()
    {
        await using var other = FetchServer.Start(ctx => ctx.Response.Headers["Access-Control-Allow-Origin"] = "*");
        using var client = new StarlingHttpClient();
        var headers = new HttpHeaders();
        headers.Set("Content-Type", "application/x-www-form-urlencoded;charset=UTF-8");
        headers.Set("Accept-Language", "en-US");

        await using var response = (await client.FetchAsync(
            Request(other.Origin + "/") with { Method = "POST", Headers = headers, Body = "a=1"u8.ToArray() }, CancellationToken.None)).Value;

        other.Requests.Select(r => r.Method).Should().Equal("POST");
    }

    [SpecFact]
    [Spec("referrer-policy", "https://w3c.github.io/webappsec-referrer-policy/#determine-requests-referrer", "Determine request's referrer")]
    public async Task The_referer_header_follows_the_default_policy_on_every_hop()
    {
        await using var other = FetchServer.Start(ctx => ctx.Response.Headers["Access-Control-Allow-Origin"] = "*");
        await using var server = FetchServer.Start(ctx =>
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers["Location"] = other.Origin + "/b";
        });
        using var client = new StarlingHttpClient();
        var referrer = UrlParser.Parse(server.Origin + "/page?q=1#f").Value;

        await using var response = (await client.FetchAsync(
            Request(server.Origin + "/a", origin: server.Origin) with { Referrer = referrer }, CancellationToken.None)).Value;

        server.Requests.Single().Headers["Referer"].Should().Be(server.Origin + "/page?q=1");
        other.Requests.Single().Headers["Referer"].Should().Be(server.Origin + "/");
    }

    [SpecFact]
    [Spec("sri", "https://w3c.github.io/webappsec-subresource-integrity/#does-response-match-metadatalist", "Does response match metadataList")]
    public async Task Integrity_metadata_blocks_a_body_that_does_not_match()
    {
        await using var server = FetchServer.Start(ctx => Write(ctx, "payload"));
        using var client = new StarlingHttpClient();
        var digest = "sha384-" + Convert.ToBase64String(SHA384.HashData("payload"u8));
        var request = Request(server.Origin + "/", origin: server.Origin);

        await using var match = (await client.FetchAsync(request with { Integrity = "sha256-bad " + digest }, CancellationToken.None)).Value;
        var mismatch = await client.FetchAsync(request with { Integrity = "sha512-bad " + digest }, CancellationToken.None);

        (await ReadAsync(match)).Should().Be("payload");
        mismatch.Error.Kind.Should().Be(FetchFailureKind.Blocked);
    }

    [SpecFact]
    [Spec(Spec, "https://fetch.spec.whatwg.org/#data-url-processor", "data: URL processor")]
    public async Task A_data_url_is_a_basic_response()
    {
        using var client = new StarlingHttpClient();

        await using var response = (await client.FetchAsync(Request("data:text/plain,hi%21"), CancellationToken.None)).Value;

        response.Type.Should().Be(ResponseType.Basic);
        response.Headers.Get("Content-Type").Should().Be("text/plain");
        (await ReadAsync(response)).Should().Be("hi!");
    }

    [TestMethod]
    public async Task A_transport_failure_is_not_a_blocked_request()
    {
        using var client = new StarlingHttpClient();

        var result = await client.FetchAsync(Request("http://127.0.0.1:1/", origin: "http://127.0.0.1:1"), CancellationToken.None);

        result.Error.Kind.Should().Be(FetchFailureKind.Transport);
    }

    internal static NetworkRequest Request(string url, string origin = PageOrigin) => Request(url, origin, NoPolicy(origin));

    internal static NetworkRequest Request(string url, string origin, CspList csp) => new()
    {
        Method = "GET",
        Url = UrlParser.Parse(url).Value,
        BlobUrlEntry = null,
        Headers = new HttpHeaders(),
        Body = null,
        Origin = csp.SelfOrigin.Origin,
        Referrer = null,
        ReferrerPolicy = ReferrerPolicy.Unset,
        Mode = RequestMode.Cors,
        Trigger = RequestTrigger.Page,
        Credentials = RequestCredentials.SameOrigin,
        Redirect = RequestRedirect.Follow,
        Cache = RequestCache.Default,
        Integrity = "",
        UnsafeRequest = true,
        Metadata = RequestMetadata.ScriptApi(RequestDestination.Empty),
        Csp = csp,
        LocalFiles = new LocalFileGuard(LocalFileReads.None.Instance, static _ => { }),
    };

    private static CspList NoPolicy(string origin)
    {
        var url = UrlParser.Parse(origin).Value;
        return new CspList(CspSelfOrigin.Of(Starling.Url.Origin.Of(url), url), []);
    }

    private static async Task<string> ReadAsync(NetworkResponse response)
    {
        using var reader = new StreamReader(response.Body!);
        return await reader.ReadToEndAsync();
    }

    private static void Write(HttpListenerContext ctx, string body)
    {
        ctx.Response.ContentType = "text/plain";
        ctx.Response.OutputStream.Write(Encoding.UTF8.GetBytes(body));
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    [SpecFact]
    [Spec(Spec, MainFetch, MainFetchSection)]
    public async Task A_subresource_body_that_stalls_ends_at_the_request_timeout()
    {
        using var release = new CancellationTokenSource();
        await using var server = FetchServer.Start(async ctx =>
        {
            ctx.Response.ContentLength64 = 100;
            await ctx.Response.OutputStream.WriteAsync("partial"u8.ToArray());
            await ctx.Response.OutputStream.FlushAsync();
            await Task.Delay(Timeout.Infinite, release.Token).ContinueWith(static _ => { }, TaskScheduler.Default);
        });
        using var client = new StarlingHttpClient(new StarlingHttpClientOptions { RequestTimeout = TimeSpan.FromMilliseconds(500) });

        var fetch = client.FetchSubresourceAsync(Request(server.Origin + "/slow", server.Origin), 1 << 20, CancellationToken.None);
        var finished = await Task.WhenAny(fetch, Task.Delay(TimeSpan.FromSeconds(10)));
        await release.CancelAsync();

        finished.Should().BeSameAs(fetch);
        var result = await fetch;
        result.IsErr.Should().BeTrue();
        result.Error.Kind.Should().Be(FetchFailureKind.Transport);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task A_fetch_cancelled_while_its_response_arrives_throws_with_the_callers_token(bool duringBody, bool subresource)
    {
        // Loopback socket buffers hold far less than this, so once the server
        // has written it the client has read the headers and is reading the body.
        const int BodyReadingBytes = 16 * 1024 * 1024;
        using var release = new CancellationTokenSource();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = FetchServer.Start(async ctx =>
        {
            if (!duringBody)
            {
                reached.TrySetResult();
                await Task.Delay(Timeout.Infinite, release.Token).ContinueWith(static _ => { }, TaskScheduler.Default);
                return;
            }

            ctx.Response.SendChunked = true;
            var chunk = new byte[64 * 1024];
            for (long written = 0; !release.IsCancellationRequested; written += chunk.Length)
            {
                if (written >= BodyReadingBytes)
                {
                    reached.TrySetResult();
                }

                await ctx.Response.OutputStream.WriteAsync(chunk, release.Token);
            }
        });
        using var client = new StarlingHttpClient();
        using var cancel = new CancellationTokenSource();

        Task fetch = subresource
            ? client.FetchSubresourceAsync(Request(server.Origin + "/slow", server.Origin), int.MaxValue, cancel.Token)
            : client.GetAsync(server.Origin + "/slow", cancel.Token);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cancel.CancelAsync();
        var outcome = await FluentActions.Awaiting(() => fetch).Should().ThrowAsync<OperationCanceledException>();
        await release.CancelAsync();

        outcome.Which.CancellationToken.Should().Be(cancel.Token);
    }

    [TestMethod]
    [DataRow("get")]
    [DataRow("stream")]
    [DataRow("socket")]
    public async Task A_request_in_flight_when_its_client_is_disposed_ends_as_canceled(string kind)
    {
        using var release = new CancellationTokenSource();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = FetchServer.Start(async ctx =>
        {
            reached.TrySetResult();
            await Task.Delay(Timeout.Infinite, release.Token).ContinueWith(static _ => { }, TaskScheduler.Default);
        });
        var client = new StarlingHttpClient();
        var url = UrlParser.Parse(server.Origin + "/slow").Value;
        var socketUrl = UrlParser.Parse(server.Origin.Replace("http://", "ws://", StringComparison.Ordinal) + "/slow").Value;

        var request = kind switch
        {
            "get" => ErrorOf(client.GetAsync(url, CancellationToken.None)),
            "stream" => ErrorOf(client.OpenStreamAsync(HttpRequest.Get(url), includeCredentials: false, CancellationToken.None)),
            _ => ErrorOf(client.ConnectWebSocketAsync(socketUrl, [], "null", NoPolicy(PageOrigin), CancellationToken.None)),
        };
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        client.Dispose();
        var error = await request.WaitAsync(TimeSpan.FromSeconds(30));
        await release.CancelAsync();

        error.Should().Be(NetworkError.Canceled);

        static async Task<NetworkError> ErrorOf<T>(Task<Result<T, NetworkError>> pending) => (await pending).Error;
    }
}
