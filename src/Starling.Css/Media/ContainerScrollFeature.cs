// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Media;

[Flags]
public enum ScrollEdges
{
    None = 0,
    Top = 1,
    Right = 2,
    Bottom = 4,
    Left = 8,
    X = Left | Right,
    Y = Top | Bottom,
}

public readonly record struct ScrollQuerySnapshot(ScrollEdges Scrollable, ScrollEdges Stuck, ScrollEdges? Scrolled)
{
    // A new cascade for the same document must see the last completed frame,
    // even when a script forces layout between scroll writes.
    private static readonly ConditionalWeakTable<Document, Dictionary<Element, ScrollQuerySnapshot>> Frames = new();

    internal static ScrollQuerySnapshot Read(Element element) =>
        element.OwnerDocument is { } document && Frames.TryGetValue(document, out var frame)
            ? frame.GetValueOrDefault(element) : default;

    public static bool Publish(Document document, Dictionary<Element, ScrollQuerySnapshot> frame)
    {
        if (Frames.TryGetValue(document, out var previous) && previous.Count == frame.Count
            && frame.All(pair => previous.TryGetValue(pair.Key, out var old) && old == pair.Value))
        {
            return false;
        }

        Frames.AddOrUpdate(document, frame);
        return true;
    }
}

internal sealed record ContainerScrollFeature(string Name, string? Value) : MediaFeature
{
    public bool IsSupported => Name is "scrollable" or "stuck" or "scrolled" && Value switch
    {
        null or "none" or "top" or "bottom" or "left" or "right" => true,
        "inline-start" or "inline-end" or "block-start" or "block-end" => true,
        "x" or "y" or "block" or "inline" => Name != "stuck",
        _ => false,
    };

    public bool Matches(Element element, ComputedStyle style)
    {
        if (Name == "stuck" && style.Get(PropertyId.Position) is not CssKeyword { Name: "sticky" })
        {
            return false;
        }

        var snapshot = ScrollQuerySnapshot.Read(element);
        var current = Name switch
        {
            "stuck" => snapshot.Stuck,
            "scrolled" => snapshot.Scrolled,
            _ => snapshot.Scrollable,
        };
        if (current is not { } edges)
        {
            return false;
        }

        var mode = (style.Get(PropertyId.WritingMode) as CssKeyword)?.Name;
        var vertical = mode is "vertical-rl" or "vertical-lr" or "sideways-rl" or "sideways-lr";
        var rl = mode is "vertical-rl" or "sideways-rl";
        var reverse = (style.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" }) != (mode == "sideways-lr");
        var inline = vertical ? ScrollEdges.Y : ScrollEdges.X;
        var block = vertical ? ScrollEdges.X : ScrollEdges.Y;
        var inlineStart = vertical ? (reverse ? ScrollEdges.Bottom : ScrollEdges.Top) : (reverse ? ScrollEdges.Right : ScrollEdges.Left);
        var blockStart = vertical ? (rl ? ScrollEdges.Right : ScrollEdges.Left) : ScrollEdges.Top;
        var mask = Value switch
        {
            "x" => ScrollEdges.X,
            "y" => ScrollEdges.Y,
            "inline" => inline,
            "block" => block,
            "inline-start" => inlineStart,
            "inline-end" => inline ^ inlineStart,
            "block-start" => blockStart,
            "block-end" => block ^ blockStart,
            "top" => ScrollEdges.Top,
            "right" => ScrollEdges.Right,
            "bottom" => ScrollEdges.Bottom,
            "left" => ScrollEdges.Left,
            _ => ScrollEdges.X | ScrollEdges.Y,
        };
        return Value == "none" ? edges == ScrollEdges.None : (edges & mask) != 0;
    }
}
