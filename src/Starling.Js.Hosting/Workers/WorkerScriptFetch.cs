// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text;
using Starling.Common;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Js.Hosting.Workers;

/// <summary>The response URL is the base for relative imports after redirects.</summary>
public sealed record WorkerScript(StarlingUrl Url, string Source, ImmutableArray<ContentSecurityPolicy> Policies)
{
    public EmbedderPolicy EmbedderPolicy { get; init; }
    public required bool MutedErrors { get; init; }
}

public enum WorkerScriptKind
{
    Unknown = 0,
    ClassicWorker,
    ModuleWorker,
    ImportedScript,
    ImportedModule,
    ImportedJsonModule,
    ClassicSharedWorker,
    ModuleSharedWorker,
    ImportedTextModule,
}

/// <summary>Fetches worker scripts with the request mode and MIME type rules of HTML §8.1.3.</summary>
public static class WorkerScriptFetch
{
    /// <summary>The largest script body, in bytes. A longer body is a network error.</summary>
    public const int MaxScriptBytes = 64 * 1024 * 1024;

    // MIME Sniffing §4.6: the JavaScript MIME type essences.
    private static readonly FrozenSet<string> JavaScriptEssences = new[]
    {
        "application/ecmascript", "application/javascript", "application/x-ecmascript", "application/x-javascript",
        "text/ecmascript", "text/javascript", "text/javascript1.0", "text/javascript1.1", "text/javascript1.2",
        "text/javascript1.3", "text/javascript1.4", "text/javascript1.5", "text/jscript", "text/livescript",
        "text/x-ecmascript", "text/x-javascript",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>For a <c>blob:</c> URL, <paramref name="blob"/> is the entry it resolved to when
    /// parsed, or null when it resolved to none. Cancellation throws <see cref="OperationCanceledException"/>.</summary>
    public static async Task<Result<WorkerScript, string>> FetchAsync(
        StarlingHttpClient http, StarlingUrl url, BlobUrlEntry? blob, FetchClient client, WorkerScriptKind kind,
        RequestCredentials credentials, RequestCache cache, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(client);
        var destination = kind switch
        {
            WorkerScriptKind.ClassicWorker or WorkerScriptKind.ModuleWorker => RequestDestination.Worker,
            WorkerScriptKind.ClassicSharedWorker or WorkerScriptKind.ModuleSharedWorker => RequestDestination.SharedWorker,
            WorkerScriptKind.ImportedJsonModule => RequestDestination.Json,
            WorkerScriptKind.ImportedTextModule => RequestDestination.Text,
            WorkerScriptKind.ImportedScript or WorkerScriptKind.ImportedModule => RequestDestination.Script,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var metadata = RequestMetadata.ScriptApi(destination);
        if (url.IsHttp || url.IsHttps)
        {
            var mode = kind switch
            {
                WorkerScriptKind.ImportedScript => RequestMode.NoCors,
                WorkerScriptKind.ImportedModule or WorkerScriptKind.ImportedJsonModule or WorkerScriptKind.ImportedTextModule => RequestMode.Cors,
                _ => RequestMode.SameOrigin,
            };
            var request = GuardedFetch.Request(url, client, GuardedFetch.ScriptAccept(destination), mode, credentials, metadata, cache);
            var fetched = await http.FetchSubresourceAsync(request, MaxScriptBytes, ct).ConfigureAwait(false);
            if (fetched.IsErr)
            {
                return Fail(fetched.Error.Message);
            }

            var response = fetched.Value;
            return response.Status is < 200 or > 299 ? Fail($"HTTP {response.Status} for {url}")
                : Checked(response.Url, response.ContentType, response.Body, kind, response.Headers, response.Type == ResponseType.Opaque);
        }

        if (client.Csp.BlocksRequest(metadata, "", url, url, 0))
        {
            return Fail(CspList.BlockedMessage);
        }

        if (url.IsData)
        {
            return DataUrl.TryDecode(url, out var payload)
                ? Checked(url, payload.MediaType, payload.Bytes, kind, null, false)
                : Fail($"Invalid data URL: {url}");
        }

        if (url.IsBlob)
        {
            if (blob is null)
            {
                return Fail($"{url} names no blob");
            }

            if (kind != WorkerScriptKind.ImportedScript && blob.Origin != client.Origin)
            {
                return Fail($"{url} is not same-origin with {client.Origin}");
            }

            return Checked(url, blob.Blob.Type, blob.Blob.Bytes.ToArray(), kind, null, blob.Origin != client.Origin);
        }

        if (url.IsFile)
        {
            var file = await client.LocalFiles.ReadAsync(url, MaxScriptBytes, ct).ConfigureAwait(false);
            return file.IsErr
                ? Fail($"{url} could not be read as a worker script")
                : Checked(url, LocalFileGuard.ContentTypeOf(url), file.Value, kind, null, false);
        }

        return Fail($"Unsupported URL scheme: {url.Scheme}");
    }

    internal static void SetCacheMode(HttpHeaders headers, RequestCache cache)
    {
        if (cache == RequestCache.NoCache)
        {
            headers.Set("Cache-Control", "max-age=0");
        }
        else if (cache != RequestCache.Default)
        {
            throw new ArgumentOutOfRangeException(nameof(cache), cache, "A worker script fetch uses default or no-cache.");
        }
    }

    /// <summary>MIME Sniffing §4.6: whether the essence of a
    /// <c>Content-Type</c> value is a JavaScript MIME type.</summary>
    public static bool IsJavaScriptMimeType(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType))
        {
            return false;
        }

        var semicolon = contentType.IndexOf(';', StringComparison.Ordinal);
        var essence = (semicolon < 0 ? contentType : contentType[..semicolon]).Trim(' ', '\t', '\r', '\n');
        return JavaScriptEssences.Contains(essence);
    }

    private static Result<WorkerScript, string> Checked(
        StarlingUrl url, string? contentType, byte[] body, WorkerScriptKind kind, HttpHeaders? headers, bool mutedErrors)
    {
        // HTML §8.1.4.2 decodes text modules as UTF-8 regardless of MIME type.
        // Only HTTP(S) responses need a MIME check for classic worker entries.
        if (kind == WorkerScriptKind.ImportedJsonModule)
        {
            if (contentType is null || MimeTypeRecord.Parse(contentType) is not { } type || !MimeSniffing.IsJson(type))
            {
                return Fail($"{url} has the MIME type '{contentType}', which is not a JSON MIME type");
            }
        }
        else if (kind != WorkerScriptKind.ImportedTextModule
            && (kind is not (WorkerScriptKind.ClassicWorker or WorkerScriptKind.ClassicSharedWorker) || headers is not null)
            && !IsJavaScriptMimeType(contentType))
        {
            return Fail($"{url} has the MIME type '{contentType}', which is not a JavaScript MIME type");
        }

        return Result<WorkerScript, string>.Ok(new WorkerScript(url, Utf8Decode(body), headers is null ? [] : CspList.PoliciesOf(headers))
        {
            EmbedderPolicy = headers is null ? EmbedderPolicy.UnsafeNone : EmbedderPolicies.FromResponse(headers),
            MutedErrors = mutedErrors,
        });
    }

    // Encoding §6 "UTF-8 decode": a leading byte order mark is dropped.
    internal static string Utf8Decode(byte[] bytes)
    {
        var span = bytes.AsSpan();
        if (span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            span = span[3..];
        }

        return Encoding.UTF8.GetString(span);
    }

    private static Result<WorkerScript, string> Fail(string message) => Result<WorkerScript, string>.Err(message);
}
