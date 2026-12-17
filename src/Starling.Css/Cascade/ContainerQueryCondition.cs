// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Media;
using Starling.Css.Parser;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cascade;

[Flags]
internal enum ContainerFeatures
{
    None = 0,
    Width = 1,
    Height = 2,
    Inline = 4,
    Block = 8,
    Style = 16,
}

internal sealed class ContainerQueryCondition(MediaQuery query)
{
    private readonly ContainerFeatures _required = RequiredFeatures(query.Condition);

    public bool QueriesStyle => (_required & ContainerFeatures.Style) != 0;
    public bool QueriesSize => (_required & ~ContainerFeatures.Style) != 0;

    public bool Matches(MediaContext? size, ComputedStyle? style, Element container) =>
        query is { MediaType: null, Condition: { } condition } &&
        MediaQueryEvaluator.EvaluateCondition(condition, feature => feature switch
        {
            ContainerStyleFeature property when style is not null => MatchesStyle(property, style, container),
            _ when size is not null && FeaturesOf(feature) != ContainerFeatures.None =>
                MediaQueryEvaluator.EvaluateFeature(feature, size, style?.LengthContext ?? CssResolutionContext.Default),
            _ => null,
        }) == true;

    public bool CanQuery(QueryContainer? container)
    {
        if (!QueriesSize)
        {
            return QueriesStyle;
        }

        if (container is null)
        {
            return false;
        }

        var width = ContainerFeatures.Width | (container.IsVertical ? ContainerFeatures.Block : ContainerFeatures.Inline);
        var height = ContainerFeatures.Height | (container.IsVertical ? ContainerFeatures.Inline : ContainerFeatures.Block);
        return (container.SupportsWidth || (_required & width) == 0)
            && (container.Height.HasValue || (_required & height) == 0);
    }

    private static bool MatchesStyle(ContainerStyleFeature feature, ComputedStyle style, Element container)
    {
        if (!style.CustomProperties.TryGetValue(feature.Name, out var actual))
        {
            return false;
        }

        style.Registrations.TryGetValue(feature.Name, out var registration);
        if (feature.Value is not { } expected)
        {
            return registration?.InitialValue is not { } initial || !ComputedStyle.SameComponents(actual, initial);
        }

        if (CssValueParser.ContainsSubstitutionFunction(expected))
        {
            var substituted = new List<CssComponentValue>();
            if (!ArbitrarySubstitution.TrySubstitute(expected, new ArbitrarySubstitution.MapLookup(style.CustomProperties), container, substituted))
            {
                return false;
            }

            expected = substituted;
        }

        if (registration is not null)
        {
            if (!registration.Syntax.Matches(expected))
            {
                return false;
            }

            expected = registration.Syntax.Compute(expected, style.LengthContext, container.OwnerDocument?.BaseUrl);
        }

        return ComputedStyle.SameComponents(actual, expected);
    }

    private static ContainerFeatures RequiredFeatures(MediaCondition? condition) => condition switch
    {
        MediaConditionNot not => RequiredFeatures(not.Inner),
        MediaConditionAnd and => Union(and.Parts),
        MediaConditionOr or => Union(or.Parts),
        MediaConditionFeature feature => RequiredFeatures(feature.Feature),
        _ => ContainerFeatures.None,
    };

    private static ContainerFeatures RequiredFeatures(MediaFeature feature)
    {
        var axes = FeaturesOf(feature);
        // Font-relative thresholds depend on the selected container's style as well as its size.
        var readsFont = feature switch
        {
            MediaFeaturePlain plain => MediaQueryEvaluator.IsFontLength(plain.Value),
            MediaFeatureRange range => MediaQueryEvaluator.IsFontLength(range.V1) || MediaQueryEvaluator.IsFontLength(range.V2),
            _ => false,
        };
        return axes != ContainerFeatures.None && readsFont ? axes | ContainerFeatures.Style : axes;
    }

    private static ContainerFeatures Union(IReadOnlyList<MediaCondition> parts)
    {
        var axes = ContainerFeatures.None;
        foreach (var part in parts)
        {
            axes |= RequiredFeatures(part);
        }

        return axes;
    }

    private static ContainerFeatures FeaturesOf(MediaFeature feature)
    {
        if (feature is ContainerStyleFeature)
        {
            return ContainerFeatures.Style;
        }

        var name = feature switch
        {
            MediaFeatureBoolean boolean => boolean.Name,
            MediaFeaturePlain plain => plain.Name,
            MediaFeatureRange range => range.Name,
            _ => null,
        };
        return name switch
        {
            "width" or "min-width" or "max-width" => ContainerFeatures.Width,
            "height" or "min-height" or "max-height" => ContainerFeatures.Height,
            "inline-size" or "min-inline-size" or "max-inline-size" => ContainerFeatures.Inline,
            "block-size" or "min-block-size" or "max-block-size" => ContainerFeatures.Block,
            "aspect-ratio" or "min-aspect-ratio" or "max-aspect-ratio" or "orientation" => ContainerFeatures.Width | ContainerFeatures.Height,
            _ => ContainerFeatures.None,
        };
    }
}
