// SPDX-License-Identifier: Apache-2.0
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Starling.Engine;
using Starling.Mcp.Browser;

namespace Starling.Mcp.Tests;

[TestClass]
public class PageMcpServerTests
{
    [TestMethod]
    public async Task Tools_list_names_the_browser_tools()
    {
        await using var browser = await Browser.StartAsync();

        var response = await browser.SendAsync("tools/list", null);

        var names = response["result"]!["tools"]!.AsArray().Select(tool => tool!["name"]!.GetValue<string>());
        names.Should().BeEquivalentTo(
            "browser_navigate",
            "browser_back",
            "browser_forward",
            "browser_refresh",
            "browser_screenshot",
            "browser_inspect",
            "browser_console",
            "browser_network",
            "browser_click",
            "browser_click_selector",
            "browser_move",
            "browser_scroll",
            "browser_scroll_to",
            "browser_press_key",
            "browser_type",
            "browser_focus",
            "browser_wait",
            "browser_query",
            "browser_computed_style",
            "browser_clipboard");
    }

    [TestMethod]
    public async Task Click_on_a_checkbox_checks_it_and_fires_change()
    {
        await using var browser = await Browser.StartAsync();
        await browser.NavigateAsync("""<input type="checkbox" id="c" onchange="document.title = 'changed'">""");

        var click = await browser.CallAsync("browser_click_selector", new JsonObject { ["selector"] = "#c" });

        click["title"]!.GetValue<string>().Should().Be("changed");
        var query = await browser.CallAsync("browser_query", new JsonObject { ["selector"] = "#c:checked" });
        query["detail"]!["count"]!.GetValue<int>().Should().Be(1);
    }

    [TestMethod]
    public async Task Navigation_to_a_json_response_returns_the_text_document()
    {
        await using var browser = await Browser.StartAsync();
        using var site = new HttpListener();
        var url = $"http://127.0.0.1:{Browser.ReserveLoopbackPort()}/";
        site.Prefixes.Add(url);
        site.Start();
        var served = Task.Run(async () =>
        {
            var context = await site.GetContextAsync();
            context.Response.ContentType = "application/json";
            await context.Response.OutputStream.WriteAsync("""{"answer":42}"""u8.ToArray());
            context.Response.Close();
        });

        var load = await browser.CallAsync("browser_navigate", new JsonObject { ["url"] = url + "data.json" });
        await served;

        load["detail"]!["httpStatus"]!.GetValue<int>().Should().Be(200);
        load["isBusy"]!.GetValue<bool>().Should().BeFalse();
        var query = await browser.CallAsync(
            "browser_query", new JsonObject { ["selector"] = "pre", ["includeText"] = true });
        query["detail"]!["matches"]![0]!["text"]!.GetValue<string>().Should().Be("""{"answer":42}""");
    }

    [TestMethod]
    public async Task Navigation_returns_after_the_load_event_of_a_page_with_scripts()
    {
        await using var browser = await Browser.StartAsync();

        var load = await browser.CallAsync("browser_navigate", new JsonObject
        {
            ["url"] = "data:text/html," + Uri.EscapeDataString(
                "<title>Before</title><script>addEventListener('load', () => { document.title = 'loaded'; });</script>"),
        });

        load["isBusy"]!.GetValue<bool>().Should().BeFalse();
        load["title"]!.GetValue<string>().Should().Be("loaded");
    }

    [TestMethod]
    public async Task Typed_text_reaches_the_focused_field()
    {
        await using var browser = await Browser.StartAsync();
        await browser.NavigateAsync("""<input id="name">""");

        await browser.CallAsync("browser_focus", new JsonObject { ["selector"] = "#name" });
        await browser.CallAsync("browser_type", new JsonObject { ["text"] = "Ada" });

        var query = await browser.CallAsync("browser_query", new JsonObject { ["selector"] = "#name" });
        query["detail"]!["matches"]![0]!["value"]!.GetValue<string>().Should().Be("Ada");
    }

    [TestMethod]
    public async Task Typing_with_no_field_focused_is_a_tool_error()
    {
        await using var browser = await Browser.StartAsync();
        await browser.NavigateAsync("<p>No fields</p>");

        var result = await browser.CallRawAsync("browser_type", new JsonObject { ["text"] = "Ada" });

        result["isError"]!.GetValue<bool>().Should().BeTrue();
        result["structuredContent"]!["error"]!.GetValue<string>().Should().NotBeNullOrEmpty();
    }

    [TestMethod]
    public async Task Click_on_a_missing_element_is_a_tool_error()
    {
        await using var browser = await Browser.StartAsync();
        await browser.NavigateAsync("<p>Nothing to click</p>");

        var result = await browser.CallRawAsync("browser_click_selector", new JsonObject { ["selector"] = "#absent" });

        result["isError"]!.GetValue<bool>().Should().BeTrue();
        result["structuredContent"]!["ok"]!.GetValue<bool>().Should().BeFalse();
    }

