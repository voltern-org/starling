// SPDX-License-Identifier: Apache-2.0
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Net.Csp;

/// <summary>What violated a policy (CSP §2.4 "resource").</summary>
public abstract record CspResource
{
    private CspResource()
    {
    }

    public sealed record Url(StarlingUrl Value) : CspResource;

    public sealed record Inline : CspResource;

    public sealed record Eval : CspResource;

    public sealed record WasmEval : CspResource;

    public sealed record TrustedTypesPolicy : CspResource;

    public sealed record TrustedTypesSink : CspResource;

    /// <summary>The null resource of a blocked WebRTC connection (CSP §4.3.1).</summary>
    public sealed record WebRtc : CspResource;

    /// <summary>CSP §5.2 "obtain the blockedURI of a violation's resource".</summary>
    public string BlockedUri => this switch
    {
        Url url => StripForReport(url.Value),
        Inline => "inline",
        Eval => "eval",
        WasmEval => "wasm-eval",
        TrustedTypesPolicy => "trusted-types-policy",
        WebRtc => "",
        _ => "trusted-types-sink",
    };

    /// <summary>CSP §5.4 "strip URL for use in reports".</summary>
    public static string StripForReport(StarlingUrl url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsHttp && !url.IsHttps)
        {
            return url.Scheme;
        }

        return (url with { Fragment = null, Username = null, Password = null }).ToString();
    }
}

/// <summary>A violation of one policy (CSP §2.4). The reporter adds the
/// global's URL and the element the event fires at.</summary>
/// <param name="Policy">The violated policy. Its disposition says whether the action was blocked.</param>
/// <param name="EffectiveDirective">The directive name, such as <c>script-src-elem</c>.</param>
/// <param name="Resource">What violated the policy.</param>
public sealed record CspViolation(ContentSecurityPolicy Policy, string EffectiveDirective, CspResource Resource)
{
    /// <summary>The first 40 characters of the violating source, or empty without <c>'report-sample'</c>.</summary>
    public string Sample { get; init; } = "";
}
