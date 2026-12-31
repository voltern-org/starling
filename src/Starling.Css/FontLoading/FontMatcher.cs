// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;
using Starling.Css.Values;

namespace Starling.Css.FontLoading;

/// <summary>Builds a <see cref="FontSelection"/> from computed CSS values.</summary>
public static class ComputedFontSelection
{
    private static readonly CssPercentage s_normalWidth = new(100);

    internal static CssValue ComputeWidth(CssValue value) => value switch
    {
        CssKeyword { Name: "normal" } => s_normalWidth,
        CssKeyword keyword when StretchKeywordPercent(keyword.Name) is { } width => new CssPercentage(width),
        CssPercentage { Value: < 0 or double.NaN } negative => new CssPercentage(FontAdjustment.ClampSelection(negative.Value, weight: false)),
        _ => value,
    };

    /// <summary>
    /// The selection the computed <c>font-weight</c>, <c>font-stretch</c> and
    /// <c>font-style</c> values ask for. A missing or unrecognised value
    /// takes its initial value.
    /// </summary>
    public static FontSelection From(CssValue? weight, CssValue? stretch, CssValue? style)
    {
        var w = weight is CssNumber { Value: >= 1 and <= 1000 } n ? (float)n.Value : (float)FontWeightValue.Normal;
        var width = stretch switch
        {
            CssPercentage { Value: >= 0 } pct => (float)pct.Value,
            CssKeyword kw when StretchKeywordPercent(kw.Name) is { } keyword => keyword,
            _ => 100f,
        };
        var slope = style switch
        {
            CssKeyword { Name: "italic" } => FontStyleRequest.Italic,
            CssKeyword { Name: "oblique" } => FontStyleRequest.Oblique(FontStyleRequest.DefaultObliqueAngle),
            CssValueList { Values: [CssKeyword { Name: "oblique" }, CssAngle angle, ..] } => FontStyleRequest.Oblique((float)angle.InDegrees),
            CssValueList { Values: [CssKeyword { Name: "oblique" }, ..] } => FontStyleRequest.Oblique(FontStyleRequest.DefaultObliqueAngle),
            _ => FontStyleRequest.Normal,
        };
        return new FontSelection(w, width, slope);
    }

    /// <summary>Returns a canonical CSS generic family keyword, or null for a family name.</summary>
    public static string? GenericFamilyKeyword(string name)
    {
        var keyword = AsciiCase.Lowercase(name);
        return Properties.FontFamilyValueParser.IsGenericFamilyKeyword(keyword) ? keyword : null;
    }

    /// <summary>The percentage a <c>font-stretch</c> keyword stands for
    /// (CSS Fonts 4 §2.3), or null for any other name.</summary>
    public static float? StretchKeywordPercent(string name) => name switch
    {
        "ultra-condensed" => 50f,
        "extra-condensed" => 62.5f,
        "condensed" => 75f,
        "semi-condensed" => 87.5f,
        "normal" => 100f,
        "semi-expanded" => 112.5f,
        "expanded" => 125f,
        "extra-expanded" => 150f,
        "ultra-expanded" => 200f,
        _ => null,
    };
}

/// <summary>An inclusive range of descriptor values. A static face has
/// <see cref="Min"/> equal to <see cref="Max"/>.</summary>
public readonly record struct FontRange
{
    public FontRange(float min, float max)
    {
        Min = Math.Min(min, max);
        Max = Math.Max(min, max);
    }

    public static FontRange Single(float value) => new(value, value);

    public float Min { get; }

    public float Max { get; }

    /// <summary>The value in this range closest to <paramref name="value"/>.</summary>
    public float Clamp(float value) => Math.Clamp(value, Min, Max);
}

/// <summary>
/// The slope a font face supports: upright, italic, or a range of oblique
/// angles. An upright face matches as oblique 0deg (CSS Fonts 4 §5.2).
/// </summary>
public readonly record struct FontFaceSlope
{
    private FontFaceSlope(FontStyleKind kind, FontRange angles)
    {
        Kind = kind;
        Angles = angles;
    }

    public static FontFaceSlope Upright => default;

    public static FontFaceSlope Italic => new(FontStyleKind.Italic, default);

    public static FontFaceSlope Oblique(FontRange angles) => new(FontStyleKind.Oblique, angles);

    public FontStyleKind Kind { get; }

    /// <summary>The oblique angles in degrees. An upright face covers 0deg;
    /// an italic face covers none.</summary>
    public FontRange Angles { get; }
}

