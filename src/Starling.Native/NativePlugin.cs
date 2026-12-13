// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Paint;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Native;

/// <summary>
/// A WebAssembly plugin that Starling.Paint rasterizes. <see cref="DrawPlugin"/> returns draw operations
/// and <see cref="WidgetPlugin"/> returns widgets that Starling.Ui lays out and paints.
/// </summary>
internal abstract class NativePlugin : IDisposable
{
    private readonly Painter _painter = new(FontResolver.Default);
    private float _scale = 1;

    protected NativePlugin(PluginModule module, int width, int height)
    {
        Module = module;
        Width = width;
        Height = height;
    }

    public bool NeedsRender { get; private set; } = true;

    public (int Width, int Height) FrameSize => Painter.CpuViewportPixelSize(Width, Height, _scale);

    /// <summary>See <see cref="PluginModule.OpenRequest"/>.</summary>
    public string? OpenRequest => Module.OpenRequest;

    protected PluginModule Module { get; }

    protected int Width { get; private set; }

    protected int Height { get; private set; }

    /// <summary>Loads the module at <paramref name="wasmPath"/> as the kind of plugin its exports name.</summary>
    public static NativePlugin Load(string wasmPath, int width, int height)
    {
        RequireSize(width, height);
        var module = new PluginModule(wasmPath);
        try
        {
            return (module.HasExport(DrawPlugin.EntryPoint), module.HasExport(WidgetPlugin.EntryPoint)) switch
            {
                (true, false) => new DrawPlugin(module, width, height),
                (false, true) => new WidgetPlugin(module, width, height),
                (true, true) => throw new InvalidOperationException(
                    $"The plugin exports both {DrawPlugin.EntryPoint} and {WidgetPlugin.EntryPoint}; a plugin implements one world."),
                (false, false) => throw new InvalidOperationException(
                    $"The plugin exports neither {DrawPlugin.EntryPoint} nor {WidgetPlugin.EntryPoint}."),
            };
        }
        catch
        {
            module.Dispose();
            throw;
        }
    }

    public void Resize(int width, int height)
    {
        RequireSize(width, height);
        NeedsRender |= width != Width || height != Height;
        Width = width;
        Height = height;
        Resized();
    }

    public void SetDeviceScale(double scale)
    {
        if (!(scale > 0) || !double.IsFinite(scale))
        {
            throw new ArgumentOutOfRangeException(nameof(scale), scale, "The scale must be a positive number.");
        }

        var value = (float)scale;
        NeedsRender |= value != _scale;
        _scale = value;
    }

    /// <summary>Presses the primary button at a point in CSS px.</summary>
    public void PointerDown(double x, double y) => NeedsRender |= Module.Enter(() => Press(x, y));

    public void ClearOpenRequest() => Module.ClearOpenRequest();

    /// <summary>Paints the plugin's current content. The frame is straight RGBA8888.</summary>
    public IFrameLease<BitmapView> Render()
    {
        var list = Module.Enter(BuildDisplayList);
        using var plan = RenderPlan.Create(list, new Starling.Layout.Rect(0, 0, Width, Height), _scale, null, null, null);
        return _painter.CreateBitmapDevice().SubmitAsync(plan, null, CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }

    public void AcceptFrame() => NeedsRender = false;

    public void Dispose() => Module.Dispose();

    protected virtual void Resized()
    {
    }

    /// <summary>Handles a press at a point in CSS px. Runs inside <see cref="PluginModule.Enter"/>.</summary>
    /// <returns>Whether the press changed what <see cref="BuildDisplayList"/> returns.</returns>
    protected abstract bool Press(double x, double y);

    protected abstract PaintList BuildDisplayList();

    private static void RequireSize(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
    }
}
