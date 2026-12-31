// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using System.Globalization;
using Starling.Common;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Origin = global::Starling.Url.Origin;

namespace Starling.Net;

public sealed partial class StarlingHttpClient
{
    private sealed partial class FetchRun
    {
        private bool _timingStarted;
        private bool _timingFailed;
        private bool _cacheHit;
        private bool _revalidated;

        private async Task<Result<NetworkResponse, FetchFailure>> RunTimedAsync(CancellationToken ct)
        {
            Result<NetworkResponse, FetchFailure> result;
            try
            {
                result = await RunCoreAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Winner.ReportTiming(null);
                throw;
            }

            Winner.ReportTiming(result.IsOk ? result.Value : null);
            return result;
        }

        // Fetch §4.11. A failed check is sticky through the rest of the redirect chain.
        private bool TimingAllowed(HttpHeaders headers)
        {
            if (_timingFailed)
            {
                return false;
            }
            if (_tainting == Tainting.Basic
                && (request.Mode != RequestMode.Navigate || Origin.Of(Current) == request.Origin))
            {
                return true;
            }

            var origin = SerializedOrigin;
            foreach (var value in FetchHeaderRules.ListValues(headers, "Timing-Allow-Origin"))
            {
                if (value.SequenceEqual("*") || value.SequenceEqual(origin))
                {
                    return true;
                }
            }
            return false;
        }

        private void ReportTiming(NetworkResponse? response)
        {
            if (!_timingStarted || request.Timing.Report is not { } report)
            {
                return;
            }

            var url = request.Url;
            if (url.Username is not null || url.Password is not null)
            {
                url = url with { Username = null, Password = null };
            }
            var entry = new ResourceTimingInfo(url.ToString(), request.Timing.InitiatorType, _firstFetchStart, 0)
            {
                RenderBlocking = request.Timing.RenderBlocking,
            };
            if (response is null)
            {
                report(entry with { End = Stopwatch.GetTimestamp() });
                return;
            }

            // Fetch §4.1. TAO gates network milestones. The response type gates
            // body and status information separately, including for CORS responses.
            if (!_timingFailed)
            {
                entry = entry with
                {
                    Fetch = Timing(Stopwatch.GetTimestamp()) with
                    {
                        Redirects = _urlList.Count > 1
                            ? new RedirectTiming(_firstFetchStart, _redirectEnd, _urlList.Count - 1) : null,
                    },
                    DeliveryType = _cacheHit || _revalidated ? "cache" : string.Empty,
                    NextHopProtocol = Security?.Protocol switch
                    {
                        "HTTP/1.0" => "http/1.0",
                        "HTTP/1.1" => "http/1.1",
                        "HTTP/2" or "HTTP/2.0" => "h2",
                        "HTTP/3" or "HTTP/3.0" => "h3",
                        _ => string.Empty,
                    },
                };
            }
            // A navigation returns a basic response to its own document. A
            // container may read its sizes only with permission, and its status
            // and MIME type only for a same-origin redirect chain.
            var exposeBody = response.Type is ResponseType.Basic or ResponseType.Cors
                && (!navigation || !_timingFailed);
            var exposeStatus = !navigation || !_crossOriginRedirect && request.Origin == Origin.Of(Current);
            long? encodedLength = null;
            if (exposeBody)
            {
                var headers = response.Headers;
                var encoding = headers.GetFirst("Content-Encoding") ?? string.Empty;
                if (encoding.Length > 0
                    && long.TryParse(headers.GetFirst("Content-Length"), NumberStyles.None, CultureInfo.InvariantCulture, out var length))
                {
                    encodedLength = length;
                }
                entry = entry with
                {
                    ResponseStatus = exposeStatus ? response.Status : 0,
                    ContentType = exposeStatus && headers.GetFirst("Content-Type") is { } type && MimeTypeRecord.Parse(type) is { } mime
                        ? MimeSniffing.Minimize(mime) : string.Empty,
                    ContentEncoding = encoding is "br" or "deflate" or "gzip" or "zstd" ? encoding : string.Empty,
                };
            }

            response.Track(new ResourceTimingTransfer(entry, report, exposeBody, _cacheHit, _revalidated, encodedLength));
            if (response.Body is null || BufferedBody is not null)
            {
                response.CompleteTiming(BufferedBody?.LongLength ?? 0);
            }
        }
    }
}
