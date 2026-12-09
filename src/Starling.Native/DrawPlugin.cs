// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using Starling.Css.Values;
using Starling.Layout.Text;
using Starling.Paint.DisplayList;
using Wasmtime;
using LayoutRect = Starling.Layout.Rect;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Native;

/// <summary>A plugin of the <c>ui</c> world: the module returns a list of draw operations.</summary>
internal sealed class DrawPlugin : NativePlugin
{
    public const string EntryPoint = "cm32p2||render";

    private const int DrawOpStride = 28;
    private const int DrawOpPayload = 4;

    private readonly Function _render;
    private readonly Function _renderPost;
    private readonly Function _pointerDown;
    private readonly Function _pointerDownPost;

    public DrawPlugin(PluginModule module, int width, int height)
        : base(module, width, height)
    {
        _render = module.Export(EntryPoint);
        _renderPost = module.Export("cm32p2||render_post");
        _pointerDown = module.Export("cm32p2||pointer-down");
        _pointerDownPost = module.Export("cm32p2||pointer-down_post");
    }

    protected override bool Press(double x, double y)
    {
        var result = (int)_pointerDown.Invoke((int)Math.Floor(x), (int)Math.Floor(y))!;
        _pointerDownPost.Invoke(result);

        return result != 0;
    }

    protected override PaintList BuildDisplayList()
    {
        var resultArea = (int)_render.Invoke(Width, Height)!;
        try
        {
            var listAddress = Module.ReadInt32(resultArea);
            var count = Module.ReadInt32(resultArea + 4);
            var list = new PaintList();
            for (var i = 0; i < count; i++)
            {
                var element = Module.Read(listAddress + ((long)i * DrawOpStride), DrawOpStride);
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
                        Text = Module.ReadString(I32(payload, 16), I32(payload, 20)),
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

    // The contract packs a color as 0xRRGGBBAA.
    private static CssColor Color(uint rgba) => new((byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8), (byte)rgba);

    private static int I32(ReadOnlySpan<byte> span, int offset) => BinaryPrimitives.ReadInt32LittleEndian(span[offset..]);

    private static uint U32(ReadOnlySpan<byte> span, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(span[offset..]);
}
