// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using System.Text.Json;
using Starling.Js.Hosting;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Starling.Net.Http.Cookies;
using Starling.Url;

namespace Starling.Bindings;

/// <summary>WebAuthn §5.11.1 related origins validation procedure, which reads
/// the RP ID's <c>/.well-known/webauthn</c> document through the page's HTTP client.</summary>
internal static class WebAuthnRelatedOrigins
{
    /// <summary>maxLabels: the registrable origin labels that client policy
    /// allows. §5.11 requires at least five; Starling allows exactly five.</summary>
    internal const int MaxLabels = 5;

    private static readonly ConditionalWeakTable<JsRealm, StarlingHttpClient> Clients = [];

    /// <summary>Records the client that fetches the well-known documents for
    /// <paramref name="realm"/>. A realm without one does not support related
    /// origin requests.</summary>
    internal static void Install(JsRealm realm, StarlingHttpClient? http)
    {
        if (http is not null)
        {
            Clients.AddOrUpdate(realm, http);
        }
    }

    /// <summary>§5.11.1: true when the well-known document of
    /// <paramref name="rpIdRequested"/> lists the caller's origin within the
    /// first <see cref="MaxLabels"/> registrable origin labels. Any fetch or
    /// format failure is false, which the caller turns into SecurityError.</summary>
    internal static async Task<bool> ValidateAsync(JsRealm realm, string rpIdRequested, CancellationToken ct)
    {
        if (!Clients.TryGetValue(realm, out var http)
            || UrlParser.Parse("https://" + rpIdRequested + "/.well-known/webauthn") is not { IsOk: true } parsed)
        {
            return false;
        }

        var callerOrigin = WindowProxies.OriginOf(realm);
        var request = new NetworkRequest
        {
            Method = "GET",
            Url = parsed.Value,
            BlobUrlEntry = null,
            Headers = new HttpHeaders(),
            Body = null,
            Origin = callerOrigin,
            Referrer = null,
            ReferrerPolicy = ReferrerPolicy.NoReferrer,
            Mode = RequestMode.NoCors,
            Trigger = RequestTrigger.Page,
            Credentials = RequestCredentials.Omit,
            Redirect = RequestRedirect.Follow,
            Cache = RequestCache.Default,
            Integrity = "",
            UnsafeRequest = false,
            Keepalive = false,
            ServiceWorker = null,
            Metadata = RequestMetadata.ScriptApi(RequestDestination.Empty),

            // The user agent fetches the document, so the page's policies do not apply.
            Csp = new CspList(new CspSelfOrigin(callerOrigin, null), []),
            LocalFiles = EnvironmentLocalFiles.Of(realm, WindowBinding.AssociatedDocument(realm)),
            HttpsOnly = true,
        };
        try
        {
            var fetched = await http.FetchSubresourceAsync(request, GuardedFetch.MaxResponseBytes, ct).ConfigureAwait(false);
            return fetched.IsOk && Lists(fetched.Value, callerOrigin);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false;
        }
    }

    // §5.11.1 steps 3 to 8 for a fetched response.
    private static bool Lists(SubresourceResponse response, Origin callerOrigin)
    {
        if (response.Status != 200 || response.ContentType is null || MimeTypeRecord.Parse(response.ContentType)?.Essence != "application/json")
        {
            return false;
        }

        ReadOnlyMemory<byte> body = response.Body;
        if (body.Span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            body = body[3..];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("origins", out var origins)
                || origins.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            List<string> items = [];
            foreach (var item in origins.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                items.Add(item.GetString()!);
            }

            return Contains(items, callerOrigin);
        }
    }

    // §5.11.1 steps 6 to 8.
    private static bool Contains(List<string> origins, Origin callerOrigin)
    {
        HashSet<string> labelsSeen = new(StringComparer.Ordinal);
        foreach (var originItem in origins)
        {
            if (UrlParser.Parse(originItem) is not { IsOk: true } parsed)
            {
                continue;
            }

            var origin = Origin.Of(parsed.Value);
            if (RelyingPartyIds.EffectiveDomain(origin) is not { } domain
                || PublicSuffixList.Default.RegistrableDomain(domain) is not { } registrable)
            {
                continue;
            }

            // The registrable origin label: the first label of the registrable domain.
            var dot = registrable.IndexOf('.');
            var label = dot < 0 ? registrable : registrable[..dot];
            if (label.Length == 0)
            {
                continue;
            }

            if (labelsSeen.Count >= MaxLabels && !labelsSeen.Contains(label))
            {
                continue;
            }

            if (callerOrigin == origin)
            {
                return true;
            }

            if (labelsSeen.Count < MaxLabels)
            {
                labelsSeen.Add(label);
            }
        }

        return false;
    }
}
