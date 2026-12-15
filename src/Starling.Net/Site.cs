// SPDX-License-Identifier: Apache-2.0
using Starling.Net.Http.Cookies;
using Starling.Url;

namespace Starling.Net;

/// <summary>
/// [HTML] The site of a tuple origin: its scheme and its host's registrable domain, or its host when it has none.
/// The port does not count. Two values are the same site when they are equal.
/// </summary>
/// <remarks>An opaque origin is its own site and has no value of this type, so it is the same site as nothing
/// here.</remarks>
public sealed record Site
{
    private Site(string scheme, string host)
    {
        Scheme = scheme;
        Host = host;
    }

    public string Scheme { get; }

    /// <summary>The registrable domain, or the host when it has none.</summary>
    public string Host { get; }

    /// <summary>[HTML] "obtain a site" for <paramref name="origin"/>. Null for an opaque origin.</summary>
    public static Site? Of(Origin origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (origin.IsOpaque || UrlParser.Parse(origin.Serialize()) is not { IsOk: true } parsed || parsed.Value.Host is not { } host)
        {
            return null;
        }

        // The public suffix list ignores a trailing dot, but the URL Standard's registrable domain keeps it, so
        // "example.com." is another site.
        return PublicSuffixList.Default.RegistrableDomain(host) is { } registrable
            ? new Site(parsed.Value.Scheme, registrable + (host.EndsWith('.') && !registrable.EndsWith('.') ? "." : ""))
            : new Site(parsed.Value.Scheme, host);
    }

    /// <summary>Whether a document at <paramref name="url"/> would have an origin of this site. A URL with an
    /// opaque origin, such as <c>data:</c> or <c>file:</c>, never does.</summary>
    public bool Contains(global::Starling.Url.Url url) => Of(Origin.Of(url)) == this;

    /// <summary><c>scheme://host</c>.</summary>
    public override string ToString() => Scheme + "://" + Host;
}
