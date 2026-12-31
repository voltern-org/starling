// SPDX-License-Identifier: Apache-2.0
using Starling.Common;
using Starling.Net.Fetch;
using Starling.Net.Http;

namespace Starling.Net;

public sealed partial class StarlingHttpClient
{
    internal async Task<Result<int, FetchFailure>> PreloadAsync(NetworkRequest request, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Start fetch before committing the entry. This request may itself
        // consume a preceding preload, but must never wait for itself.
        var delivery = request.Timing.Report is { } report ? new ResourcePreloads.Timing(report) : null;
        var fetch = ReadPreloadAsync(delivery is null ? request
            : request with { Timing = request.Timing with { Report = delivery.Report } }, ct);
        request.Preloads?.Store(request, fetch, delivery);
        var result = await fetch.ConfigureAwait(false);
        return result.IsOk ? Result<int, FetchFailure>.Ok(result.Value.Status)
            : Result<int, FetchFailure>.Err(result.Error);
    }

    private async Task<Result<PreloadedResource, FetchFailure>> ReadPreloadAsync(NetworkRequest request, CancellationToken ct)
    {
        var run = new FetchRun(this, request, keepOpaqueBody: true, navigation: false)
        {
            IntegrityBodyLimit = GuardedFetch.MaxResponseBytes,
        };
        var fetched = await run.RunAsync(ct).ConfigureAwait(false);
        run = run.Winner;
        if (fetched.IsErr)
        {
            return Result<PreloadedResource, FetchFailure>.Err(fetched.Error);
        }

        await using var response = fetched.Value;
        var hasBody = response.Body is not null || run.BufferedBody is not null;
        var bytes = await BufferBodyAsync(response, run.BufferedBody, GuardedFetch.MaxResponseBytes, ct).ConfigureAwait(false);
        response.CompleteTiming(bytes.IsOk ? bytes.Value.LongLength : 0);
        if (bytes.IsErr)
        {
            return Result<PreloadedResource, FetchFailure>.Err(bytes.Error);
        }

        var item = new PreloadedResource(response.Type, response.Status, response.StatusText, response.Headers,
            response.UrlList, run.InternalUrl, hasBody ? bytes.Value : null, response.Opaque);
        return Result<PreloadedResource, FetchFailure>.Ok(item);
    }

    private sealed partial class FetchRun
    {
        private async Task<Result<NetworkResponse, FetchFailure>> ConsumePreloadAsync(
            Task<Result<PreloadedResource, FetchFailure>> pending, CancellationToken ct)
        {
            Result<PreloadedResource, FetchFailure> result;
            try
            {
                result = await pending.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Result<NetworkResponse, FetchFailure>.Err(new(FetchFailureKind.Transport, "The preload was canceled."));
            }

            ct.ThrowIfCancellationRequested();
            if (result.IsErr)
            {
                return Result<NetworkResponse, FetchFailure>.Err(result.Error);
            }

            var item = result.Value;
            // A meta policy can be added after the link. The initial URL was
            // checked by main fetch. Apply the consumer's policy to every hop.
            var redirects = item.Opaque?.UrlList ?? item.Urls;
            for (var i = 0; i < redirects.Count; i++)
            {
                var url = redirects[i];
                if (i == 0 && url == request.Url)
                {
                    continue;
                }
                if (request.Csp.BlocksRequest(request, url, Math.Max(1, i)))
                {
                    return Blocked(Csp.CspList.BlockedMessage);
                }
                if (request.HttpsOnly && !url.IsHttps)
                {
                    return Blocked($"The request allows only https: URLs, not '{url.Scheme}:'.");
                }
            }

            _servedUrl = item.InternalUrl;
            if (item.Type == ResponseType.Opaque && !keepOpaqueBody)
            {
                // Only an element may use an opaque response's internal
                // status, headers and bytes. Preserve its Cache API internals.
                var opaque = item.Opaque is null ? null : item.Opaque with
                {
                    Body = Task.FromResult<OpaqueBody>(item.Body is null ? new OpaqueBody.None() : new OpaqueBody.Buffered(item.Body)),
                };
                return Result<NetworkResponse, FetchFailure>.Ok(
                    new(ResponseType.Opaque, 0, "", new HttpHeaders(), [], null, null, opaque));
            }

            var body = item.Body is null ? null : OpenBufferedBody(item.Body);
            return Result<NetworkResponse, FetchFailure>.Ok(new(item.Type, item.Status, item.StatusText,
                item.Headers, item.Urls, body, owner: null, item.Opaque));
        }
    }
}
