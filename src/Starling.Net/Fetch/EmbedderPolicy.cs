// SPDX-License-Identifier: Apache-2.0
using System.Text.RegularExpressions;
using Starling.Net.Http;

namespace Starling.Net.Fetch;

public enum EmbedderPolicy
{
    UnsafeNone,
    RequireCorp,
    Credentialless,
}

public static partial class EmbedderPolicies
{
    /// <summary>HTML §7.1.4.1. The caller supplies the response headers of a secure context.</summary>
    public static EmbedderPolicy FromResponse(HttpHeaders headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var value = headers.GetSingle("Cross-Origin-Embedder-Policy");
        if (value is null)
        {
            return EmbedderPolicy.UnsafeNone;
        }

        var token = value.AsSpan();
        if (token.IndexOf(';') is var start and >= 0)
        {
            if (!Parameters().IsMatch(token[start..]))
            {
                return EmbedderPolicy.UnsafeNone;
            }

            token = token[..start];
        }

        return token switch
        {
            "require-corp" => EmbedderPolicy.RequireCorp,
            "credentialless" => EmbedderPolicy.Credentialless,
            _ => EmbedderPolicy.UnsafeNone,
        };
    }

    // RFC 8941 §3.1.2: an invalid parameter invalidates the whole item, even if unused.
    [GeneratedRegex("""\A(?:; *[a-z*][a-z0-9_.*-]*(?:=(?:[a-zA-Z*][a-zA-Z0-9!#$%&'*+.^_`|~:/-]*|"(?:[ !#-\[\]-~]|\\["\\])*"|\?[01]|-?[0-9]{1,15}|-?[0-9]{1,12}\.[0-9]{1,3}|:[A-Za-z0-9+/=]*:))?)+\z""", RegexOptions.NonBacktracking)]
    internal static partial Regex Parameters();
}
