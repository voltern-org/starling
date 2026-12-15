// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Hosting;
using Starling.Js.Parse;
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
    /// <summary>The partition of <paramref name="cache"/> that the window of
    /// <paramref name="window"/> parses through.</summary>
    public static ParsedSourceCache For(ParsedSourceCache cache, WindowState window) =>
        cache.Partition(Site(window.TopLevel) + " " + Site(window));

    private static string Site(WindowState window)
    {
        // Chrome gives a file: URL the origin (file, host), so the files of one
        // host are one site. Starling's file: origin is opaque, but its storage
        // key, which a sandboxed document lacks, keeps the file's URL.
        if (window.Origin.IsOpaque && window.StorageKey is { } storage && UrlParser.Parse(storage.Serialize()) is { IsOk: true } file && file.Value.IsFile)
        {
            return "file://" + file.Value.Host;
        }

        return Sites.Of(window.Origin);
    }
}
