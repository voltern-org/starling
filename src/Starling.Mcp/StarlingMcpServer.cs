// SPDX-License-Identifier: Apache-2.0
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Starling.Mcp;

/// <summary>What the server tells a client about itself in <c>initialize</c>.</summary>
/// <param name="Name">Machine name, such as <c>starling</c>.</param>
/// <param name="Title">Name shown to a person.</param>
/// <param name="Instructions">How a model should use the tools this server has.</param>
public sealed record McpServerIdentity(string Name, string Title, string Instructions);

/// <summary>
/// Loopback HTTP host for Starling's Model Context Protocol (MCP) surface. It serves the Streamable HTTP
/// transport without session state: each POST is one JSON-RPC message and gets its own transport and server.
/// The <c>MCP-Session-Id</c> it gives a client at <c>initialize</c> only names that client in
/// <see cref="GetStatus"/>. It serves a request without one, or with one it does not know.
/// </summary>
/// <remarks>
/// It needs no web framework, so a native library or a mobile app can host it. The listener is
/// <see cref="HttpListener"/>, which rejects a request whose Host header is not the endpoint's host.
/// </remarks>
public sealed class StarlingMcpServer : IAsyncDisposable
{
    private const string LatestProtocolVersion = "2025-11-25";
    private const string ProtocolVersionHeader = "MCP-Protocol-Version";
    private const string SessionIdHeader = "MCP-Session-Id";

    // The versions ModelContextProtocol.Core negotiates. It rejects no header value itself.
    private static readonly string[] s_supportedProtocolVersions =
    [
        "2024-11-05",
        "2025-03-26",
        "2025-06-18",
        LatestProtocolVersion,
    ];

