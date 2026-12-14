// SPDX-License-Identifier: Apache-2.0
using Starling.Net.Http;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Net.Fetch;

/// <summary>The referrer a client's request names, and the policy of its policy container.</summary>
/// <param name="Url">The client's URL, or null for no referrer.</param>
/// <param name="Policy">The client's referrer policy; <see cref="ReferrerPolicy.Unset"/> means the default.</param>
public sealed record FetchReferrer(StarlingUrl? Url, ReferrerPolicy Policy);

/// <summary>The referrer policy of a document's policy container. A
/// <c>&lt;meta name=referrer&gt;</c> can change it after the document opens,
/// so a fetch reads it when it starts.</summary>
public sealed class LiveReferrerPolicy(ReferrerPolicy value)
{
    /// <summary><see cref="ReferrerPolicy.Unset"/> means the default policy.</summary>
    public ReferrerPolicy Value { get; set; } = value;
}

/// <summary>Referrer Policy §8 and the origin predicates it uses.</summary>
public static class Referrers
{
    private const int MaxReferrerLength = 4096;

    /// <summary>The default referrer policy of Starling.</summary>
    public const ReferrerPolicy DefaultPolicy = ReferrerPolicy.StrictOriginWhenCrossOrigin;

    /// <summary>"Determine request's referrer": the value of the <c>Referer</c>
    /// header, or null to send none. <paramref name="referrer"/> is the URL the
    /// request names as its referrer; null means no referrer.</summary>
    public static string? Determine(ReferrerPolicy policy, StarlingUrl? referrer, StarlingUrl currentUrl)
    {
        ArgumentNullException.ThrowIfNull(currentUrl);
        if (referrer is null || IsLocalScheme(referrer))
        {
            return null;
        }

        if (policy == ReferrerPolicy.Unset)
        {
            policy = DefaultPolicy;
        }

        // Resolve the cross-origin policies before serializing either form.
        if (policy is ReferrerPolicy.SameOrigin or ReferrerPolicy.OriginWhenCrossOrigin or ReferrerPolicy.StrictOriginWhenCrossOrigin)
        {
            policy = Origin.Of(referrer) == Origin.Of(currentUrl) ? ReferrerPolicy.UnsafeUrl : policy switch
            {
                ReferrerPolicy.SameOrigin => ReferrerPolicy.NoReferrer,
                ReferrerPolicy.OriginWhenCrossOrigin => ReferrerPolicy.Origin,
                _ => ReferrerPolicy.StrictOrigin,
            };
        }

        if (policy == ReferrerPolicy.NoReferrer
            || (policy is not (ReferrerPolicy.Origin or ReferrerPolicy.UnsafeUrl)
                && referrer.IsPotentiallyTrustworthy && !currentUrl.IsPotentiallyTrustworthy))
        {
            return null;
        }

        if (policy is not (ReferrerPolicy.Origin or ReferrerPolicy.StrictOrigin)
            && (long)referrer.Path.Length + (referrer.Query?.Length ?? 0) <= MaxReferrerLength)
        {
            var stripped = referrer.Username is null && referrer.Password is null && referrer.Fragment is null
                ? referrer
                : referrer with { Username = null, Password = null, Fragment = null };
            var text = stripped.ToString();
            if (text.Length <= MaxReferrerLength)
            {
                return text;
            }
        }

        var origin = referrer with { Username = null, Password = null, Fragment = null, Path = "/", Query = null };
        return origin.ToString();
    }

    /// <summary>"Parse a referrer policy from a Referrer-Policy header": the
    /// last recognized token, or <see cref="ReferrerPolicy.Unset"/>.</summary>
    public static ReferrerPolicy ParseHeader(HttpHeaders headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var policy = ReferrerPolicy.Unset;
        foreach (var token in FetchHeaderRules.ListValues(headers, "Referrer-Policy"))
        {
            if (FetchKeywords.TryParsePolicyHeader(token, out var parsed) && parsed != ReferrerPolicy.Unset)
            {
                policy = parsed;
            }
        }

        return policy;
    }

    private static bool IsLocalScheme(StarlingUrl url) => url.Scheme is "about" or "blob" or "data";
}
