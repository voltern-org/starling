// SPDX-License-Identifier: Apache-2.0
using System.Net;

namespace Starling.PageReplay;

internal static class RecordedMessages
{
    /// <summary>The response message that a recording and a replay both hand to the engine, so the engine
    /// reads the same headers and bytes in each.</summary>
    public static HttpResponseMessage ToMessage(RecordedResponse recorded, byte[] body, HttpRequestMessage request)
    {
        var content = new ByteArrayContent(body);
        foreach (var header in recorded.ContentHeaders)
        {
            content.Headers.TryAddWithoutValidation(header.Name, header.Value);
        }

        var message = new HttpResponseMessage((HttpStatusCode)recorded.Status)
        {
            ReasonPhrase = recorded.ReasonPhrase,
            Version = Version.Parse(recorded.HttpVersion),
            Content = content,
            RequestMessage = request,
        };
        foreach (var header in recorded.Headers)
        {
            message.Headers.TryAddWithoutValidation(header.Name, header.Value);
        }

        return message;
    }

    public static string Key(string method, string url) => $"{method} {url}";
}

/// <summary>Sends GET and HEAD requests to the network and stores each response in a snapshot folder.</summary>
internal sealed class RecordingTransport : DelegatingHandler
{
    private static readonly TimeSpan BodyTimeout = TimeSpan.FromSeconds(60);

    private readonly string _directory;
    private readonly RequestLog _log;
    private readonly Lock _gate = new();
    private readonly List<RecordedResponse> _responses = [];
    private readonly List<LocalAnswer> _localAnswers = [];
    private readonly List<FailedRequest> _failed = [];

    public RecordingTransport(string directory, RequestLog log)
        : base(new SocketsHttpHandler
        {
            // The engine follows redirects, keeps cookies and reads decoded bodies, as its own handler is set up.
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            EnableMultipleHttp2Connections = true,
        })
    {
        _directory = directory;
        _log = log;
    }

    public (List<RecordedResponse> Responses, List<LocalAnswer> LocalAnswers, List<FailedRequest> Failed) Recorded()
    {
        lock (_gate)
        {
            return ([.. _responses], [.. _localAnswers], [.. _failed]);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var method = request.Method.Method;
        var url = request.RequestUri!.OriginalString;
        if (LocalAnswers.Handles(request))
        {
            var requestBytes = request.Content is null ? 0 : (await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false)).LongLength;
            lock (_gate)
            {
                _localAnswers.Add(new LocalAnswer(method, url, _log.PageMs, requestBytes));
            }

            _log.Add(RequestOutcome.LocalAnswer, request, 204, 0);
            return LocalAnswers.Answer(request);
        }

        try
        {
            using var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            using var bodyTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bodyTimeout.CancelAfter(BodyTimeout);
            var body = await response.Content.ReadAsByteArrayAsync(bodyTimeout.Token).ConfigureAwait(false);
            var hash = Snapshot.WriteBody(_directory, body);
            RecordedResponse recorded;
            lock (_gate)
            {
                recorded = new RecordedResponse
                {
                    Sequence = _responses.Count + 1,
                    Source = ResponseSource.Record,
                    PageTimeMs = _log.PageMs,
                    Method = method,
                    Url = url,
                    RequestOrigin = RequestLog.Header(request, "Origin"),
                    Status = (int)response.StatusCode,
                    ReasonPhrase = response.ReasonPhrase ?? "",
                    HttpVersion = response.Version.ToString(),
                    ContentType = response.Content.Headers.ContentType?.ToString(),
                    ByteLength = body.LongLength,
                    Sha256 = hash,
                    Headers = Lines(response.Headers.NonValidated),
                    ContentHeaders = Lines(response.Content.Headers.NonValidated),
                };
                _responses.Add(recorded);
            }

            _log.Add(RequestOutcome.Forwarded, request, recorded.Status, body.LongLength);
            return RecordedMessages.ToMessage(recorded, body, request);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            lock (_gate)
            {
                _failed.Add(new FailedRequest(method, url, _log.PageMs, $"{ex.GetType().Name}: {ex.Message}"));
            }

            _log.Add(RequestOutcome.Failed, request, status: null, bytes: null);
            throw;
        }
    }

    internal static List<HeaderLine> Lines(System.Net.Http.Headers.HttpHeadersNonValidated headers)
    {
        var lines = new List<HeaderLine>();
        foreach (var header in headers)
        {
            foreach (var value in header.Value)
            {
                lines.Add(new HeaderLine(header.Key, value));
            }
        }

        return lines;
    }
}

/// <summary>Answers every request from a snapshot. A request the snapshot does not hold fails as a network
/// error and is logged. Nothing goes to the network.</summary>
internal sealed class ReplayTransport : HttpMessageHandler
{
    private readonly Snapshot _snapshot;
    private readonly RequestLog _log;
    private readonly Dictionary<string, Variants> _byKey = new(StringComparer.Ordinal);

    public ReplayTransport(Snapshot snapshot, RequestLog log)
    {
        _snapshot = snapshot;
        _log = log;
        foreach (var response in snapshot.Manifest.Responses)
        {
            var key = RecordedMessages.Key(response.Method, response.Url);
            if (!_byKey.TryGetValue(key, out var variants))
            {
                _byKey[key] = variants = new Variants();
            }

            variants.Add(response);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // A network response never completes inside the call that sent the request.
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        if (LocalAnswers.Handles(request))
        {
            _log.Add(RequestOutcome.LocalAnswer, request, 204, 0);
            return LocalAnswers.Answer(request);
        }

        var key = RecordedMessages.Key(request.Method.Method, request.RequestUri!.OriginalString);
        if (!_byKey.TryGetValue(key, out var variants))
        {
            _log.Add(RequestOutcome.Unrecorded, request, status: null, bytes: null);
            throw new HttpRequestException(HttpRequestError.ConnectionError, $"The snapshot holds no response for {key}.");
        }

        var recorded = variants.Next(RequestLog.Header(request, "Origin"));
        var body = _snapshot.Body(recorded);
        _log.Add(RequestOutcome.Replayed, request, recorded.Status, body.LongLength);
        return RecordedMessages.ToMessage(recorded, body, request);
    }

    /// <summary>The recorded responses for one method and URL. A request takes the next response recorded for
    /// its <c>Origin</c>, and the last one again once they run out. With none for its origin it takes from
    /// all of them.</summary>
    private sealed class Variants
    {
        private readonly Lock _gate = new();
        private readonly List<RecordedResponse> _all = [];
        private readonly Dictionary<string, int> _served = new(StringComparer.Ordinal);

        public void Add(RecordedResponse response) => _all.Add(response);

        public RecordedResponse Next(string? origin)
        {
            lock (_gate)
            {
                var sameOrigin = _all.FindAll(response => response.RequestOrigin == origin);
                var candidates = sameOrigin.Count > 0 ? sameOrigin : _all;
                var cursorKey = sameOrigin.Count > 0 ? origin ?? "" : "\0any";
                _served.TryGetValue(cursorKey, out var served);
                _served[cursorKey] = served + 1;
                return candidates[Math.Min(served, candidates.Count - 1)];
            }
        }
    }
}
