// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Text;
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Layout.Text;
using Starling.Paint;
using Starling.Paint.DisplayList;
using Wasmtime;
using LayoutRect = Starling.Layout.Rect;
using LayoutSize = Starling.Layout.Size;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Native;

/// <summary>
/// One instance of a core WebAssembly module that implements the <c>ui</c> world of
/// <c>starling:plugin@0.1.0</c>. The module returns a list of draw operations and Starling.Paint
/// rasterizes it. Export and import names follow the canonical ABI's <c>cm32p2</c> core naming.
/// </summary>
internal sealed class NativePlugin : IDisposable
{
    private const string MemoryExport = "cm32p2_memory";
    private const string HostModule = "cm32p2|starling:plugin/host@0.1";
    private const int DrawOpStride = 28;
    private const int DrawOpPayload = 4;

    private readonly Wasmtime.Engine _engine;
    private readonly Module _module;
    private readonly Linker _linker;
    private readonly Store _store;
    private readonly Memory _memory;
    private readonly Function _render;
    private readonly Function _renderPost;
    private readonly Function _pointerDown;
    private readonly Function _pointerDownPost;
    private readonly Painter _painter = new(FontResolver.Default);
    private readonly ImageSharpTextMeasurer _measurer = new(FontResolver.Default);

    private int _width;
    private int _height;
    private float _scale = 1;
    private bool _needsRender = true;
    private string? _openRequest;

    // A trap leaves the module's memory in an unknown state, so no later call may enter it.
    private string? _trap;

    public NativePlugin(string wasmPath, int width, int height)
    {
        RequireSize(width, height);
        _width = width;
        _height = height;

        // Wasmtime.Dotnet's typed wrappers (GetFunction<T>, GetAction<T>) need runtime code generation,
        // which Native AOT lacks. Only the untyped Function and ValueBox calls are used here.
        _engine = new Wasmtime.Engine(new Config()
            .WithSIMD(true)
            .WithBulkMemory(true)
            .WithMultiValue(true)
            .WithReferenceTypes(true)
            .WithExceptions(true));
        _module = Module.FromFile(_engine, wasmPath);
        _linker = new Linker(_engine);
        _store = new Store(_engine);

        _linker.DefineFunction(
            HostModule,
            "measure-text",
            (Caller caller, ReadOnlySpan<ValueBox> arguments, Span<ValueBox> results) =>
            {
                var memory = caller.GetMemory(MemoryExport) ?? throw Missing(MemoryExport);
                var text = Encoding.UTF8.GetString(memory.GetSpan(arguments[0].AsInt32(), arguments[1].AsInt32()));
                var width = _measurer.MeasureWidth(text, unchecked((uint)arguments[2].AsInt32()), FontSpec.Default);
                results[0] = (int)Math.Ceiling(width);
            },
            [ValueKind.Int32, ValueKind.Int32, ValueKind.Int32],
            [ValueKind.Int32]);
        _linker.DefineFunction(
            HostModule,
            "open-url",
            (Caller caller, ReadOnlySpan<ValueBox> arguments, Span<ValueBox> results) =>
            {
                var memory = caller.GetMemory(MemoryExport) ?? throw Missing(MemoryExport);
                _openRequest = Encoding.UTF8.GetString(memory.GetSpan(arguments[0].AsInt32(), arguments[1].AsInt32()));
            },
            [ValueKind.Int32, ValueKind.Int32],
            []);

        var instance = _linker.Instantiate(_store, _module);
        _memory = instance.GetMemory(MemoryExport) ?? throw Missing(MemoryExport);
        _render = instance.GetFunction("cm32p2||render") ?? throw Missing("cm32p2||render");
        _renderPost = instance.GetFunction("cm32p2||render_post") ?? throw Missing("cm32p2||render_post");
        _pointerDown = instance.GetFunction("cm32p2||pointer-down") ?? throw Missing("cm32p2||pointer-down");
        _pointerDownPost = instance.GetFunction("cm32p2||pointer-down_post") ?? throw Missing("cm32p2||pointer-down_post");
        var initialize = instance.GetFunction("cm32p2_initialize") ?? throw Missing("cm32p2_initialize");
        initialize.Invoke();
    }

