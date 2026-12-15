// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using Starling.Net.Csp;

namespace Starling.Net.Fetch;

/// <summary>A request's mode (Fetch Standard §2.2.5).</summary>
public enum RequestMode
{
    Cors,
    SameOrigin,
    NoCors,
    Navigate,
}

/// <summary>A request's credentials mode: whether cookies are sent and stored.</summary>
public enum RequestCredentials
{
    SameOrigin,
    Omit,
    Include,
}

/// <summary>A request's cache mode. Starling has no HTTP cache, so only the
/// request headers that a mode adds reach the network.</summary>
public enum RequestCache
{
    Default,
    NoStore,
    Reload,
    NoCache,
    ForceCache,
    OnlyIfCached,
}

/// <summary>A request's redirect mode.</summary>
public enum RequestRedirect
{
    Follow,
    Error,
    Manual,
}

/// <summary>A referrer policy (Referrer Policy §3). <see cref="Unset"/> is the
/// empty string, which means the default policy.</summary>
public enum ReferrerPolicy
{
    Unset,
    NoReferrer,
    NoReferrerWhenDowngrade,
    SameOrigin,
    Origin,
    StrictOrigin,
    OriginWhenCrossOrigin,
    StrictOriginWhenCrossOrigin,
    UnsafeUrl,
}

/// <summary>A response's type (Fetch Standard §2.2.6).</summary>
public enum ResponseType
{
    Basic,
    Cors,
    Default,
    Error,
    Opaque,
    OpaqueRedirect,
}

/// <summary>The Web IDL keywords of the fetch enumerations.</summary>
public static class FetchKeywords
{
    public static string Of(RequestDestination value) => value switch
    {
        RequestDestination.Empty => "",
        RequestDestination.Audio => "audio",
        RequestDestination.Embed => "embed",
        RequestDestination.Font => "font",
        RequestDestination.Frame => "frame",
        RequestDestination.IFrame => "iframe",
        RequestDestination.Image => "image",
        RequestDestination.Manifest => "manifest",
        RequestDestination.Object => "object",
        RequestDestination.Script => "script",
        RequestDestination.SharedWorker => "sharedworker",
        RequestDestination.Style => "style",
        RequestDestination.Track => "track",
        RequestDestination.Video => "video",
        RequestDestination.Worker => "worker",
        RequestDestination.Document => "document",
        RequestDestination.Json => "json",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static string Of(RequestMode value) => value switch
    {
        RequestMode.Cors => "cors",
        RequestMode.SameOrigin => "same-origin",
        RequestMode.NoCors => "no-cors",
        RequestMode.Navigate => "navigate",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static string Of(RequestCredentials value) => value switch
    {
        RequestCredentials.SameOrigin => "same-origin",
        RequestCredentials.Omit => "omit",
        RequestCredentials.Include => "include",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static string Of(RequestCache value) => value switch
    {
        RequestCache.Default => "default",
        RequestCache.NoStore => "no-store",
        RequestCache.Reload => "reload",
        RequestCache.NoCache => "no-cache",
        RequestCache.ForceCache => "force-cache",
        RequestCache.OnlyIfCached => "only-if-cached",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static string Of(RequestRedirect value) => value switch
    {
        RequestRedirect.Follow => "follow",
        RequestRedirect.Error => "error",
        RequestRedirect.Manual => "manual",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static string Of(ReferrerPolicy value) => value switch
    {
        ReferrerPolicy.Unset => "",
        ReferrerPolicy.NoReferrer => "no-referrer",
        ReferrerPolicy.NoReferrerWhenDowngrade => "no-referrer-when-downgrade",
        ReferrerPolicy.SameOrigin => "same-origin",
        ReferrerPolicy.Origin => "origin",
        ReferrerPolicy.StrictOrigin => "strict-origin",
        ReferrerPolicy.OriginWhenCrossOrigin => "origin-when-cross-origin",
        ReferrerPolicy.StrictOriginWhenCrossOrigin => "strict-origin-when-cross-origin",
        ReferrerPolicy.UnsafeUrl => "unsafe-url",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static string Of(ResponseType value) => value switch
    {
        ResponseType.Basic => "basic",
        ResponseType.Cors => "cors",
        ResponseType.Default => "default",
        ResponseType.Error => "error",
        ResponseType.Opaque => "opaque",
        ResponseType.OpaqueRedirect => "opaqueredirect",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    private static readonly FrozenDictionary<string, RequestDestination> Destinations = Keywords<RequestDestination>(Of);
    private static readonly FrozenDictionary<string, RequestMode> Modes = Keywords<RequestMode>(Of);
    private static readonly FrozenDictionary<string, RequestCredentials> Credentials = Keywords<RequestCredentials>(Of);
    private static readonly FrozenDictionary<string, RequestCache> Caches = Keywords<RequestCache>(Of);
    private static readonly FrozenDictionary<string, RequestRedirect> Redirects = Keywords<RequestRedirect>(Of);
    private static readonly FrozenDictionary<string, ReferrerPolicy> Policies = Keywords<ReferrerPolicy>(Of);

    private static FrozenDictionary<string, T> Keywords<T>(Func<T, string> of) where T : struct, Enum =>
        Enum.GetValues<T>().ToFrozenDictionary(of, StringComparer.Ordinal);

    public static bool TryParse(string keyword, out RequestDestination value) => TryParse(keyword, Destinations, out value);

    public static bool TryParse(string keyword, out RequestMode value) => TryParse(keyword, Modes, out value);

    public static bool TryParse(string keyword, out RequestCredentials value) => TryParse(keyword, Credentials, out value);

    public static bool TryParse(string keyword, out RequestCache value) => TryParse(keyword, Caches, out value);

    public static bool TryParse(string keyword, out RequestRedirect value) => TryParse(keyword, Redirects, out value);

    public static bool TryParse(string keyword, out ReferrerPolicy value) => TryParse(keyword, Policies, out value);

    internal static bool TryParsePolicyHeader(ReadOnlySpan<char> token, out ReferrerPolicy policy)
    {
        // Header keywords are case-insensitive. The Web IDL parser is case-sensitive.
        Span<char> lower = stackalloc char["strict-origin-when-cross-origin".Length];
        var length = token.ToLowerInvariant(lower);
        if (length <= 0)
        {
            policy = default;
            return false;
        }

        return Policies.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(lower[..length], out policy);
    }

    private static bool TryParse<T>(string keyword, FrozenDictionary<string, T> keywords, out T value) where T : struct
    {
        if (keyword is null)
        {
            value = default;
            return false;
        }

        return keywords.TryGetValue(keyword, out value);
    }
}

/// <summary>The states of an HTML CORS settings attribute such as <c>crossorigin</c> (HTML §2.5.4).</summary>
public enum CorsSettings
{
    /// <summary>The attribute is missing: the request is no-cors.</summary>
    NoCors,

    /// <summary>CORS, with credentials only to the same origin.</summary>
    Anonymous,

    /// <summary>CORS, with credentials to any origin.</summary>
    UseCredentials,
}

/// <summary>Reads a CORS settings attribute.</summary>
public static class CorsSettingsAttribute
{
    /// <summary>The state of an attribute value. Null means the attribute is
    /// missing. An invalid or empty value is <see cref="CorsSettings.Anonymous"/>.</summary>
    public static CorsSettings Parse(string? value) => value switch
    {
        null => CorsSettings.NoCors,
        _ when value.Equals("use-credentials", StringComparison.OrdinalIgnoreCase) => CorsSettings.UseCredentials,
        _ => CorsSettings.Anonymous,
    };
}
