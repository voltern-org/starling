// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Text;
using Starling.Common;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Starling.Url;
using Origin = global::Starling.Url.Origin;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Net.ServerSentEvents;

/// <summary>The <c>readyState</c> values of <c>EventSource</c>.</summary>
public enum EventSourceReadyState : ushort
{
    Connecting = 0,
    Open = 1,
    Closed = 2,
}

/// <summary>An event that <c>EventSource</c> fires.</summary>
public abstract record EventSourceEvent
{
    private EventSourceEvent()
    {
    }

    public sealed record Opened : EventSourceEvent;

    public sealed record Errored : EventSourceEvent;

    /// <summary>A <c>MessageEvent</c> named <paramref name="Type"/>.
    /// <paramref name="Origin"/> is the origin of the stream's final URL.</summary>
    public sealed record Message(string Type, string Data, string LastEventId, string Origin) : EventSourceEvent;
}

/// <summary>
/// The state and connection of one <c>EventSource</c> (HTML Standard §9.2).
/// Members other than the network loop run on the page's script thread.
/// </summary>
public sealed class ScriptEventSource
{
    // The standard leaves the initial reconnection time to the user agent and
    // suggests a few seconds.
    private const long DefaultReconnectionMs = 3000;

    private readonly StarlingUrl _url;
    private readonly CancellationTokenSource _closed = new();
    private FetchReferrer _referrer = new(null, ReferrerPolicy.Unset);
    private ServiceWorkerFetchHandler? _serviceWorker;
    private EventSourceReadyState _state = EventSourceReadyState.Connecting;

    // Read and written only by the network loop.
    private long _reconnectionMs = DefaultReconnectionMs;

    private ScriptEventSource(StarlingUrl url, bool withCredentials)
    {
        _url = url;
        Url = url.ToString();
        WithCredentials = withCredentials;
    }

    /// <summary>The serialized, resolved stream URL.</summary>
    public string Url { get; }

    public bool WithCredentials { get; }

    public ushort ReadyState => (ushort)_state;

    /// <summary>Parses <paramref name="url"/> against <paramref name="baseUrl"/>.
    /// The error is the message of the <c>SyntaxError</c> the constructor throws.</summary>
    public static Result<ScriptEventSource, string> Create(string url, StarlingUrl? baseUrl, bool withCredentials)
    {
        ArgumentNullException.ThrowIfNull(url);
        var parsed = UrlParser.Parse(url, baseUrl);
        return parsed.IsOk
            ? Result<ScriptEventSource, string>.Ok(new ScriptEventSource(parsed.Value, withCredentials))
            : Result<ScriptEventSource, string>.Err($"The URL '{url}' is invalid.");
    }