/// <summary>
/// The style ranges of one font face: its <c>font-weight</c>,
/// <c>font-stretch</c> and <c>font-style</c> descriptors, or the values the
/// font file declares for an installed face.
/// </summary>
public readonly record struct FontFaceTraits(FontRange Weight, FontRange Width, FontFaceSlope Slope)
{
    /// <summary>The traits of a face whose descriptors are all <c>auto</c>.</summary>
    public static FontFaceTraits Default => new(FontRange.Single(400f), FontRange.Single(100f), FontFaceSlope.Upright);

    /// <summary>The traits that serialized <c>@font-face</c> descriptors
    /// describe. A descriptor that is <c>auto</c> or empty takes its default.</summary>
    public static FontFaceTraits FromDescriptors(string weight, string stretch, string style) =>
        new(FontFaceDescriptorParser.WeightRange(weight), FontFaceDescriptorParser.WidthRange(stretch), FontFaceDescriptorParser.SlopeOf(style));
}

/// <summary>
/// The weight, width and slope ranges an <c>@font-face</c> rule declares. A
/// null axis is <c>auto</c>: the range the font data itself declares, known
/// once the face loads (CSS Fonts 4 §4.5).
/// </summary>
public readonly record struct DeclaredFontFaceTraits(FontRange? Weight, FontRange? Width, FontFaceSlope? Slope)
{
    /// <summary>Every axis declared as in <paramref name="traits"/>.</summary>
    public static DeclaredFontFaceTraits Of(FontFaceTraits traits) => new(traits.Weight, traits.Width, traits.Slope);

    /// <summary>The traits that serialized <c>@font-face</c> descriptors
    /// declare; an empty or <c>auto</c> descriptor leaves its axis null.</summary>
    public static DeclaredFontFaceTraits FromDescriptors(string weight, string stretch, string style) => new(
        IsAuto(weight) ? null : FontFaceDescriptorParser.WeightRange(weight),
        IsAuto(stretch) ? null : FontFaceDescriptorParser.WidthRange(stretch),
        IsAuto(style) ? null : FontFaceDescriptorParser.SlopeOf(style));

    /// <summary>The traits with each <c>auto</c> axis taken from
    /// <paramref name="own"/>.</summary>
    public FontFaceTraits Resolve(FontFaceTraits own) => new(Weight ?? own.Weight, Width ?? own.Width, Slope ?? own.Slope);

    private static bool IsAuto(string descriptor)
    {
        var trimmed = descriptor.AsSpan().Trim();
        return trimmed.IsEmpty || trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>A font face the matcher can rank.</summary>
public interface IFontFaceCandidate
{
    FontFaceTraits Traits { get; }
}

/// <summary>
/// The CSS Fonts 4 §5.2 step 4 font matching algorithm. It narrows the faces
/// of one family by width, then style, then weight. Faces that tie on all
/// three stay together, so faces that differ only in <c>unicode-range</c>
/// form one composite face.
/// </summary>
public static class FontMatcher
{
    // Ranks within one step are tier * TierSize + distance, so a face in an
    // earlier search phase always beats a later one.
    private const float TierSize = 100_000f;

    // CSS Fonts 4 §5.2: the oblique angle an italic request prefers and the
    // threshold between small and large oblique requests.
    private const float ItalicObliqueAngle = 11f;

    /// <summary>Removes from <paramref name="faces"/> every face the
    /// algorithm does not select for <paramref name="request"/>.</summary>
    public static void Narrow<T>(List<T> faces, FontSelection request)
        where T : IFontFaceCandidate
    {
        ArgumentNullException.ThrowIfNull(faces);
        Keep(faces, request, Step.Width);
        Keep(faces, request, Step.Style);
        Keep(faces, request, Step.Weight);
    }

    /// <summary>True when a face with <paramref name="face"/> traits drawn for
    /// <paramref name="request"/> needs synthetic bold: the request is bold
    /// (600 or more) and the face reaches no bold weight.</summary>
    public static bool NeedsSyntheticBold(FontFaceTraits face, FontSelection request) =>
        request.Weight >= 600f && face.Weight.Max < 600f;

    /// <summary>True when an upright face drawn for an italic or oblique
    /// request needs a synthetic slant.</summary>
    public static bool NeedsSyntheticOblique(FontFaceTraits face, FontSelection request) =>
        face.Slope.Kind == FontStyleKind.Normal
        && request.Style.Kind != FontStyleKind.Normal
        && !(request.Style.Kind == FontStyleKind.Oblique && request.Style.ObliqueAngle == 0f);

    private enum Step
    {
        Width,
        Style,
        Weight,
    }

    private static void Keep<T>(List<T> faces, FontSelection request, Step step)
        where T : IFontFaceCandidate
    {
        if (faces.Count <= 1)
        {
            return;
        }

        var best = float.MaxValue;
        foreach (var face in faces)
        {
            best = Math.Min(best, Rank(face.Traits, request, step));
        }

        var kept = 0;
        for (var i = 0; i < faces.Count; i++)
        {
            if (Rank(faces[i].Traits, request, step) == best)
            {
                faces[kept++] = faces[i];
            }
        }

        faces.RemoveRange(kept, faces.Count - kept);
    }

    private static float Rank(FontFaceTraits traits, FontSelection request, Step step) => step switch
    {
        Step.Width => WidthRank(request.Width, traits.Width.Clamp(request.Width)),
        Step.Style => StyleRank(request.Style, traits.Slope),
        _ => WeightRank(request.Weight, traits.Weight.Clamp(request.Weight)),
    };

    // At or below 100% narrower widths come first, descending, then wider
    // ones ascending; above 100% the reverse.
    private static float WidthRank(float desired, float candidate)
    {
        if (candidate == desired)
        {
            return 0f;
        }

        var distance = Math.Abs(candidate - desired);
        var preferred = desired <= 100f ? candidate < desired : candidate > desired;
        return preferred ? distance : TierSize + distance;
    }

    // From 400 to 500: heavier weights up to 500 ascending, then lighter
    // weights descending, then weights above 500 ascending. Below 400 lighter
    // weights come first; above 500 heavier ones do.
    private static float WeightRank(float desired, float candidate)
    {
        if (candidate == desired)
        {
            return 0f;
        }

        var distance = Math.Abs(candidate - desired);
        if (desired is >= 400f and <= 500f)
        {
            if (candidate > desired && candidate <= 500f)
            {
                return distance;
            }

            return candidate < desired ? TierSize + distance : (2 * TierSize) + distance;
        }

        var preferred = desired < 400f ? candidate < desired : candidate > desired;
        return preferred ? distance : TierSize + distance;
    }

    private static float StyleRank(FontStyleRequest request, FontFaceSlope face)
    {
        switch (request.Kind)
        {
            case FontStyleKind.Italic:
                // Italic, then positive obliques from 11deg up and then down,
                // then upright, then negative obliques.
                if (face.Kind == FontStyleKind.Italic)
                {
                    return 0f;
                }

                return ItalicFallbackRank(face.Angles.Clamp(ItalicObliqueAngle));
            case FontStyleKind.Oblique:
                return ObliqueRank(request.ObliqueAngle, face);
            default:
                // Upright and positive obliques ascending, then italic, then
                // negative obliques descending.
                if (face.Kind == FontStyleKind.Italic)
                {
                    return TierSize;
                }

                var angle = face.Angles.Clamp(0f);
                return angle >= 0f ? angle : (2 * TierSize) - angle;
        }
    }

    private static float ObliqueRank(float desired, FontFaceSlope face)
    {
        if (face.Kind == FontStyleKind.Italic)
        {
            return 3 * TierSize;
        }

        // A negative request searches the mirror image of a positive one.
        var range = desired < 0f ? new FontRange(-face.Angles.Max, -face.Angles.Min) : face.Angles;
        var target = Math.Abs(desired);
        var candidate = range.Clamp(target);
        if (candidate == target)
        {
            return 0f;
        }

        if (candidate > 0f)
        {
            var above = candidate > target;
            var aboveFirst = target >= ItalicObliqueAngle;
            return (above == aboveFirst ? TierSize : 2 * TierSize) + Math.Abs(candidate - target);
        }

        // Italic faces (tier 3) come before upright and opposite-direction
        // obliques.
        return (4 * TierSize) - candidate;
    }

    // The italic search after italic faces: obliques at or above 11deg
    // ascending, then positive ones below 11deg descending, then angles at or
    // below 0deg descending.
    private static float ItalicFallbackRank(float candidate)
    {
        if (candidate >= ItalicObliqueAngle)
        {
            return TierSize + (candidate - ItalicObliqueAngle);
        }

        if (candidate > 0f)
        {
            return (2 * TierSize) + (ItalicObliqueAngle - candidate);
        }

        return (3 * TierSize) - candidate;
    }
}
