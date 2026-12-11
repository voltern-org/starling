// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Runtime.CompilerServices;
using Starling.Js.Hosting;
using Starling.Js.Parse;
using Starling.Net.Http.Cookies;
using Starling.Url;

namespace Starling.Bindings;

/// <summary>
/// Keys the parsed-source cache as the Fetch Standard keys the HTTP cache: by
/// the network partition key of the environment that loads the script. The key
/// is the top-level site and the window's own site, as Chrome's double-keyed
/// HTTP cache partitions it. A page can time a script's parse, so a page that
/// shared trees with another site could learn which scripts that site ran.
/// </summary>
/// <remarks>
/// [Fetch] "network partition key": (top-level site, an implementation-defined value).
/// [HTML] "obtain a site": a tuple origin's site is its scheme and its
/// host's registrable domain, or its host when it has none. An opaque origin is its own site.
/// </remarks>
internal static class ScriptCachePartitions
{
    private static readonly ConditionalWeakTable<Origin, string> OpaqueSites = [];
    private static long s_lastOpaqueSite;

    /// <summary>The partition of <paramref name="cache"/> that the window of
    /// <paramref name="window"/> parses through.</summary>
    public static ParsedSourceCache For(ParsedSourceCache cache, WindowState window) =>
        cache.Partition(Site(window.TopLevel) + " " + Site(window));

    private static string Site(WindowState window)
    {
        var origin = window.Origin;
        if (!origin.IsOpaque && UrlParser.Parse(origin.Serialize()) is { IsOk: true } parsed && parsed.Value.Host is { } host)
        {
            // The public suffix list ignores a trailing dot, but the URL Standard's
            // registrable domain keeps it, so "example.com." is another site.
            return PublicSuffixList.Default.RegistrableDomain(host) is { } registrable
                ? parsed.Value.Scheme + "://" + registrable + (host.EndsWith('.') && !registrable.EndsWith('.') ? "." : "")
                : parsed.Value.Scheme + "://" + host;
        }

        // Chrome gives a file: URL the origin (file, host), so the files of one
        // host are one site. Starling's file: origin is opaque, but its storage
        // key, which a sandboxed document lacks, keeps the file's URL.
        if (window.StorageKey is { } storage && UrlParser.Parse(storage.Serialize()) is { IsOk: true } file && file.Value.IsFile)
        {
            return "file://" + file.Value.Host;
        }

        // Keyed by the origin object, so the engine's early parse of a script
        // and the window that runs it find the same partition.
        return OpaqueSites.GetValue(origin, static _ =>
            "\0opaque " + Interlocked.Increment(ref s_lastOpaqueSite).ToString(CultureInfo.InvariantCulture));
    }
}