    [TestMethod]
    public async Task A_tool_that_needs_a_page_is_a_tool_error_before_the_first_load()
    {
        await using var browser = await Browser.StartAsync();

        var result = await browser.CallRawAsync("browser_click", new JsonObject { ["x"] = 10, ["y"] = 10 });

        result["isError"]!.GetValue<bool>().Should().BeTrue();
        result["structuredContent"]!["error"]!.GetValue<string>().Should().Be("No page is loaded.");
    }

    [TestMethod]
    public async Task A_load_that_the_host_stops_is_a_tool_error()
    {
        await using var browser = await Browser.StartAsync();
        // Accepts the connection and never answers, so the load stays in flight.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/";

        var load = browser.CallRawAsync("browser_navigate", new JsonObject { ["url"] = url });
        while (!browser.Page.Stop())
        {
            await Task.Delay(10);
        }

        var result = await load;
        result["isError"]!.GetValue<bool>().Should().BeTrue();
        result["structuredContent"]!["error"]!.GetValue<string>().Should().Be("The host stopped the load.");
    }

    [TestMethod]
    public async Task Screenshot_is_a_png_whose_css_point_takes_a_click_at_device_scale_two()
    {
        await using var browser = await Browser.StartAsync();
        await browser.Page.SetDeviceScaleAsync(2);
        await browser.NavigateAsync(
            """<body style="margin:0"><button style="width:100px;height:100px" onclick="document.title = 'hit'">Go</button>""");

        var result = await browser.CallRawAsync("browser_screenshot", new JsonObject());

        var image = result["content"]!.AsArray().Single(block => block!["type"]!.GetValue<string>() == "image")!;
        image["mimeType"]!.GetValue<string>().Should().Be("image/png");
        Convert.FromBase64String(image["data"]!.GetValue<string>()).Take(4)
            .Should().Equal(0x89, (byte)'P', (byte)'N', (byte)'G');
        var detail = result["structuredContent"]!["detail"]!;
        detail["pixelWidth"]!.GetValue<int>().Should().Be(2 * Browser.Viewport.Width);
        detail["pixelsPerCssPixel"]!.GetValue<double>().Should().Be(2);

        // Image pixel (150, 150) is CSS pixel (75, 75), inside the button.
        var scale = detail["pixelsPerCssPixel"]!.GetValue<double>();
        var click = await browser.CallAsync(
            "browser_click", new JsonObject { ["x"] = 150 / scale, ["y"] = 150 / scale });
        click["title"]!.GetValue<string>().Should().Be("hit");
    }

    [TestMethod]
    public async Task Screenshot_leaves_a_changed_frame_for_the_host_to_draw()
    {
        await using var browser = await Browser.StartAsync();
        await browser.NavigateAsync("""<button id="b" onclick="this.textContent = 'Clicked'">Go</button>""");
        using (await browser.Page.RenderAsync())
        {
        }

        await browser.CallAsync("browser_click_selector", new JsonObject { ["selector"] = "#b" });
        await browser.CallAsync("browser_screenshot", new JsonObject());

        (await browser.Page.NeedsRenderAsync()).Should().BeTrue();
    }

    [TestMethod]
    public async Task Computed_style_returns_the_property_value()
    {
        await using var browser = await Browser.StartAsync();
        await browser.NavigateAsync("""<p id="p" style="color: rgb(1, 2, 3)">Text</p>""");

        var style = await browser.CallAsync(
            "browser_computed_style", new JsonObject { ["selector"] = "#p", ["property"] = "color" });

        style["detail"]!["value"]!.GetValue<string>().Should().Be("rgb(1, 2, 3)");
    }

    [TestMethod]
    public async Task Wait_returns_when_the_selector_matches_and_fails_when_it_never_does()
    {
        await using var browser = await Browser.StartAsync();
        await browser.NavigateAsync("""<p id="here">Text</p>""");

        var found = await browser.CallAsync(
            "browser_wait", new JsonObject { ["state"] = "selector", ["value"] = "#here" });
        var missing = await browser.CallRawAsync(
            "browser_wait", new JsonObject { ["state"] = "selector", ["value"] = "#never", ["timeoutMs"] = 100 });

        found["ok"]!.GetValue<bool>().Should().BeTrue();
        missing["isError"]!.GetValue<bool>().Should().BeTrue();
    }

