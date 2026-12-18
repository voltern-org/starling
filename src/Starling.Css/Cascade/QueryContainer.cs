// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Css.Cascade;

/// <summary>
/// A laid-out size query container (CSS Containment 3 §3). <see cref="Width"/>
/// and <see cref="Height"/> measure its content box in CSS px. An inline-size
/// container answers queries only along its inline axis.
/// </summary>
public sealed record QueryContainer(double Width, double? Height)
{
    public bool IsVertical { get; private init; }
    public bool SupportsWidth { get; private init; } = true;
    internal double? QueryWidth => SupportsWidth ? Width : null;

    /// <summary>The container's <c>container-name</c> values; empty when it has none.</summary>
    public IReadOnlyList<string> Names { get; init; } = [];

    /// <summary>Returns null when the box's style has no size containment for queries.</summary>
    public static QueryContainer? FromContentBox(ComputedStyle style, double width, double height)
    {
        var both = HasType(style, "size");
        if (!both && !HasType(style, "inline-size"))
        {
            return null;
        }

        var vertical = style.Get(PropertyId.WritingMode) is CssKeyword { Name: not "horizontal-tb" };
        return new QueryContainer(width, both || vertical ? height : null)
        {
            IsVertical = vertical,
            SupportsWidth = both || !vertical,
            Names = NamesOf(style),
        };
    }

    public static bool HasType(ComputedStyle style, string type)
    {
        var value = style.Get(PropertyId.ContainerType);
        if (value is CssValueList list)
        {
            foreach (var item in list.Values)
            {
                if (item is CssKeyword k && k.Name == type)
                {
                    return true;
                }
            }
        }

        return value is CssKeyword keyword && keyword.Name == type;
    }

    internal static IReadOnlyList<string> NamesOf(ComputedStyle style) => style.Get(PropertyId.ContainerName) switch
    {
        CssKeyword { Name: "none" } => [],
        CssKeyword keyword => [keyword.Ident],
        CssValueList list => [.. list.Values.OfType<CssKeyword>().Select(static keyword => keyword.Ident)],
        _ => [],
    };

}

/// <summary>
/// A query container size that a computed style read: through a <c>cq*</c> unit
/// or an unnamed query when <see cref="Name"/> is null, else through a query for
/// that container name. An axis is null when no container answered it.
/// </summary>
public readonly record struct ContainerRead(string? Name, double? Width, double? Height)
{
    internal ContainerQueryCondition? Query { get; init; }
    internal bool ForPseudoElement { get; init; }
    internal bool IsVertical { get; init; }
    internal (double Width, double Height)? UnitBasis { get; init; }
}
