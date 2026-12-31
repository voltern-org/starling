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
    Unsupported = 32,
    UnitBasis = 64,
    Scroll = 128,
}

internal sealed class ContainerQueryCondition(string? name, MediaCondition? condition)
{
    private readonly ContainerFeatures _required = RequiredFeatures(condition);

    public string? Name { get; } = name;
    public bool QueriesScroll => (_required & ContainerFeatures.Scroll) != 0;
    public bool QueriesStyle => condition is null || QueriesScroll || (_required & ContainerFeatures.Style) != 0;
    public bool QueriesSize => (_required & (ContainerFeatures.Width | ContainerFeatures.Height | ContainerFeatures.Inline | ContainerFeatures.Block)) != 0;
    public bool ReadsUnitBasis => (_required & ContainerFeatures.UnitBasis) != 0;

    public static IReadOnlyList<ContainerQueryCondition> ParseList(IReadOnlyList<CssComponentValue> prelude)
    {
        var parser = new MediaQueryParser(prelude);
        var queries = new List<ContainerQueryCondition>();
        do
        {
            if (!parser.TryReadContainerCondition(out var name, out var condition))
            {
                return [];
            }

            // CSS Conditional 5: an unsupported feature disqualifies this
            // condition even under `or`, but not its comma-separated siblings.
            var query = new ContainerQueryCondition(name, condition);
            if ((query._required & ContainerFeatures.Unsupported) == 0)
            {
                queries.Add(query);
            }
        }
        while (parser.ConsumeComma());

        return queries;
    }

    public bool Matches(MediaContext? size, ComputedStyle? style, Element container, (double Width, double Height)? unitBasis)
    {
        if (condition is null)
        {
            return true;
        }

        var lengths = style?.LengthContext ?? CssResolutionContext.Default;
        if (unitBasis is { } basis)
        {
            lengths = lengths with
            {
                ContainerWidthPx = basis.Width,
                ContainerHeightPx = basis.Height,
                WritingMode = size?.VerticalContainer == true ? WritingMode.VerticalRl : WritingMode.HorizontalTb,
            };
        }

        return MediaQueryEvaluator.EvaluateCondition(condition, feature => feature switch
        {
            ContainerStyleFeature property when style is not null => MatchesStyle(property, style, container),
            ContainerScrollFeature scroll when style is not null => scroll.Matches(container, style),
            _ when size is not null => MediaQueryEvaluator.EvaluateFeature(ResolveThresholds(feature), size, lengths),
            _ => null,
        }) == true;

        MediaFeature ResolveThresholds(MediaFeature feature) => feature switch
        {
            MediaFeaturePlain { Value: ContainerSizeSubstitution or ContainerSizeExpression } plain => plain with { Value = Resolve(plain.Value) },
            MediaFeatureRange range when range.V1 is ContainerSizeSubstitution or ContainerSizeExpression
                || range.V2 is ContainerSizeSubstitution or ContainerSizeExpression
                => range with { V1 = Resolve(range.V1), V2 = Resolve(range.V2) },
            _ => feature,
        };

        MediaFeatureValue? Resolve(MediaFeatureValue? threshold)
        {
            if (threshold is ContainerSizeExpression expression)
            {
                var bound = TreeCounting.Bind(expression.Value, container);
                return ReferenceEquals(bound, expression.Value) ? threshold : new ContainerSizeExpression(bound);
            }
            if (threshold is not ContainerSizeSubstitution substitution)
            {
                return threshold;
            }

            var substituted = new List<CssComponentValue>();
            if (!ArbitrarySubstitution.TrySubstitute(substitution.Tokens, new ArbitrarySubstitution.MapLookup(style!.CustomProperties, style.LengthContext), container, substituted)
                || CssRandom.Contains(substituted))
            {
                return threshold;
            }

            var value = TreeCounting.Bind(CssValueParser.Parse(substituted), container);
            return value is CssKeyword keyword ? new MediaFeatureIdent(keyword.Name) : new ContainerSizeExpression(value);
        }
    }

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

        // A query does not supply an element to a random function. A
        // variable may already have resolved the choice on its container.
        if (CssRandom.Contains(expected))
        {
            return false;
        }
        if (CssValueParser.ContainsSubstitutionFunction(expected))
        {
            var substituted = new List<CssComponentValue>();
            if (!ArbitrarySubstitution.TrySubstitute(expected, new ArbitrarySubstitution.MapLookup(style.CustomProperties, style.LengthContext), container, substituted)
                || CssRandom.Contains(substituted))
            {
                return false;
            }

            expected = substituted;
        }

        if (registration is not null)
        {
            if (!registration.Syntax.IsUniversal)
            {
                expected = TreeCounting.BindTokens(expected, container);
            }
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
        return feature switch
        {
            MediaFeaturePlain plain => axes | Dependencies(plain.Value),
            MediaFeatureRange range => axes | Dependencies(range.V1) | Dependencies(range.V2),
            _ => axes,
        };
    }

    // A substitution can introduce a container unit after selection.
    private static ContainerFeatures Dependencies(MediaFeatureValue? value) => value switch
    {
        ContainerSizeSubstitution => ContainerFeatures.Style | ContainerFeatures.UnitBasis,
        ContainerSizeExpression expression when CssCalcResolver.UsesContainerUnits(expression.Value) => ContainerFeatures.Style | ContainerFeatures.UnitBasis,
        ContainerSizeExpression => ContainerFeatures.Style,
        _ => ContainerFeatures.None,
    };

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
        if (feature is ContainerScrollFeature scroll)
        {
            return scroll.IsSupported ? ContainerFeatures.Scroll : ContainerFeatures.Unsupported;
        }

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
            _ => ContainerFeatures.Unsupported,
        };
    }
}