    [TestMethod]
    public async Task Clipboard_write_is_what_a_read_returns()
    {
        await using var browser = await Browser.StartAsync();

        await browser.CallAsync("browser_clipboard", new JsonObject { ["action"] = "write", ["text"] = "copied" });
        var read = await browser.CallAsync("browser_clipboard", new JsonObject { ["action"] = "read" });

        read["detail"]!["text"]!.GetValue<string>().Should().Be("copied");
    }

    [TestMethod]
    public async Task Disposing_the_server_ends_a_tool_call_in_flight()
    {
        var browser = await Browser.StartAsync();
        await browser.NavigateAsync("<p>Text</p>");
        var waiting = browser.CallRawAsync(
            "browser_wait", new JsonObject { ["state"] = "selector", ["value"] = "#never", ["timeoutMs"] = 60_000 });
        await Task.Delay(200);

        await browser.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        await ((Func<Task>)(() => waiting)).Should().ThrowAsync<Exception>();
    }

    [TestMethod]
    [DataRow("javascript:void(document.title = 'ran')")]
    [DataRow(" JavaScript:void(document.title = 'ran')")]
    [DataRow("file:///etc/hosts")]
    [DataRow("blob:http://127.0.0.1/0")]
    public async Task Navigation_refuses_a_url_that_is_not_web_content(string url)
    {
        await using var browser = await Browser.StartAsync();
        await browser.NavigateAsync("<title>shown</title>");

        var load = await browser.CallRawAsync("browser_navigate", new JsonObject { ["url"] = url });
        await browser.Page.AdvanceAsync();
        var state = await browser.Page.GetStateAsync();

        load["isError"]!.GetValue<bool>().Should().BeTrue();
        state.Title.Should().Be("shown");
        state.Url.Should().StartWith("data:");
    }

    [TestMethod]
    public async Task Navigation_loads_about_blank()
    {
        await using var browser = await Browser.StartAsync();
        await browser.NavigateAsync("<title>shown</title>");

        var load = await browser.CallAsync("browser_navigate", new JsonObject { ["url"] = "about:blank" });

        load["url"]!.GetValue<string>().Should().Be("about:blank");
    }

    [TestMethod]
    public async Task A_request_without_the_token_gets_a_bearer_challenge_and_drives_nothing()
    {
        await using var browser = await Browser.StartAsync();
        using var http = new HttpClient();
        using var request = Browser.JsonRpcRequest(browser.Endpoint, "tools/call", Load("<title>loaded</title>"), token: null);

        using var response = await http.SendAsync(request);
        var state = await browser.Page.GetStateAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.GetValues("WWW-Authenticate").Should().Equal("Bearer realm=\"starling\"");
        state.Url.Should().BeNull();
    }

    [TestMethod]
    [DataRow("another-token")]
    [DataRow("prefix")]
    public async Task A_request_with_another_token_is_refused_as_invalid(string token)
    {
        await using var browser = await Browser.StartAsync();
        var presented = token == "prefix" ? browser.Access.Token[..^1] : token;
        using var http = new HttpClient();
        using var request = Browser.JsonRpcRequest(browser.Endpoint, "tools/call", Load("<title>loaded</title>"), presented);

        using var response = await http.SendAsync(request);
        var state = await browser.Page.GetStateAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.GetValues("WWW-Authenticate").Should().Equal("Bearer realm=\"starling\", error=\"invalid_token\"");
        state.Url.Should().BeNull();
    }

    [TestMethod]
    public async Task Anonymous_access_serves_a_request_without_credentials()
    {
        var endpoint = new Uri($"http://127.0.0.1:{Browser.ReserveLoopbackPort()}/mcp");
        await using var page = new PageSession(new RenderOptions(Browser.Viewport, 16));
        await using var server = await PageMcpServer.StartAsync(
            page, endpoint, McpClientAccess.Anonymous.Instance, CancellationToken.None);
        using var http = new HttpClient();
        using var request = Browser.JsonRpcRequest(endpoint, "ping", null, token: null);

        using var response = await http.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("two words")]
    [DataRow("=abc")]
    [DataRow("tökén")]
    public void A_token_outside_the_rfc_6750_character_set_is_refused(string token)
    {
        var create = () => new McpClientAccess.Bearer(token);

        create.Should().Throw<ArgumentException>();
    }

    private static JsonObject Load(string html) => new()
    {
        ["name"] = "browser_navigate",
        ["arguments"] = new JsonObject { ["url"] = "data:text/html," + Uri.EscapeDataString(html) },
    };

