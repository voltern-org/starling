// SPDX-License-Identifier: Apache-2.0
using Starling.Net.Http;

namespace Starling.Net.Fetch;

/// <summary>[HTML] An opener policy value (HTML §7.1.3).</summary>
public enum OpenerPolicy
{
    UnsafeNone,
    SameOriginAllowPopups,
    SameOrigin,

    /// <summary><c>same-origin</c> with an embedder policy compatible with cross-origin isolation.</summary>
    SameOriginPlusCoep,
    NoopenerAllowPopups,
}

public static class OpenerPolicies
{
    /// <summary>HTML §7.1.3.1 "obtain an opener policy" for the enforced value. The caller supplies the response
    /// headers of a secure context and the response's embedder policy. Report-only values are not read.</summary>
    public static OpenerPolicy FromResponse(HttpHeaders headers, EmbedderPolicy embedderPolicy)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var value = headers.GetSingle("Cross-Origin-Opener-Policy");
        if (value is null)
        {
            return OpenerPolicy.UnsafeNone;
        }

        var token = value.AsSpan();
        if (token.IndexOf(';') is var start and >= 0)
        {
            if (!EmbedderPolicies.Parameters().IsMatch(token[start..]))
            {
                return OpenerPolicy.UnsafeNone;
            }

            token = token[..start];
        }

        return token switch
        {
            "same-origin" => embedderPolicy is EmbedderPolicy.RequireCorp or EmbedderPolicy.Credentialless
                ? OpenerPolicy.SameOriginPlusCoep
                : OpenerPolicy.SameOrigin,
            "same-origin-allow-popups" => OpenerPolicy.SameOriginAllowPopups,
            "noopener-allow-popups" => OpenerPolicy.NoopenerAllowPopups,
            _ => OpenerPolicy.UnsafeNone,
        };
    }
}
