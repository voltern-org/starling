// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Common.Text;
using Starling.Css.Media;
using Starling.Css.Parser;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Url;

namespace Starling.Engine;

internal sealed partial class LinkResourceLoader
{
    // HTML §4.2.4. Link fields apply to a navigation's final response. They
    // start before the first parser consumer, without a DOM node or an event.
    internal static void StartHeaderPreloads(ScriptFetcher scripts, MediaContext media, CancellationToken ct)
    {
        if (scripts.Client.Preloads?.TakeLinkHeader() is { } header)
        {
            scripts.HeaderModules = StartHeaderPreloads(header, scripts.Http, scripts.Client,
                scripts.FetchSourceAsync, media, scripts.InitialFontSize, ct);
        }
    }

    internal sealed record HeaderModule(Url.Url Url, RequestDestination Destination, Task<ScriptSource?> Fetch);

    internal static List<HeaderModule>? StartHeaderPreloads(string header, StarlingHttpClient http, FetchClient client,
        ScriptFetcherDelegate fetchScript, MediaContext media, double initialFontSize, CancellationToken ct)
    {
        // A target takes at least "<>", and a parameter at least ";x".
        var parts = new int[checked(header.Length * 2)];
        var count = LinkHeaderParser.Parse(header, parts);
        List<Task>? fetches = null;
        List<HeaderModule>? modules = null;
        for (var phase = 0; phase < 2; phase++)
        {
            for (var index = 0; index < count;)
            {
                var target = header.AsSpan()[parts[index + 2]..parts[index + 3]];
                index += 4;
                var start = index;
                while (index < count && parts[index] >= 0)
                {
                    index += 4;
                }
                var attributes = new HeaderAttributes(header, parts.AsSpan(start, index - start));
                if (attributes.HasMedia != (phase == 1) || attributes.Get("anchor") is not null)
                {
                    continue;
                }
                var rel = HtmlLinkElements.ParseRel(attributes.Get("rel").AsSpan());
                var module = (rel & HtmlLinkElements.Relationships.ModulePreload) != 0
                    && (rel & HtmlLinkElements.Relationships.Preload) == 0;
                if (!module && (rel & HtmlLinkElements.Relationships.Preload) == 0)
                {
                    continue;
                }
                if (attributes.Get("media") is { Length: > 0 } query
                    && !MediaQueryEvaluator.Evaluate(MediaQueryParser.ParseList(new CssParser(query).ParseComponentValueList()), media))
                {
                    continue;
                }
                var name = attributes.Get("as");
                var preload = module ? Preload.None : ParseDestination(name.AsSpan());
                if (!module && preload == Preload.None)
                {
                    break;
                }
                if (!module && MatchPreloadType(preload, attributes.Get("type")) == Preload.None)
                {
                    continue;
                }
                var destination = module ? ModuleDestination(name) : RequestDestinationOf(preload);
                if (destination is null)
                {
                    continue;
                }

                var href = target.ToString();
                if (preload == Preload.Image && attributes.Get("imagesrcset") is { Length: > 0 } sources
                    && attributes.Get("imagesizes") is { } sizes)
                {
                    href = Srcset.Select(sources, sizes, href, media.ViewportWidthPx, initialFontSize, media.Resolution, media).Url;
                }
                if (string.IsNullOrEmpty(href) || UrlParser.Parse(href, client.Url) is not { IsOk: true } parsed)
                {
                    continue;
                }
                var owner = client;
                if (attributes.Get("referrerpolicy") is { } policy && FetchKeywords.TryParsePolicyHeader(policy, out var parsedPolicy))
                {
                    owner = owner with { ReferrerPolicy = new LiveReferrerPolicy(parsedPolicy) };
                }
                var cors = attributes.Get("crossorigin") switch
                {
                    "" => CorsSettings.Anonymous,
                    { } value when AsciiCase.EqualsIgnoreCase(value, "anonymous") => CorsSettings.Anonymous,
                    { } value when AsciiCase.EqualsIgnoreCase(value, "use-credentials") => CorsSettings.UseCredentials,
                    _ => CorsSettings.NoCors,
                };
                var metadata = new RequestMetadata(destination.Value, attributes.Get("nonce") ?? "", ParserMetadata.None)
                {
                    InitiatorType = module ? "script" : "link",
                    IntegrityMetadata = attributes.Get("integrity"),
                };
                if (module)
                {
                    var mode = cors == CorsSettings.UseCredentials ? cors : CorsSettings.Anonymous;
                    var fetch = fetchScript(parsed.Value, mode, metadata, owner.Csp, owner.ReferrerPolicy.Value, owner.LocalFiles, ct);
                    (modules ??= []).Add(new HeaderModule(parsed.Value, destination.Value, fetch));
                    (fetches ??= []).Add(fetch);
                }
                else
                {
                    (fetches ??= []).Add(FetchPreloadAsync(http, owner, parsed.Value, cors, metadata, ct));
                }
            }
        }
        if (fetches is not null && client.Preloads is { } map)
        {
            map.HeaderFetches = Task.WhenAll(fetches);
        }
        return modules;
    }

    // A module can finish before the realm exists. Register the completed
    // source only on that realm's event loop, as for link elements.
    internal void QueueHeaderModules(List<HeaderModule>? modules)
    {
        if (modules is null)
        {
            return;
        }
        lock (_pending)
        {
            foreach (var module in modules)
            {
                _pending.Add(new Request(null, module.Fetch, () =>
                    module.Fetch.IsCompletedSuccessfully && module.Fetch.Result is { } source
                    && _session.PreloadModule(module.Url, source, module.Destination), null));
                PageLoop.SignalWhenDone(_workQueued, module.Fetch);
            }
        }
    }

    // Snapshot rendering also waits on documents that need no script realm.
    internal static async Task WaitForHeaderPreloadsAsync(FetchClient client, CancellationToken ct)
    {
        if (client.Preloads?.HeaderFetches is { IsCompleted: false } loading)
        {
            await loading.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            ct.ThrowIfCancellationRequested();
        }
    }

    private readonly ref struct HeaderAttributes(ReadOnlySpan<char> input, ReadOnlySpan<int> fields)
    {
        private readonly ReadOnlySpan<char> _input = input;
        private readonly ReadOnlySpan<int> _fields = fields;

        internal bool HasMedia => Find("media") >= 0 || Find("imagesrcset") >= 0 || Find("srcset") >= 0;

        private int Find(string name)
        {
            for (var i = 0; i < _fields.Length; i += 4)
            {
                if (AsciiCase.EqualsIgnoreCase(_input[_fields[i].._fields[i + 1]], name))
                {
                    return i;
                }
            }
            return -1;
        }

        internal string? Get(string name)
        {
            var index = Find(name);
            if (index < 0)
            {
                return null;
            }

            var value = _input[_fields[index + 2].._fields[index + 3]];
            if (value.IsEmpty || value[0] != '"')
            {
                return value.ToString();
            }
            value = value[1..^1];
            if (!value.Contains('\\'))
            {
                return value.ToString();
            }

            var unescaped = new StringBuilder(value.Length);
            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] == '\\')
                {
                    i++;
                }
                unescaped.Append(value[i]);
            }
            return unescaped.ToString();
        }
    }
}
