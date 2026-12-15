// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Runtime.CompilerServices;
using Starling.Net;
using Starling.Url;

namespace Starling.Bindings;

/// <summary>HTML "obtain a site", as a string that compares equal for two origins of one site.</summary>
internal static class Sites
{
    private static readonly ConditionalWeakTable<Origin, string> OpaqueSites = [];
    private static long s_lastOpaqueSite;

    /// <summary>A tuple origin's site is its scheme and its host's registrable domain, or its host
    /// when it has none. An opaque origin is its own site, so two opaque origins never share one.</summary>
    public static string Of(Origin origin)
    {
        if (Site.Of(origin) is { } site)
        {
            return site.ToString();
        }

        // Keyed by the origin object, so every user of one opaque origin finds the same site.
        return OpaqueSites.GetValue(origin, static _ =>
            "\0opaque " + Interlocked.Increment(ref s_lastOpaqueSite).ToString(CultureInfo.InvariantCulture));
    }
}
