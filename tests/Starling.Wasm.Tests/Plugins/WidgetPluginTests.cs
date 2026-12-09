// SPDX-License-Identifier: Apache-2.0
namespace Starling.Wasm.Tests.Plugins;

/// <summary>
/// Runs the widget sample, <c>samples/WasmWidgetPlugin</c>. The expected widgets come from its <c>Plugin.cs</c>.
/// </summary>
[TestClass]
public sealed class WidgetPluginTests
{
    private const string GitHub = "https://github.com/voltern-org/starling";
    private const string NetWasm = "https://www.netwasm.com/";
    private const string Site = "https://starlingbrowser.com/";

    private static readonly (string Title, string Url)[] s_all =
    [
        ("Starling on GitHub", GitHub),
        ("NetWasm documentation", NetWasm),
        ("Starling website", Site),
    ];

    private static PluginGuest Load() => new("WasmWidgetPlugin.wasm");

    private static List<string> View(PluginGuest guest)
    {
        var area = guest.CallInt32("cm32p2||view");
        var list = guest.ReadInt32(area);
        var count = guest.ReadInt32(area + 4);
        var nodes = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var node = list + (i * 52);
            var parent = guest.ReadByte(node) == 0 ? "root" : $"{guest.ReadInt32(node + 4)}";
            var payload = node + 12;
            nodes.Add($"{parent}: " + guest.ReadByte(node + 8) switch
            {
                0 => "column",
                1 => "row",
                2 => $"section \"{Text(guest, payload)}\"",
                3 => $"text \"{Text(guest, payload)}\" role {guest.ReadByte(payload + 8)}",
                4 => $"button \"{Text(guest, payload)}\" \"{Text(guest, payload + 8)}\" role {guest.ReadByte(payload + 16)}",
                5 => $"item \"{Text(guest, payload)}\" \"{Text(guest, payload + 8)}\" "
                    + $"{Optional(guest, payload + 16)} {Optional(guest, payload + 28)}",
                var tag => $"unknown {tag}",
            });
        }

        guest.Call("cm32p2||view_post", area);

        return nodes;
    }

    private static string Text(PluginGuest guest, int at) => guest.ReadString(guest.ReadInt32(at), guest.ReadInt32(at + 4));

    private static string Optional(PluginGuest guest, int at) => guest.ReadByte(at) == 0 ? "none" : $"\"{Text(guest, at + 4)}\"";

    private static void Press(PluginGuest guest, string action)
    {
        var (address, length) = guest.WriteString(action);
        guest.Call("cm32p2||press", address, length);
        guest.Call("cm32p2||press_post");
    }

    // Text roles: 0 body, 1 title, 2 caption. Button roles: 0 normal, 2 destructive.
    private static List<string> Expected((string Title, string Url)[] saved, string? opened)
    {
        var nodes = new List<string>
        {
            "root: column",
            "0: text \"Bookmarks\" role 1",
            $"0: text \"{saved.Length} saved\" role 2",
            "0: section \"Saved\"",
        };
        foreach (var (title, url) in saved)
        {
            nodes.Add($"3: item \"{url}\" \"{title}\" \"{url}\" \"open:{url}\"");
        }

        nodes.Add($"0: text \"{(opened is null ? "Nothing opened" : "Opened: " + opened)}\" role 0");
        var row = nodes.Count;
        nodes.Add("0: row");
        if (opened is not null)
        {
            nodes.Add($"{row}: button \"remove\" \"Remove\" role 2");
        }

        if (saved.Length < s_all.Length)
        {
            nodes.Add($"{row}: button \"restore\" \"Restore all\" role 0");
        }

        return nodes;
    }

    [TestMethod]
    public void FirstViewListsThreeBookmarksAndNoButtons()
    {
        using var guest = Load();

        CollectionAssert.AreEqual(Expected(s_all, null), View(guest));
        Assert.IsEmpty(guest.Opened);
    }

    [TestMethod]
    public void OpenActionOpensTheAddressAndOffersRemove()
    {
        using var guest = Load();

        Press(guest, "open:" + NetWasm);

        CollectionAssert.AreEqual(new[] { NetWasm }, guest.Opened);
        CollectionAssert.AreEqual(Expected(s_all, "NetWasm documentation"), View(guest));
    }

    [TestMethod]
    public void RemoveDeletesTheOpenedBookmarkAndOffersRestoreAll()
    {
        using var guest = Load();
        Press(guest, "open:" + NetWasm);

        Press(guest, "remove");

        CollectionAssert.AreEqual(Expected([s_all[0], s_all[2]], null), View(guest));
    }

    [TestMethod]
    public void RemoveWithNothingOpenedChangesNothing()
    {
        using var guest = Load();
        Press(guest, "open:" + NetWasm);
        Press(guest, "remove");

        Press(guest, "remove");

        CollectionAssert.AreEqual(Expected([s_all[0], s_all[2]], null), View(guest));
    }

    [TestMethod]
    [DataRow("open:" + NetWasm)]
    [DataRow("open:https://example.com/")]
    [DataRow("open:")]
    [DataRow("unknown")]
    [DataRow("")]
    public void ActionForARemovedOrUnknownAddressDoesNothing(string action)
    {
        using var guest = Load();
        Press(guest, "open:" + NetWasm);
        Press(guest, "remove");

        Press(guest, action);

        CollectionAssert.AreEqual(new[] { NetWasm }, guest.Opened);
        CollectionAssert.AreEqual(Expected([s_all[0], s_all[2]], null), View(guest));
    }

    [TestMethod]
    public void RestoreAllBringsBackEveryBookmarkInTheFirstOrder()
    {
        using var guest = Load();
        foreach (var (_, url) in s_all)
        {
            Press(guest, "open:" + url);
            Press(guest, "remove");
        }

        CollectionAssert.AreEqual(Expected([], null), View(guest));

        Press(guest, "restore");

        CollectionAssert.AreEqual(Expected(s_all, null), View(guest));
    }

    [TestMethod]
    public void RestoreAllKeepsTheOpenedBookmark()
    {
        using var guest = Load();
        Press(guest, "open:" + GitHub);
        Press(guest, "remove");
        Press(guest, "open:" + Site);

        Press(guest, "restore");

        CollectionAssert.AreEqual(Expected(s_all, "Starling website"), View(guest));
    }

    [TestMethod]
    public void OneHundredRemoveAndRestoreCyclesKeepTheSameView()
    {
        using var guest = Load();

        for (var i = 0; i < 100; i++)
        {
            var target = s_all[i % 3];
            Press(guest, "open:" + target.Url);

            CollectionAssert.AreEqual(Expected(s_all, target.Title), View(guest));

            Press(guest, "remove");

            CollectionAssert.AreEqual(Expected([.. s_all.Where(bookmark => bookmark != target)], null), View(guest));

            Press(guest, "restore");
        }

        Assert.HasCount(100, guest.Opened);
    }
}
