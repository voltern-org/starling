// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Net.Http;

namespace Starling.Bindings;

/// <summary>Beacon §3.2 <c>navigator.sendBeacon(url, data)</c>: a keepalive POST that outlives the document.</summary>
internal static class BeaconBinding
{
    /// <summary>Defines <c>sendBeacon</c> on the realm's <c>Navigator</c> prototype. Without a session fetch group,
    /// <paramref name="keepalive"/> is null and a beacon ends with the document; without a client nothing is sent.</summary>
    public static void Install(JsRuntime runtime, JsObject navigatorPrototype, Document document, KeepaliveGroup? keepalive, StarlingHttpClient? client)
    {
        var realm = runtime.Realm;
        EventTargetBinding.DefineMethod(realm, navigatorPrototype, "sendBeacon", (_, args) =>
        {
            if (args.Length == 0)
            {
                throw new JsThrow(realm.NewTypeError("sendBeacon: 1 argument required, but only 0 present."));
            }

            return JsValue.Boolean(SendBeacon(runtime, document, keepalive, client, args[0], IdlMarshal.Argument(args, 1)));
        }, length: 1);
    }

    private static bool SendBeacon(JsRuntime runtime, Document document, KeepaliveGroup? keepalive, StarlingHttpClient? client,
        JsValue urlValue, JsValue data)
    {
        var realm = runtime.Realm;
        var text = IdlMarshal.ToUsvString(realm, urlValue);
        if (document.ResolveUrl(text) is not { } url)
        {
            throw new JsThrow(realm.NewTypeError($"sendBeacon: failed to parse URL from {text}."));
        }

        if (!url.IsHttp && !url.IsHttps)
        {
            throw new JsThrow(realm.NewTypeError($"sendBeacon: the URL {text} is not an http or https URL."));
        }

        var headers = new HttpHeaders();
        var mode = RequestMode.NoCors;
        ReadOnlyMemory<byte>? body = null;
        if (!data.IsNullish)
        {
            var (extracted, type) = WebFetchBindings.ExtractBody(realm, data, keepalive: true);
            body = extracted.Source ?? ReadOnlyMemory<byte>.Empty;
            if (type is not null)
            {
                if (!FetchHeaderRules.IsCorsSafelistedRequestHeader("Content-Type", type))
                {
                    mode = RequestMode.Cors;
                }

                headers.Set("Content-Type", type);
            }
        }

        if (client is null)
        {
            return false;
        }

        var request = new NetworkRequest
        {
            Method = "POST",
            Url = url,
            BlobUrlEntry = null,
            Headers = headers,
            Body = body,
            Origin = EnvironmentOrigins.Of(realm, document),
            Referrer = WindowBinding.ReferrerSource(realm, document),
            ReferrerPolicy = Js.Hosting.DocumentReferrers.PolicyOf(document),
            EmbedderPolicy = Js.Hosting.DocumentEmbedderPolicies.Of(document),
            Mode = mode,
            Trigger = RequestTrigger.Page,
            Credentials = RequestCredentials.Include,
            Redirect = RequestRedirect.Follow,
            Cache = RequestCache.Default,
            Integrity = "",
            // A Content-Type that is not CORS-safelisted needs a preflight, as browsers send for a beacon.
            UnsafeRequest = true,
            HttpsOnly = false,
            Keepalive = true,
            Metadata = RequestMetadata.ScriptApi(RequestDestination.Empty),
            Csp = EnvironmentPolicies.ForRequest(realm, document),
            LocalFiles = EnvironmentLocalFiles.Of(realm, document),
            ServiceWorker = ServiceWorkerFetch.ForRealm(realm),
        };
        if (keepalive is not null)
        {
            return keepalive.TrySend(request);
        }

        if ((body?.Length ?? 0) > KeepaliveFetches.QuotaBytes)
        {
            return false;
        }

        var lifetime = WebSocketBinding.Lifetime(runtime);
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await client.FetchAsync(request, lifetime).ConfigureAwait(false);
                if (result.IsOk)
                {
                    await result.Value.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }, CancellationToken.None);
        return true;
    }
}
