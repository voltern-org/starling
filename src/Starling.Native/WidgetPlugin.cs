// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using Starling.Ui;
using Wasmtime;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Native;

/// <summary>
/// A plugin of the <c>widgets</c> world: the module returns a flat list of widgets and Starling.Ui lays
/// them out, paints them and turns a press into the action the module named.
/// </summary>
internal sealed class WidgetPlugin : NativePlugin
{
    public const string EntryPoint = "cm32p2||view";

    // Canonical ABI layout of the node record on wasm32.
    private const int NodeStride = 52;
    private const int WidgetOffset = 8;
    private const int PayloadOffset = 12;
    private const int MaxNodes = 10_000;

    private readonly Function _viewExport;
    private readonly Function _viewPost;
    private readonly Function _press;
    private readonly Function _pressPost;
    private readonly UiView _view;

    public WidgetPlugin(PluginModule module, int width, int height)
        : base(module, width, height)
    {
        _viewExport = module.Export(EntryPoint);
        _viewPost = module.Export("cm32p2||view_post");
        _press = module.Export("cm32p2||press");
        _pressPost = module.Export("cm32p2||press_post");
        _view = new UiView(module.Measurer, module.Enter(ReadTree), width, height);
    }

    protected override void Resized() => _view.Resize(Width, Height);

    protected override bool Press(double x, double y)
    {
        var action = _view.PointerDown(x, y, clickCount: 1, extend: false);
        _view.PointerUp();
        if (action is UiAction.Pressed pressed)
        {
            var (address, length) = Module.WriteString(pressed.ActionName.Value);
            _press.Invoke(address, length);
            _pressPost.Invoke();
            _view.SetTree(ReadTree());
        }

        // A press moves or clears keyboard focus even when it delivers no action.
        return true;
    }

    protected override PaintList BuildDisplayList() => _view.BuildDisplayList(caretShown: false);

    private Widget ReadTree()
    {
        var resultArea = (int)_viewExport.Invoke()!;
        try
        {
            var listAddress = Module.ReadInt32(resultArea);
            var count = Module.ReadInt32(resultArea + 4);
            if (count is < 0 or > MaxNodes)
            {
                throw new InvalidDataException($"The plugin returned {count} widgets; the limit is {MaxNodes}.");
            }

            var nodes = new WidgetNode[count];
            for (var i = 0; i < count; i++)
            {
                nodes[i] = ReadNode(listAddress + ((long)i * NodeStride));
            }

            return WidgetTree.Assemble(nodes);
        }
        finally
        {
            _viewPost.Invoke(resultArea);
        }
    }

    private WidgetNode ReadNode(long address)
    {
        var node = Module.Read(address, NodeStride);
        int? parent = node[0] == 0 ? null : I32(node, 4);
        var payload = node[PayloadOffset..];
        Widget widget = node[WidgetOffset] switch
        {
            0 => new Widget.Column([]),
            1 => new Widget.Row([]),
            2 => new Widget.Section(String(payload, 0), []),
            3 => new Widget.Text(String(payload, 0), payload[8] switch
            {
                0 => TextRole.Body,
                1 => TextRole.Title,
                2 => TextRole.Caption,
                var role => throw new InvalidDataException($"The plugin returned unknown text role {role}."),
            }),
            4 => new Widget.Button(new ActionName(String(payload, 0)), String(payload, 8), payload[16] switch
            {
                0 => ButtonRole.Normal,
                1 => ButtonRole.Primary,
                2 => ButtonRole.Destructive,
                var role => throw new InvalidDataException($"The plugin returned unknown button role {role}."),
            }),
            5 => new Widget.ListItem(new ItemKey(String(payload, 0)), String(payload, 8))
            {
                Detail = OptionalString(payload, 16),
                ActionName = OptionalString(payload, 28) is { } action ? new ActionName(action) : null,
            },
            var tag => throw new InvalidDataException($"The plugin returned unknown widget {tag}."),
        };

        return new WidgetNode(parent, widget);
    }

    // The strings live in plugin memory that view_post frees, so each is copied here.
    private string String(ReadOnlySpan<byte> span, int offset) => Module.ReadString(I32(span, offset), I32(span, offset + 4));

    private string? OptionalString(ReadOnlySpan<byte> span, int offset) => span[offset] == 0 ? null : String(span, offset + 4);

    private static int I32(ReadOnlySpan<byte> span, int offset) => BinaryPrimitives.ReadInt32LittleEndian(span[offset..]);
}
