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
    public async Task Query_and_inspect_leave_out_password_values()
    {
        await using var browser = await Browser.StartAsync();
        await browser.NavigateAsync(
            """<input id="served" type="password" value="served-secret"><input id="typed" type="PassWord"><input id="name" value="Ada">""");
        await browser.CallAsync("browser_focus", new JsonObject { ["selector"] = "#typed" });
        await browser.CallAsync("browser_type", new JsonObject { ["text"] = "typed-secret" });

        var query = await browser.CallAsync(
            "browser_query", new JsonObject { ["selector"] = "input", ["includeText"] = true, ["includeHtml"] = true });
        var inspect = await browser.CallAsync("browser_inspect", new JsonObject { ["includeHtml"] = true });

        // Each result's url is the data: URL that holds the page, so only detail is checked.
        var detail = query["detail"]!.ToJsonString() + inspect["detail"]!.ToJsonString();
        detail.Should().NotContain("served-secret").And.NotContain("typed-secret");
        var matches = query["detail"]!["matches"]!.AsArray();
        matches[0]!["value"].Should().BeNull();
        matches[0]!["html"]!.GetValue<string>().Should().Be("""<input id="served" type="password">""");
        matches[1]!["value"].Should().BeNull();
        matches[2]!["value"]!.GetValue<string>().Should().Be("Ada");
        matches[2]!["html"]!.GetValue<string>().Should().Be("""<input id="name" value="Ada">""");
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
        (await browser.Page.BitmapOutput.AcquireAsync()).Dispose();

        await browser.CallAsync("browser_click_selector", new JsonObject { ["selector"] = "#b" });
        await browser.CallAsync("browser_screenshot", new JsonObject());

        (await browser.Page.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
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

    [TestMethod]
    public async Task Status_names_a_client_by_its_initialize_request_and_counts_its_calls()
    {
        await using var browser = await Browser.StartAsync();
        using var http = new HttpClient();
        using var initialize = Browser.JsonRpcRequest(
            browser.Endpoint, "initialize", Initialize("test-client", "Test Client"), browser.Access.Token);
        using var initialized = await http.SendAsync(initialize);
        var sessionId = initialized.Headers.GetValues("MCP-Session-Id").Single();
        using var call = Browser.JsonRpcRequest(browser.Endpoint, "tools/call", Load("<title>loaded</title>"), browser.Access.Token);
        call.Headers.Add("MCP-Session-Id", sessionId);
        using var called = await http.SendAsync(call);
        _ = await called.Content.ReadAsStringAsync();

        var status = browser.Server.GetStatus();

        called.StatusCode.Should().Be(HttpStatusCode.OK);
        status.Clients.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Name = "Test Client", Version = "1.2.3", Calls = 1 });
        var entry = status.Activity.Should().ContainSingle().Which.Should().BeOfType<McpActivityEntry.ToolCall>().Subject;
        entry.Client.Should().Be("Test Client");
        entry.Tool.Should().Be("browser_navigate");
        entry.Summary.Should().StartWith("data:text/html,");
        entry.Failed.Should().BeFalse();
    }

    [TestMethod]
    public async Task Status_keeps_no_typed_text_keys_or_clipboard_text()
    {
        await using var browser = await Browser.StartAsync();
        await browser.NavigateAsync("""<input id="p" type="password">""");
        await browser.CallAsync("browser_focus", new JsonObject { ["selector"] = "#p" });
        await browser.CallAsync("browser_type", new JsonObject { ["text"] = "hunter2-secret" });
        await browser.CallAsync("browser_press_key", new JsonObject { ["key"] = "Enter" });
        await browser.CallAsync("browser_clipboard", new JsonObject { ["action"] = "write", ["text"] = "clip-secret" });

        var calls = browser.Server.GetStatus().Activity.OfType<McpActivityEntry.ToolCall>().ToArray();

        calls.Select(call => call.Summary ?? "").Should().NotContain(summary => summary.Contains("secret"));
        calls.Single(call => call.Tool == "browser_type").Summary.Should().Be("14 characters");
        calls.Single(call => call.Tool == "browser_press_key").Summary.Should().BeNull();
        calls.Single(call => call.Tool == "browser_clipboard").Summary.Should().Be("write 11 characters");
    }

    [TestMethod]
    public async Task Refused_requests_count_as_one_refusal_line_and_name_no_client()
    {
        await using var browser = await Browser.StartAsync();
        using var http = new HttpClient();
        for (var i = 0; i < 2; i++)
        {
            using var request = Browser.JsonRpcRequest(
                browser.Endpoint, "initialize", Initialize("intruder", "Intruder"), token: null);
            request.Headers.UserAgent.ParseAdd("probe/1.0");
            using var response = await http.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        var status = browser.Server.GetStatus();

        status.Refused.Should().Be(2);
        status.Clients.Should().BeEmpty();
        var refusal = status.Activity.Should().ContainSingle().Which.Should().BeOfType<McpActivityEntry.Refusal>().Subject;
        refusal.UserAgent.Should().Be("probe/1.0");
        refusal.Reason.Should().Be(McpRefusalReason.NoToken);
        refusal.Count.Should().Be(2);
    }

    [TestMethod]
    public async Task A_changed_access_applies_to_the_next_request_and_keeps_the_status()
    {
        await using var browser = await Browser.StartAsync();
        await browser.NavigateAsync("<title>before</title>");
        var next = McpClientAccess.Bearer.Generate();
        using var http = new HttpClient();

        browser.Server.SetAccess(next);
        using var withOld = Browser.JsonRpcRequest(browser.Endpoint, "ping", null, browser.Access.Token);
        using var oldResponse = await http.SendAsync(withOld);
        using var withNew = Browser.JsonRpcRequest(browser.Endpoint, "ping", null, next.Token);
        using var newResponse = await http.SendAsync(withNew);
        browser.Server.SetAccess(McpClientAccess.Anonymous.Instance);
        using var withNone = Browser.JsonRpcRequest(browser.Endpoint, "ping", null, token: null);
        using var noneResponse = await http.SendAsync(withNone);
        var status = browser.Server.GetStatus();

        oldResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        newResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        noneResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        status.Refused.Should().Be(1);
        status.Activity.OfType<McpActivityEntry.Refusal>().Should().ContainSingle()
            .Which.Reason.Should().Be(McpRefusalReason.WrongToken);
        status.Activity.OfType<McpActivityEntry.ToolCall>().Should().ContainSingle(call => call.Tool == "browser_navigate");
    }

    [TestMethod]
    public async Task Status_stays_within_its_limits()
    {
        await using var browser = await Browser.StartAsync();
        for (var i = 0; i < 40; i++)
        {
            await browser.SendAsync("initialize", Initialize($"client {i}\u0007" + new string('n', 300), title: null));
        }

        for (var i = 0; i < 70; i++)
        {
            await browser.CallRawAsync($"no_such_tool_{i}", []);
        }

        await browser.CallRawAsync("browser_navigate", new JsonObject { ["url"] = "javascript:" + new string('x', 5000) });

        var status = browser.Server.GetStatus();

        status.Clients.Count.Should().BeLessThanOrEqualTo(16);
        status.Clients.Should().Contain(client => client.Name != null && client.Name.StartsWith("client 39 ", StringComparison.Ordinal));
        status.Clients.Select(client => client.Name ?? "").Should().OnlyContain(name => name.Length <= 64 && !name.Any(char.IsControl));
        status.Activity.Count.Should().BeLessThanOrEqualTo(50);
        var navigate = status.Activity[0].Should().BeOfType<McpActivityEntry.ToolCall>().Subject;
        navigate.Tool.Should().Be("browser_navigate");
        navigate.Summary.Should().StartWith("javascript:xxx").And.HaveLength(160);
        status.Activity[1].Should().BeOfType<McpActivityEntry.ToolCall>().Which.Tool.Should().Be("no_such_tool_69");
    }

    [TestMethod]
    public async Task Tool_groups_hold_each_listed_tool_once()
    {
        await using var browser = await Browser.StartAsync();

        var response = await browser.SendAsync("tools/list", null);

        var listed = response["result"]!["tools"]!.AsArray().Select(tool => tool!["name"]!.GetValue<string>());
        BrowserTools.Groups.SelectMany(group => group.Tools).Should().BeEquivalentTo(listed).And.OnlyHaveUniqueItems();
    }

    private static JsonObject Initialize(string name, string? title) => new()
    {
        ["protocolVersion"] = "2025-11-25",
        ["capabilities"] = new JsonObject(),
        ["clientInfo"] = new JsonObject { ["name"] = name, ["title"] = title, ["version"] = "1.2.3" },
    };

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

        public StarlingMcpServer Server => _server;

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