    /// <summary>Starts fetching the stream. <paramref name="origin"/> is the
    /// document's serialized origin, <paramref name="csp"/> its CSP list,
    /// <paramref name="localFiles"/> its local file guard and <paramref name="referrer"/>
    /// its URL and referrer policy. <paramref name="dispatch"/> runs in posted tasks and fires the event on
    /// the script object.</summary>
    public void Connect(ScriptTaskHost host, Origin origin, CspList csp, LocalFileGuard localFiles, FetchReferrer referrer,
        ServiceWorkerFetchHandler serviceWorker, Action<EventSourceEvent> dispatch)
    {
        ArgumentNullException.ThrowIfNull(referrer);
        ArgumentNullException.ThrowIfNull(serviceWorker);
        _serviceWorker = serviceWorker;
        _referrer = referrer;
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(csp);
        ArgumentNullException.ThrowIfNull(localFiles);
        ArgumentNullException.ThrowIfNull(dispatch);
        var token = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, host.Lifetime).Token;
        var firstRequest = host.TrackPending();
        _ = Task.Run(() => RunAsync(host, origin, csp, localFiles, firstRequest, dispatch, token), CancellationToken.None);
    }

    /// <summary><c>close()</c>: stops the fetch and any reconnection. Tasks
    /// already queued fire nothing.</summary>
    public void Close()
    {
        _state = EventSourceReadyState.Closed;
        _closed.Cancel();
    }

    private async Task RunAsync(ScriptTaskHost host, Origin origin, CspList csp, LocalFileGuard localFiles, IDisposable firstRequest, Action<EventSourceEvent> dispatch, CancellationToken ct)
    {
        var parser = new EventStreamParser();
        var items = new List<EventStreamItem>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                Opened? opened;
                Task<bool> reestablished;
                using (Interlocked.Exchange(ref firstRequest!, null) ?? host.TrackPending())
                {
                    var opening = await OpenAsync(host.Client, origin, csp, localFiles, parser.LastEventId, ct).ConfigureAwait(false);
                    if (opening is Opening.Failed)
                    {
                        PostFail(host, dispatch);
                        return;
                    }

                    opened = opening as Opened;
                    if (opened is null)
                    {
                        reestablished = PostReestablish(host, dispatch);
                    }
                    else
                    {
                        PostAnnounce(host, dispatch);
                        reestablished = Task.FromResult(true);
                    }
                }

                if (opened is not null)
                {
                    await ReadStreamAsync(opened, parser, items, host, dispatch, ct).ConfigureAwait(false);
                    parser.EndOfStream();
                    reestablished = PostReestablish(host, dispatch);
                }

                // "Reestablish the connection": wait the reconnection time and
                // for the queued error task, which runs after the message tasks
                // queued before it. Then reconnect from a task that finds the
                // source still connecting, so a close() from any of those tasks
                // stops it.
                await Task.Delay(TimeSpan.FromMilliseconds(_reconnectionMs), ct).ConfigureAwait(false);
                if (!await reestablished.WaitAsync(ct).ConfigureAwait(false)
                    || !await PostCheck(host, () => _state == EventSourceReadyState.Connecting).WaitAsync(ct).ConfigureAwait(false))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
            // The page disposed its client during teardown.
        }
        finally
        {
            Interlocked.Exchange(ref firstRequest!, null)?.Dispose();
        }
    }

    /// <summary>Reads one response to its end and posts each event.</summary>
    private async Task ReadStreamAsync(Opened opened, EventStreamParser parser, List<EventStreamItem> items,
        ScriptTaskHost host, Action<EventSourceEvent> dispatch, CancellationToken ct)
    {
        await using (opened.Response.ConfigureAwait(false))
        {
            using var owner = MemoryPool<byte>.Shared.Rent(8192);
            var buffer = owner.Memory[..8192];
            try
            {
                int read;
                while ((read = await opened.Body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    parser.Feed(buffer.Span[..read], items);
                    foreach (var item in items)
                    {
                        if (item is EventStreamItem.Retry retry)
                        {
                            _reconnectionMs = retry.Milliseconds;
                        }
                        else if (item is EventStreamItem.Message message)
                        {
                            var ev = new EventSourceEvent.Message(message.Type, message.Data, message.LastEventId, opened.Origin);
                            host.PostTask(() =>
                            {
                                if (_state != EventSourceReadyState.Closed)
                                {
                                    dispatch(ev);
                                }
                            });
                        }
                    }

                    items.Clear();
                }
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                // A dropped connection reestablishes like the end of the stream.
            }
        }
    }

    private void PostAnnounce(ScriptTaskHost host, Action<EventSourceEvent> dispatch) => host.PostTask(() =>
    {
        if (_state == EventSourceReadyState.Closed)
        {
            return;
        }

        _state = EventSourceReadyState.Open;
        dispatch(new EventSourceEvent.Opened());
    });

    /// <summary>Queues the task that announces a reconnection. The result is
    /// false when the task found the source closed.</summary>
    private Task<bool> PostReestablish(ScriptTaskHost host, Action<EventSourceEvent> dispatch) => PostCheck(host, () =>
    {
        if (_state == EventSourceReadyState.Closed)
        {
            return false;
        }

        _state = EventSourceReadyState.Connecting;
        dispatch(new EventSourceEvent.Errored());
        return true;
    });

    /// <summary>Queues <paramref name="step"/> as a task and completes with its
    /// result once the task has run.</summary>
    private static Task<bool> PostCheck(ScriptTaskHost host, Func<bool> step)
    {
        var ran = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PostTask(() =>
        {
            try
            {
                ran.TrySetResult(step());
            }
            catch (Exception ex)
            {
                ran.TrySetException(ex);
                throw;
            }
        });
        return ran.Task;
    }

    private void PostFail(ScriptTaskHost host, Action<EventSourceEvent> dispatch) => host.PostTask(() =>
    {
        if (_state == EventSourceReadyState.Closed)
        {
            return;
        }

        _state = EventSourceReadyState.Closed;
        dispatch(new EventSourceEvent.Errored());
    });

    /// <summary>The result of one attempt to open the stream.</summary>
    private abstract record Opening
    {
        /// <summary>The connection fails and is not reestablished.</summary>
        public sealed record Failed : Opening;

        /// <summary>The transport failed; the connection is reestablished.</summary>
        public sealed record Retry : Opening;
    }

    /// <summary>An accepted response to announce and read.</summary>
    private sealed record Opened(NetworkResponse Response, Stream Body, string Origin) : Opening;

    /// <summary>Fetches the stream in CORS mode and follows redirects. A
    /// refused request, a status other than 200 or another content type fails
    /// the connection.</summary>
    /// <remarks>The credentials mode is "include" with <see cref="WithCredentials"/>
    /// and "same-origin" otherwise, so a cross-origin request without it sends
    /// and stores no cookies.</remarks>
    private async Task<Opening> OpenAsync(
        StarlingHttpClient client, Origin documentOrigin, CspList csp, LocalFileGuard localFiles, string lastEventId, CancellationToken ct)
    {
        var headers = new HttpHeaders();
        headers.Set("Accept", "text/event-stream");
        if (lastEventId.Length > 0)
        {
            // HTML §9.2.3: Fetch headers are byte strings, including when a service worker reads them.
            headers.Set("Last-Event-ID", Ascii.IsValid(lastEventId) ? lastEventId
                : Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(lastEventId)));
        }

        var result = await client.FetchAsync(new NetworkRequest
        {
            Method = "GET",
            Url = _url,
            BlobUrlEntry = null,
            Headers = headers,
            Body = null,
            Origin = documentOrigin,
            Referrer = _referrer.Url,
            ReferrerPolicy = _referrer.Policy,
            Mode = RequestMode.Cors,
            Trigger = RequestTrigger.Page,
            Credentials = WithCredentials ? RequestCredentials.Include : RequestCredentials.SameOrigin,
            Redirect = RequestRedirect.Follow,
            Cache = RequestCache.NoStore,
            Integrity = "",
            UnsafeRequest = false,
            HttpsOnly = false,
            Keepalive = false,
            Metadata = RequestMetadata.ScriptApi(RequestDestination.Empty),
            Csp = csp,
            LocalFiles = localFiles,
            ServiceWorker = _serviceWorker,
        }, ct).ConfigureAwait(false);
        if (result.IsErr)
        {
            return result.Error.Kind == FetchFailureKind.Transport ? new Opening.Retry() : new Opening.Failed();
        }

        var response = result.Value;
        if (response.Status == 200 && response.Body is { } body && response.Url is { } url
            && IsEventStreamType(response.Headers.Get("Content-Type")))
        {
            return new Opened(response, body, UrlComponents.SerializedOrigin(url));
        }

        await response.DisposeAsync().ConfigureAwait(false);
        return new Opening.Failed();
    }

    private static bool IsEventStreamType(string? contentType)
    {
        if (contentType is null)
        {
            return false;
        }

        var semicolon = contentType.IndexOf(';', StringComparison.Ordinal);
        var essence = (semicolon < 0 ? contentType : contentType[..semicolon]).Trim(' ', '\t', '\r', '\n');
        return essence.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase);
    }
}