    private static readonly JsonTypeInfo<JsonRpcMessage> s_messageTypeInfo =
        (JsonTypeInfo<JsonRpcMessage>)McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage));

    private static readonly JsonTypeInfo<JsonRpcError> s_errorTypeInfo =
        (JsonTypeInfo<JsonRpcError>)McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcError));

    private readonly McpActivityLog _activity = new(TimeProvider.System);
    private McpClientAccess _access;
    private readonly McpServerIdentity _identity;
    private readonly IReadOnlyList<IMcpToolGroup> _toolGroups;
    private readonly IReadOnlyList<IMcpResourceProvider> _resourceProviders;
    private readonly IReadOnlyList<IMcpPromptProvider> _promptProviders;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _requestsLock = new();
    private readonly HashSet<Task> _requests = [];

    private HttpListener? _listener;
    private Task? _accept;

    /// <summary>Creates a server that listens once <see cref="StartAsync"/> runs.</summary>
    /// <param name="endpoint">An <c>http</c> URL on a loopback host with a path, such as
    /// <c>http://127.0.0.1:3078/mcp</c>.</param>
    /// <param name="access">The clients it serves. <see cref="McpClientAccess.Anonymous"/> serves any process on
    /// the machine.</param>
    /// <param name="identity">The server's name, title and instructions.</param>
    /// <param name="toolGroups">The tools to serve.</param>
    /// <param name="resourceProviders">The resources to serve. Null serves none.</param>
    /// <param name="promptProviders">The prompts to serve. Null serves the default prompts of the tool
    /// groups.</param>
    /// <exception cref="ArgumentException">The endpoint is not a loopback <c>http</c> URL with a path.</exception>
    public StarlingMcpServer(
        Uri endpoint,
        McpClientAccess access,
        McpServerIdentity identity,
        IEnumerable<IMcpToolGroup> toolGroups,
        IEnumerable<IMcpResourceProvider>? resourceProviders = null,
        IEnumerable<IMcpPromptProvider>? promptProviders = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(toolGroups);

        ValidateEndpoint(endpoint);
        Endpoint = endpoint;
        _access = access;
        _identity = identity;
        _toolGroups = toolGroups.ToArray();
        _resourceProviders = (resourceProviders ?? []).ToArray();
        _promptProviders = (promptProviders ?? StarlingDefaultPrompts.ForToolGroups(_toolGroups)).ToArray();
    }

    public Uri Endpoint { get; }

    /// <summary>The MCP version the server reports in <c>initialize</c>.</summary>
    public static string ProtocolVersion => LatestProtocolVersion;

    /// <summary>Serves the clients <paramref name="access"/> names from the next request on. A request in flight
    /// keeps the access it passed. The clients, calls and refusals in <see cref="GetStatus"/> stay.</summary>
    public void SetAccess(McpClientAccess access)
    {
        ArgumentNullException.ThrowIfNull(access);
        Volatile.Write(ref _access, access);
    }

    /// <summary>The clients, latest tool calls and refused requests since the server started. Safe from any
    /// thread.</summary>
    public McpServerStatus GetStatus() => _activity.Snapshot();

    /// <summary>Starts listening. A second call does nothing.</summary>
    /// <exception cref="HttpListenerException">The port is in use or the system refuses the address.</exception>
    public Task StartAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_listener is not null)
        {
            return Task.CompletedTask;
        }

        var listener = new HttpListener();
        foreach (var host in ListenHosts(Endpoint))
        {
            listener.Prefixes.Add($"http://{host}:{Endpoint.Port}/");
        }

        listener.Start();
        _listener = listener;
        _accept = Task.Run(() => AcceptAsync(listener));
        return Task.CompletedTask;
    }

    /// <summary>Stops listening and cancels the tool calls in flight.</summary>
    public async ValueTask DisposeAsync()
    {
        var listener = _listener;
        _listener = null;
        if (listener is null)
        {
            _stop.Dispose();
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        listener.Stop();
        if (_accept is { } accept)
        {
            await accept.ConfigureAwait(false);
        }

        Task[] requests;
        lock (_requestsLock)
        {
            requests = [.. _requests];
        }

        await Task.WhenAll(requests).ConfigureAwait(false);
        listener.Close();
        _stop.Dispose();
    }

    private async Task AcceptAsync(HttpListener listener)
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                // Stop() ends the pending accept this way.
                return;
            }

            var request = ServeAsync(context);
            lock (_requestsLock)
            {
                _requests.Add(request);
            }

            _ = request.ContinueWith(
                done =>
                {
                    lock (_requestsLock)
                    {
                        _requests.Remove(done);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task ServeAsync(HttpListenerContext context)
    {
        // Free the accept loop before any request work.
        await Task.Yield();
        var response = context.Response;
        try
        {
            await RespondAsync(context.Request, response, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The client went away, the server is stopping, or a handler failed after the headers were sent.
            response.Abort();
            return;
        }

        try
        {
            response.Close();
        }
        catch (Exception)
        {
            response.Abort();
        }
    }

    private async Task RespondAsync(HttpListenerRequest request, HttpListenerResponse response, CancellationToken ct)
    {
        // A response sent before the body is read leaves that body on the
        // connection, where HttpListener would parse it as the next request.
        // Such a connection closes; reading the body makes it reusable.
        response.KeepAlive = false;
        if (!string.Equals(request.Url?.AbsolutePath, Endpoint.AbsolutePath, StringComparison.Ordinal))
        {
            response.StatusCode = (int)HttpStatusCode.NotFound;
            return;
        }

        if (!IsAllowedOrigin(request))
        {
            response.StatusCode = (int)HttpStatusCode.Forbidden;
            return;
        }

        if (Refusal(request) is { } refusal)
        {
            // A refused request names no client: any local process could put a name in front of the user.
            _activity.Refused(request.UserAgent, refusal.Reason);
            response.StatusCode = (int)HttpStatusCode.Unauthorized;
            response.AddHeader("WWW-Authenticate", refusal.Challenge);
            return;
        }

        // The server opens no stream for GET, and its session IDs hold no state for DELETE to end.
        if (request.HttpMethod != "POST")
        {
            response.StatusCode = (int)HttpStatusCode.MethodNotAllowed;
            response.AddHeader("Allow", "POST");
            return;
        }

        var version = request.Headers[ProtocolVersionHeader];
        if (!string.IsNullOrEmpty(version) && !s_supportedProtocolVersions.Contains(version, StringComparer.Ordinal))
        {
            await WriteErrorAsync(
                response,
                HttpStatusCode.BadRequest,
                $"Bad Request: The MCP-Protocol-Version header value '{version}' is not supported.",
                ct).ConfigureAwait(false);
            return;
        }

        if (!Accepts(request, "application/json") || !Accepts(request, "text/event-stream"))
        {
            await WriteErrorAsync(
                response,
                HttpStatusCode.NotAcceptable,
                "Not Acceptable: Client must accept both application/json and text/event-stream",
                ct).ConfigureAwait(false);
            return;
        }

        JsonRpcMessage? message;
        try
        {
            message = await JsonSerializer.DeserializeAsync(request.InputStream, s_messageTypeInfo, ct)
                .ConfigureAwait(false);
            response.KeepAlive = true;
        }
        catch (JsonException)
        {
            message = null;
        }

        if (message is null)
        {
            await WriteErrorAsync(
                response,
                HttpStatusCode.BadRequest,
                "Bad Request: The POST body did not contain a valid JSON-RPC message.",
                ct).ConfigureAwait(false);
            return;
        }

        ClientIdentity client;
        if (message is JsonRpcRequest { Method: RequestMethods.Initialize } initialize)
        {
            var info = initialize.Params?["clientInfo"];
            var (sessionId, initialized) = _activity.Initialized(
                ReadString(info, "title"), ReadString(info, "name"), ReadString(info, "version"), request.UserAgent);
            response.AddHeader(SessionIdHeader, sessionId);
            client = initialized;
        }
        else
        {
            client = _activity.Serving(request.Headers[SessionIdHeader], request.UserAgent);
        }

        var transport = new StreamableHttpServerTransport { Stateless = true };
        await using (transport.ConfigureAwait(false))
        {
            var server = McpServer.Create(transport, CreateOptions(client));
            await using (server.ConfigureAwait(false))
            {
                using var requestEnd = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var run = server.RunAsync(requestEnd.Token);
                try
                {
                    response.ContentType = "text/event-stream";
                    response.AddHeader("Cache-Control", "no-cache,no-store");
                    response.SendChunked = true;
                    var wrote = await transport.HandlePostRequestAsync(message, response.OutputStream, ct)
                        .ConfigureAwait(false);
                    if (!wrote)
                    {
                        // A notification or a response gets no body.
                        response.Headers.Remove("Content-Type");
                        response.Headers.Remove("Cache-Control");
                        response.SendChunked = false;
                        response.ContentLength64 = 0;
                        response.StatusCode = (int)HttpStatusCode.Accepted;
                    }
                }
                finally
                {
                    await requestEnd.CancelAsync().ConfigureAwait(false);
                    try
                    {
                        await run.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }
        }
    }

    private McpServerOptions CreateOptions(ClientIdentity client)
    {
        var options = new McpServerOptions
        {
            ProtocolVersion = LatestProtocolVersion,
            ServerInfo = new Implementation
            {
                Name = _identity.Name,
                Title = _identity.Title,
                Version = typeof(StarlingMcpServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
            },
            ServerInstructions = _identity.Instructions,
            // The server does not outlive the request, so there is no service scope to open.
            ScopeRequests = false,
        };
        options.AddStarlingHandlers(
            _toolGroups,
            _resourceProviders,
            _promptProviders,
            (tool, summary, failed, duration) => _activity.Called(client, tool, summary, failed, duration));
        return options;
    }

    private static async Task WriteErrorAsync(
        HttpListenerResponse response,
        HttpStatusCode status,
        string message,
        CancellationToken ct)
    {
        var error = new JsonRpcError
        {
            Error = new JsonRpcErrorDetail
            {
                Code = -32000,
                Message = message,
            },
        };
        var body = JsonSerializer.SerializeToUtf8Bytes(error, s_errorTypeInfo);
        response.StatusCode = (int)status;
        response.ContentType = "application/json";
        response.ContentLength64 = body.Length;
        await response.OutputStream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private static string? ReadString(JsonNode? node, string property)
        => node is JsonObject obj && obj[property] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static bool Accepts(HttpListenerRequest request, string mediaType)
    {
        foreach (var accepted in request.AcceptTypes ?? [])
        {
            var parameters = accepted.IndexOf(';', StringComparison.Ordinal);
            var range = (parameters < 0 ? accepted : accepted[..parameters]).Trim();
            if (range.Equals(mediaType, StringComparison.OrdinalIgnoreCase) || range == "*/*")
            {
                return true;
            }

            var slash = mediaType.IndexOf('/', StringComparison.Ordinal);
            if (range.EndsWith("/*", StringComparison.Ordinal) &&
                range.AsSpan(0, range.Length - 1).Equals(mediaType.AsSpan(0, slash + 1), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // RFC 6750 §3: the WWW-Authenticate value for a request the access refuses, or null when it may proceed.
    // A request with no credentials gets no error code (§3.1).
    private AccessRefusal? Refusal(HttpListenerRequest request)
    {
        var access = Volatile.Read(ref _access);
        switch (access)
        {
            case McpClientAccess.Anonymous:
                return null;
            case McpClientAccess.Bearer bearer:
                var credentials = request.Headers.GetValues("Authorization");
                if (credentials is null)
                {
                    return new AccessRefusal("Bearer realm=\"starling\"", McpRefusalReason.NoToken);
                }

                return credentials is [var only] && bearer.Matches(only)
                    ? null
                    : new AccessRefusal("Bearer realm=\"starling\", error=\"invalid_token\"", McpRefusalReason.WrongToken);
            default:
                throw new InvalidOperationException($"Unknown client access {access.GetType().Name}.");
        }
    }

    private readonly record struct AccessRefusal(string Challenge, McpRefusalReason Reason);

    // A page in a browser can reach a loopback port. Its requests carry an Origin header, so one from any
    // site that is not itself on loopback is refused.
    private static bool IsAllowedOrigin(HttpListenerRequest request)
    {
        foreach (var origin in request.Headers.GetValues("Origin") ?? [])
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") ||
                !IsLoopbackHost(uri.Host))
            {
                return false;
            }
        }

        return true;
    }

    // HttpListener serves a request only when its Host header names a registered host. A localhost endpoint
    // also registers 127.0.0.1, so a client that sends either name gets through.
    private static IEnumerable<string> ListenHosts(Uri endpoint)
    {
        if (endpoint.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            yield return "localhost";
            yield return IPAddress.Loopback.ToString();
            yield break;
        }

        yield return endpoint.Host;
    }

    private static void ValidateEndpoint(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttp)
        {
            throw new ArgumentException("MCP endpoint scheme must be http.", nameof(endpoint));
        }

        if (!IsLoopbackHost(endpoint.Host))
        {
            throw new ArgumentException("MCP endpoint must use a loopback host.", nameof(endpoint));
        }

        if (string.IsNullOrEmpty(endpoint.AbsolutePath) || endpoint.AbsolutePath == "/")
        {
            throw new ArgumentException("MCP endpoint must include a path, e.g. /mcp.", nameof(endpoint));
        }
    }

    private static bool IsLoopbackHost(string host)
        => host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
           IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip);
}
