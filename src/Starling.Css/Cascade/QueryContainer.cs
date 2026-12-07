// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Media;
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
        if (style.Get(PropertyId.ContainerType) is not CssKeyword { Name: "size" or "inline-size" } type)
        {
            return null;
        }

        var vertical = style.Get(PropertyId.WritingMode) is CssKeyword { Name: not "horizontal-tb" };
        return new QueryContainer(width, type.Name == "size" || vertical ? height : null)
        {
            IsVertical = vertical,
            SupportsWidth = type.Name == "size" || !vertical,
            Names = style.Get(PropertyId.ContainerName) switch
            {
                CssKeyword { Name: "none" } => [],
                CssKeyword keyword => [keyword.Ident],
                CssValueList list => [.. list.Values.OfType<CssKeyword>().Select(static keyword => keyword.Ident)],
                _ => [],
            },
        };
    }
}

/// <summary>
/// A query container size that a computed style read: through a <c>cq*</c> unit
/// or an unnamed query when <see cref="Name"/> is null, else through a query for
/// that container name. An axis is null when no container answered it.
/// </summary>
public readonly record struct ContainerRead(string? Name, double? Width, double? Height)
{
    internal ContainerSizeQuery? Query { get; init; }
    internal bool IsVertical { get; init; }
}

[Flags]
internal enum ContainerAxes
{
    None = 0,
    Width = 1,
    Height = 2,
    Inline = 4,
    Block = 8,
}

internal sealed class ContainerSizeQuery(MediaQuery query)
{
    private readonly ContainerAxes _axes = RequiredAxes(query.Condition);

    public bool Matches(MediaContext context) =>
        query is { MediaType: null, Condition: { } condition } &&
        MediaQueryEvaluator.EvaluateCondition(condition, feature =>
            FeatureAxes(feature) == ContainerAxes.None ? null : MediaQueryEvaluator.EvaluateFeature(feature, context)) == true;

    public bool CanQuery(QueryContainer container)
    {
        var width = ContainerAxes.Width | (container.IsVertical ? ContainerAxes.Block : ContainerAxes.Inline);
        var height = ContainerAxes.Height | (container.IsVertical ? ContainerAxes.Inline : ContainerAxes.Block);
        return _axes != ContainerAxes.None
            && (container.SupportsWidth || (_axes & width) == 0)
            && (container.Height.HasValue || (_axes & height) == 0);
    }

    private static ContainerAxes RequiredAxes(MediaCondition? condition) => condition switch
    {
        MediaConditionNot not => RequiredAxes(not.Inner),
        MediaConditionAnd and => Union(and.Parts),
        MediaConditionOr or => Union(or.Parts),
        MediaConditionFeature feature => FeatureAxes(feature.Feature),
        _ => ContainerAxes.None,
    };

    private static ContainerAxes Union(IReadOnlyList<MediaCondition> parts)
    {
        var axes = ContainerAxes.None;
        foreach (var part in parts)
        {
            axes |= RequiredAxes(part);
        }

        return axes;
    }

    private static ContainerAxes FeatureAxes(MediaFeature feature)
    {
        var name = feature switch
        {
            MediaFeatureBoolean boolean => boolean.Name,
            MediaFeaturePlain plain => plain.Name,
            MediaFeatureRange range => range.Name,
            _ => null,
        };
        return name switch
        {
            "width" or "min-width" or "max-width" => ContainerAxes.Width,
            "height" or "min-height" or "max-height" => ContainerAxes.Height,
            "inline-size" or "min-inline-size" or "max-inline-size" => ContainerAxes.Inline,
            "block-size" or "min-block-size" or "max-block-size" => ContainerAxes.Block,
            "aspect-ratio" or "min-aspect-ratio" or "max-aspect-ratio" or "orientation" => ContainerAxes.Width | ContainerAxes.Height,
            _ => ContainerAxes.None,
        };
    }
}
