// SPDX-License-Identifier: Apache-2.0
namespace Starling.Wasm.Tests.Plugins;

/// <summary>
/// Runs the draw sample, <c>samples/WasmDirectPlugin</c>. The expected draw operations come from the
/// constants in its <c>Plugin.cs</c>.
/// </summary>
[TestClass]
public sealed class DrawPluginTests
{
    private const string GitHub = "https://github.com/voltern-org/starling";
    private const string NetWasm = "https://www.netwasm.com/";
    private const string Site = "https://starlingbrowser.com/";

    private static readonly string[] s_titles = ["Starling on GitHub", "NetWasm documentation", "Starling website"];

    private static PluginGuest Load() => new("WasmDirectPlugin.wasm");

    private static List<string> Render(PluginGuest guest, int width, int height)
    {
        var area = guest.CallInt32("cm32p2||render", width, height);
        var list = guest.ReadInt32(area);
        var count = guest.ReadInt32(area + 4);
        var operations = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var operation = list + (i * 28);
            var payload = operation + 4;
            operations.Add(guest.ReadByte(operation) switch
            {
                0 => $"rect {guest.ReadInt32(payload)},{guest.ReadInt32(payload + 4)} "
                    + $"{guest.ReadInt32(payload + 8)}x{guest.ReadInt32(payload + 12)} #{(uint)guest.ReadInt32(payload + 16):X8}",
                1 => $"text {guest.ReadInt32(payload)},{guest.ReadInt32(payload + 4)} size {guest.ReadInt32(payload + 8)} "
                    + $"#{(uint)guest.ReadInt32(payload + 12):X8} "
                    + $"\"{guest.ReadString(guest.ReadInt32(payload + 16), guest.ReadInt32(payload + 20))}\"",
                var tag => $"unknown {tag}",
            });
        }

        guest.Call("cm32p2||render_post", area);

        return operations;
    }

    private static bool PointerDown(PluginGuest guest, int x, int y)
    {
        var result = guest.CallInt32("cm32p2||pointer-down", x, y);
        guest.Call("cm32p2||pointer-down_post", result);

        return result != 0;
    }

    // selected: the selected row, or -1 for none.
    private static List<string> Expected(int width, int height, int selected)
    {
        var operations = new List<string>
        {
            $"rect 0,0 {width}x{height} #FFFFFFFF",
            $"rect 0,0 {width}x48 #1F2937FF",
            "text 16,31 size 18 #FFFFFFFF \"Bookmarks\"",
            $"text {width - 16 - ("3 saved".Length * PluginGuest.UnitsPerByte)},30 size 13 #FFFFFFFF \"3 saved\"",
        };
        for (var i = 0; i < s_titles.Length; i++)
        {
            var top = 48 + (i * 36);
            if (i == selected)
            {
                operations.Add($"rect 0,{top} {width}x36 #DBEAFEFF");
            }

            operations.Add($"text 16,{top + 23} size 14 #111827FF \"{s_titles[i]}\"");
            operations.Add($"rect 0,{top + 35} {width}x1 #E5E7EBFF");
        }

        var status = selected < 0 ? "Nothing selected" : "Selected: " + s_titles[selected];
        operations.Add($"text 16,184 size 12 #111827FF \"{status}\"");

        return operations;
    }

    [TestMethod]
    public void FirstRenderDrawsTheHeaderThreeRowsAndNoSelection()
    {
        using var guest = Load();

        CollectionAssert.AreEqual(Expected(300, 400, -1), Render(guest, 300, 400));
        Assert.IsEmpty(guest.Opened);
    }

    [TestMethod]
    [DataRow(640, 200)]
    [DataRow(120, 900)]
    public void RenderFollowsTheSizeItIsGiven(int width, int height)
    {
        using var guest = Load();

        CollectionAssert.AreEqual(Expected(width, height, -1), Render(guest, width, height));
    }

    [TestMethod]
    public void PressOnARowOpensItsAddressAndSelectsIt()
    {
        using var guest = Load();

        Assert.IsTrue(PointerDown(guest, 10, 48 + 36 + 5));

        CollectionAssert.AreEqual(new[] { NetWasm }, guest.Opened);
        CollectionAssert.AreEqual(Expected(300, 400, 1), Render(guest, 300, 400));
    }

    [TestMethod]
    public void EachRowOpensItsOwnAddressUpToItsEdges()
    {
        using var guest = Load();

        foreach (var y in new[] { 48, 83, 84, 119, 120, 155 })
        {
            PointerDown(guest, 0, y);
        }

        CollectionAssert.AreEqual(new[] { GitHub, GitHub, NetWasm, NetWasm, Site, Site }, guest.Opened);
    }

    [TestMethod]
    public void SecondPressOnTheSelectedRowOpensItAgainAndReportsNoChange()
    {
        using var guest = Load();
        PointerDown(guest, 10, 130);

        Assert.IsFalse(PointerDown(guest, 10, 130));

        CollectionAssert.AreEqual(new[] { Site, Site }, guest.Opened);
        CollectionAssert.AreEqual(Expected(300, 400, 2), Render(guest, 300, 400));
    }

    [TestMethod]
    [DataRow(10)]
    [DataRow(-5)]
    [DataRow(156)]
    public void PressOutsideTheRowsWithNoSelectionChangesNothing(int y)
    {
        using var guest = Load();

        Assert.IsFalse(PointerDown(guest, 10, y));

        Assert.IsEmpty(guest.Opened);
        CollectionAssert.AreEqual(Expected(300, 400, -1), Render(guest, 300, 400));
    }

    [TestMethod]
    [DataRow(47)]
    [DataRow(500)]
    public void PressOutsideTheRowsClearsTheSelectionAndOpensNothing(int y)
    {
        using var guest = Load();
        PointerDown(guest, 10, 60);

        Assert.IsTrue(PointerDown(guest, 10, y));

        CollectionAssert.AreEqual(new[] { GitHub }, guest.Opened);
        CollectionAssert.AreEqual(Expected(300, 400, -1), Render(guest, 300, 400));
    }

    [TestMethod]
    public void TwoHundredPressAndRenderCyclesKeepTheSameOutput()
    {
        using var guest = Load();

        for (var i = 0; i < 200; i++)
        {
            var row = i % 3;
            PointerDown(guest, 5, 48 + (row * 36) + 1);

            CollectionAssert.AreEqual(Expected(300, 400, row), Render(guest, 300, 400));
        }

        Assert.HasCount(200, guest.Opened);
    }
}
