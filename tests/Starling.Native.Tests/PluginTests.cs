// SPDX-License-Identifier: Apache-2.0
namespace Starling.Native.Tests;

/// <summary>
/// Loads the sample plugins through the C interface. Checked pixels lie in filled areas with no text,
/// so the results do not depend on a font.
/// </summary>
[TestClass]
public sealed class PluginTests
{
    private const string DrawSample = "WasmDirectPlugin.wasm";
    private const string WidgetSample = "WasmWidgetPlugin.wasm";

    private const uint White = 0xFFFFFFFF;
    private const uint Header = 0x1F2937FF;
    private const uint SelectedRow = 0xDBEAFEFF;

    // Rows of the draw sample start below a 48 px header and are 36 px tall. Text starts at x = 16.
    private const int FirstRowY = 50;
    private const int SecondRowY = 86;

    [TestMethod]
    public void DrawSampleRendersItsHeaderAndUnselectedRows()
    {
        using var plugin = PluginHandle.Load(DrawSample, 300, 400);

        var frame = plugin.Render();

        Assert.AreEqual((300, 400), (frame.Width, frame.Height));
        Assert.AreEqual(Header, frame.Pixel(2, 2));
        Assert.AreEqual(White, frame.Pixel(2, FirstRowY));
        Assert.AreEqual(White, frame.Pixel(2, SecondRowY));
        Assert.AreEqual("", plugin.TakeOpenRequest());
    }

    [TestMethod]
    public void DrawSamplePressSelectsTheRowAndRequestsItsAddress()
    {
        using var plugin = PluginHandle.Load(DrawSample, 300, 400);

        plugin.PointerDown(10, SecondRowY);

        Assert.AreEqual("https://www.netwasm.com/", plugin.TakeOpenRequest());
        Assert.AreEqual("", plugin.TakeOpenRequest());
        var frame = plugin.Render();
        Assert.AreEqual(SelectedRow, frame.Pixel(2, SecondRowY));
        Assert.AreEqual(White, frame.Pixel(2, FirstRowY));
    }

    [TestMethod]
    public void DrawSamplePressBelowTheRowsClearsTheSelection()
    {
        using var plugin = PluginHandle.Load(DrawSample, 300, 400);
        plugin.PointerDown(10, SecondRowY);
        plugin.TakeOpenRequest();

        plugin.PointerDown(10, 300);

        Assert.AreEqual("", plugin.TakeOpenRequest());
        Assert.AreEqual(White, plugin.Render().Pixel(2, SecondRowY));
    }

    [TestMethod]
    public void DrawSampleRendersInDevicePixels()
    {
        using var plugin = PluginHandle.Load(DrawSample, 300, 400);
        plugin.PointerDown(10, SecondRowY);

        plugin.SetDeviceScale(2);
        var frame = plugin.Render();

        Assert.AreEqual((600, 800), (frame.Width, frame.Height));
        Assert.AreEqual(Header, frame.Pixel(4, 4));
        Assert.AreEqual(SelectedRow, frame.Pixel(4, SecondRowY * 2));
    }

    [TestMethod]
    public void WidgetSampleRendersItsWidgets()
    {
        using var plugin = PluginHandle.Load(WidgetSample, 320, 480);

        var frame = plugin.Render();

        Assert.AreEqual((320, 480), (frame.Width, frame.Height));
        Assert.IsTrue(Colors(frame).Count > 1, "The frame has one color, so no widget was painted.");
    }

    [TestMethod]
    public void WidgetSamplePressOnTheFirstListItemRequestsItsAddress()
    {
        using var plugin = PluginHandle.Load(WidgetSample, 320, 480);

        // Starling.Ui places the items by font metrics, so press down the view until an item answers.
        var request = "";
        for (var y = 0; y < 480 && request.Length == 0; y += 4)
        {
            plugin.PointerDown(40, y);
            request = plugin.TakeOpenRequest();
        }

        Assert.AreEqual("https://github.com/voltern-org/starling", request);
    }

    [TestMethod]
    public void FileThatIsNotAModuleDoesNotLoad()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "not-a-module.wasm");
        File.WriteAllText(path, "not a module");

        Assert.IsNull(PluginHandle.Create(path, 300, 400));
        Assert.AreNotEqual("", PluginHandle.LastError());
    }

    private static HashSet<uint> Colors(Frame frame)
    {
        var colors = new HashSet<uint>();
        for (var y = 0; y < frame.Height; y += 2)
        {
            for (var x = 0; x < frame.Width; x += 2)
            {
                colors.Add(frame.Pixel(x, y));
            }
        }

        return colors;
    }
}