    [TestMethod]
    public async Task A_server_started_again_on_the_same_endpoint_answers()
    {
        var endpoint = new Uri($"http://127.0.0.1:{Browser.ReserveLoopbackPort()}/mcp");
        await using var page = new PageSession(new RenderOptions(Browser.Viewport, 16));

        for (var run = 1; run <= 2; run++)
        {
            var access = McpClientAccess.Bearer.Generate();
            await using var server = await PageMcpServer.StartAsync(page, endpoint, access, CancellationToken.None);
            using var http = new HttpClient();
            using var request = Browser.JsonRpcRequest(endpoint, "ping", null, access.Token);
            using var response = await http.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.OK, $"run {run}");
        }
    }

    [TestMethod]
    public async Task Starting_on_a_port_in_use_throws_and_leaves_the_first_server_running()
    {
        await using var browser = await Browser.StartAsync();
        await using var page = new PageSession(new RenderOptions(Browser.Viewport, 16));

        var second = () => PageMcpServer.StartAsync(
            page, browser.Endpoint, McpClientAccess.Bearer.Generate(), CancellationToken.None);

        await second.Should().ThrowAsync<HttpListenerException>();
        var tools = await browser.SendAsync("tools/list", null);
        tools["result"]!["tools"]!.AsArray().Should().NotBeEmpty();
    }

    [TestMethod]
    public async Task A_localhost_endpoint_answers_on_localhost_and_on_the_loopback_address()
    {
        var port = Browser.ReserveLoopbackPort();
        await using var page = new PageSession(new RenderOptions(Browser.Viewport, 16));
        var access = McpClientAccess.Bearer.Generate();
        await using var server = await PageMcpServer.StartAsync(
            page, new Uri($"http://localhost:{port}/mcp"), access, CancellationToken.None);
        using var http = new HttpClient();

        foreach (var host in new[] { "localhost", "127.0.0.1" })
        {
            using var request = Browser.JsonRpcRequest(new Uri($"http://{host}:{port}/mcp"), "ping", null, access.Token);
            using var response = await http.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.OK, host);
        }
    }

    private sealed class Browser : IAsyncDisposable
    {
        public static readonly ViewportSize Viewport = new(400, 300);

        private readonly StarlingMcpServer _server;
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(90) };

        private Browser(PageSession page, McpClientAccess.Bearer access, StarlingMcpServer server)
        {
            Page = page;
            Access = access;
            _server = server;
        }

        public PageSession Page { get; }

        public McpClientAccess.Bearer Access { get; }

        public Uri Endpoint => _server.Endpoint;

        public static async Task<Browser> StartAsync()
        {
            var page = new PageSession(new RenderOptions(Viewport, 16));
            var endpoint = new Uri($"http://127.0.0.1:{ReserveLoopbackPort()}/mcp");
            var access = McpClientAccess.Bearer.Generate();
            return new Browser(page, access, await PageMcpServer.StartAsync(page, endpoint, access, CancellationToken.None));
        }

        public async Task NavigateAsync(string html)
        {
            var url = "data:text/html," + Uri.EscapeDataString(html);
            var load = await CallAsync("browser_navigate", new JsonObject { ["url"] = url });
            load["ok"]!.GetValue<bool>().Should().BeTrue();
        }

        /// <summary>Calls a tool and returns its structured content. Fails the test on a tool error.</summary>
        public async Task<JsonNode> CallAsync(string tool, JsonObject arguments)
        {
            var result = await CallRawAsync(tool, arguments);
            result["isError"]!.GetValue<bool>().Should().BeFalse(result.ToJsonString());
            return result["structuredContent"]!;
        }

        /// <summary>Calls a tool and returns the whole <c>tools/call</c> result.</summary>
        public async Task<JsonNode> CallRawAsync(string tool, JsonObject arguments)
        {
            var response = await SendAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments });
            return response["result"] ?? throw new InvalidOperationException(response.ToJsonString());
        }

        public async Task<JsonObject> SendAsync(string method, JsonNode? @params)
        {
            using var request = JsonRpcRequest(_server.Endpoint, method, @params, Access.Token);
            using var response = await _http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            return JsonNode.Parse(EventData(body))!.AsObject();
        }

        /// <summary>A POST of one JSON-RPC request. A null <paramref name="token"/> sends no credentials.</summary>
        public static HttpRequestMessage JsonRpcRequest(Uri endpoint, string method, JsonNode? @params, string? token)
        {
            var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method };
            if (@params is not null)
            {
                message["params"] = @params;
            }

            var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(message) };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            return request;
        }

        public static int ReserveLoopbackPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        public async ValueTask DisposeAsync()
        {
            await _server.DisposeAsync();
            await Page.DisposeAsync();
            _http.Dispose();
        }

        // The server answers a request with one server-sent event whose data lines hold the JSON-RPC response.
        private static string EventData(string body)
        {
            var data = new StringBuilder();
            foreach (var line in body.Split('\n'))
            {
                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    data.Append(line.AsSpan(5).Trim());
                }
            }

            return data.ToString();
        }
    }
}