    public bool NeedsRender => _needsRender;

    public (int Width, int Height) FrameSize => Painter.CpuViewportPixelSize(_width, _height, _scale);

    public void Resize(int width, int height)
    {
        RequireSize(width, height);
        _needsRender |= width != _width || height != _height;
        _width = width;
        _height = height;
    }

    public void SetDeviceScale(double scale)
    {
        if (!(scale > 0) || !double.IsFinite(scale))
        {
            throw new ArgumentOutOfRangeException(nameof(scale), scale, "The scale must be a positive number.");
        }

        var value = (float)scale;
        _needsRender |= value != _scale;
        _scale = value;
    }

    public void PointerDown(int x, int y)
    {
        _needsRender |= Enter(() =>
        {
            var result = (int)_pointerDown.Invoke(x, y)!;
            _pointerDownPost.Invoke(result);

            return result != 0;
        });
    }

    /// <summary>
    /// The address the plugin last asked the host to open, or null when it has asked for none since
    /// <see cref="ClearOpenRequest"/>. The plugin chooses the text, so the embedder checks it before opening it.
    /// </summary>
    public string? OpenRequest => _openRequest;

    public void ClearOpenRequest() => _openRequest = null;

    /// <summary>Paints the plugin's current draw operations. The frame is straight RGBA8888.</summary>
    public RenderedBitmap Render()
    {
        var list = Enter(ReadDrawOperations);
        var frame = _painter.PaintDisplayList(list, new LayoutSize(_width, _height), _scale);
        _needsRender = false;

        return frame;
    }

    public void Dispose()
    {
        _store.Dispose();
        _linker.Dispose();
        _module.Dispose();
        _engine.Dispose();
    }

    private PaintList ReadDrawOperations()
    {
        var resultArea = (int)_render.Invoke(_width, _height)!;
        try
        {
            // Memory can grow during the call, so spans are taken only after it returns.
            var listAddress = _memory.ReadInt32(resultArea);
            var count = _memory.ReadInt32(resultArea + 4);
            var list = new PaintList();
            for (var i = 0; i < count; i++)
            {
                var element = _memory.GetSpan(listAddress + ((long)i * DrawOpStride), DrawOpStride);
                var payload = element[DrawOpPayload..];
                list.Add(element[0] switch
                {
                    0 => new FillRect(
                        new LayoutRect(I32(payload, 0), I32(payload, 4), I32(payload, 8), I32(payload, 12)),
                        Color(U32(payload, 16)),
                        FillRectPixelAlignment.SnapToDevicePixels),
                    1 => new DrawText
                    {
                        X = I32(payload, 0),
                        BaselineY = I32(payload, 4),
                        FontSize = U32(payload, 8),
                        Color = Color(U32(payload, 12)),
                        // The string lives in plugin memory that render_post frees, so it is copied here.
                        Text = Encoding.UTF8.GetString(_memory.GetSpan(I32(payload, 16), I32(payload, 20))),
                        Font = FontSpec.Default,
                    },
                    var tag => throw new InvalidDataException($"The plugin returned unknown draw operation {tag}."),
                });
            }

            return list;
        }
        finally
        {
            _renderPost.Invoke(resultArea);
        }
    }

    private T Enter<T>(Func<T> call)
    {
        if (_trap is not null)
        {
            throw new InvalidOperationException($"The plugin stopped after an earlier failure: {_trap}");
        }

        try
        {
            return call();
        }
        catch (Exception ex)
        {
            _trap = ex.GetBaseException().Message;
            throw;
        }
    }

    private static void RequireSize(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
    }

    // The contract packs a color as 0xRRGGBBAA.
    private static CssColor Color(uint rgba) => new((byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8), (byte)rgba);

    private static int I32(ReadOnlySpan<byte> span, int offset) => BinaryPrimitives.ReadInt32LittleEndian(span[offset..]);

    private static uint U32(ReadOnlySpan<byte> span, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(span[offset..]);

    private static InvalidOperationException Missing(string name) => new($"The plugin does not export {name}.");
}
