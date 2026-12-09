// SPDX-License-Identifier: Apache-2.0
using System.Net;

namespace Starling.PageReplay;

/// <summary>
/// The requests that never leave the machine, in a recording and in a replay. A snapshot holds only GET and
/// HEAD responses and their preflights. Every other request, such as an analytics beacon POST, gets an empty
/// 204 that passes the CORS check of the page that sent it. So no request body reaches a server.
/// </summary>
internal static class LocalAnswers
{
    public static bool Handles(HttpRequestMessage request)
    {
        if (request.Method == HttpMethod.Get || request.Method == HttpMethod.Head)
        {
            return false;
        }

        if (request.Method == HttpMethod.Options && RequestLog.Header(request, "Access-Control-Request-Method") is { } asked)
        {
            return !asked.Equals("GET", StringComparison.OrdinalIgnoreCase) && !asked.Equals("HEAD", StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    public static HttpResponseMessage Answer(HttpRequestMessage request)
    {
        var response = new HttpResponseMessage(HttpStatusCode.NoContent)
        {
            Version = HttpVersion.Version20,
            RequestMessage = request,
            Content = new ByteArrayContent([]),
        };
        if (RequestLog.Header(request, "Origin") is { } origin)
        {
            response.Headers.TryAddWithoutValidation("Access-Control-Allow-Origin", origin);
            response.Headers.TryAddWithoutValidation("Access-Control-Allow-Credentials", "true");
            response.Headers.TryAddWithoutValidation("Vary", "Origin");
        }

        if (request.Method == HttpMethod.Options)
        {
            if (RequestLog.Header(request, "Access-Control-Request-Method") is { } method)
            {
                response.Headers.TryAddWithoutValidation("Access-Control-Allow-Methods", method);
            }

            if (RequestLog.Header(request, "Access-Control-Request-Headers") is { } headers)
            {
                response.Headers.TryAddWithoutValidation("Access-Control-Allow-Headers", headers);
            }
        }

        return response;
    }
}
