// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices.JavaScript;
using System.Text;
using Starling.Url;

public static partial class Plugin
{
    private static readonly List<Bookmark> Bookmarks = [];

    /// <summary>Adds a bookmark. Returns an empty string, or the reason the address was refused.</summary>
    [JSExport("add")]
    public static string Add(string title, string address)
    {
        if (Normalize(address) is not { } url)
        {
            return "Not a web address";
        }

        var href = url.ToString();
        if (Bookmarks.Exists(b => b.Href == href))
        {
            return "Already bookmarked";
        }

        title = title.Trim();
        Bookmarks.Add(new Bookmark(title.Length == 0 ? url.Host! : title, href));
        return "";
    }

    [JSExport("remove")]
    public static void Remove(string href) => Bookmarks.RemoveAll(b => b.Href == href);

    /// <summary>Returns title and address pairs in the order added.</summary>
    [JSExport("list")]
    public static string[] List()
    {
        var pairs = new string[Bookmarks.Count * 2];
        for (var i = 0; i < Bookmarks.Count; i++)
        {
            pairs[i * 2] = Bookmarks[i].Title;
            pairs[(i * 2) + 1] = Bookmarks[i].Href;
        }

        return pairs;
    }

    /// <summary>Returns every bookmark as one line of address, tab, title.</summary>
    [JSExport("save")]
    public static string Save()
    {
        var text = new StringBuilder();
        foreach (var bookmark in Bookmarks)
        {
            text.Append(bookmark.Href).Append('\t').Append(bookmark.Title).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>Replaces the bookmarks with those in <paramref name="saved"/>, the format <see cref="Save"/> writes.</summary>
    [JSExport("load")]
    public static void Load(string saved)
    {
        Bookmarks.Clear();
        foreach (var line in saved.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t');
            if (tab > 0)
            {
                Add(line[(tab + 1)..], line[..tab]);
            }
        }
    }

    // An address without a scheme is taken as https.
    private static Url? Normalize(string address)
    {
        address = address.Trim();
        if (address.Length == 0)
        {
            return null;
        }

        var result = UrlParser.Parse(address.Contains("://", StringComparison.Ordinal) ? address : "https://" + address);
        return result.IsOk && result.Value is { Host.Length: > 0 } url && (url.IsHttp || url.IsHttps) ? url : null;
    }

    private sealed record Bookmark(string Title, string Href);
}
