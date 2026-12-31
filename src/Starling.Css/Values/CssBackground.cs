// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;

namespace Starling.Css.Values;

/// <summary>
/// A <c>&lt;length-percentage&gt;</c> reduced to <c>Px + Percent% of basis</c>.
/// Every background length, percentage and linear <c>calc()</c> has this form.
/// The value remembers whether it was a length, a percentage or a sum, which
/// decides how it serializes.
/// </summary>
public readonly record struct LinearLengthPercentage
{
    private readonly Kind _kind;

    private LinearLengthPercentage(double px, double percent, Kind kind)
    {
        Px = px;
        Percent = percent;
        _kind = kind;
    }

    private enum Kind
    {
        Length,
        Percentage,
        Sum,
    }

    public static LinearLengthPercentage Zero { get; } = Length(0);

    public double Px { get; }

    public double Percent { get; }

    internal bool IsLength => _kind == Kind.Length;

    internal CssValue ToCssValue() => _kind switch
    {
        Kind.Length => new CssLength(Px, CssLengthUnit.Px),
        Kind.Percentage => new CssPercentage(Percent),
        _ => new CssCalc(new CalcBinary(Px < 0 ? CalcOperator.Subtract : CalcOperator.Add,
            new CalcPercentage(Percent), new CalcLength(Math.Abs(Px), CssLengthUnit.Px), NumericType.LengthPercentage)),
    };

    public static LinearLengthPercentage Length(double px) => new(px, 0, Kind.Length);

    public static LinearLengthPercentage Percentage(double percent) => new(0, percent, Kind.Percentage);

    public static LinearLengthPercentage Sum(double px, double percent) => new(px, percent, Kind.Sum);

    /// <summary>The used length in px against <paramref name="basis"/> px.</summary>
    public double Resolve(double basis) => Px + (Percent / 100d * basis);

    /// <summary>The same distance measured from the opposite edge of <c>basis</c>: <c>100% - this</c>.</summary>
    public LinearLengthPercentage FromOppositeEdge()
        => _kind == Kind.Percentage ? Percentage(100 - Percent) : Sum(-Px, 100 - Percent);

    /// <summary>A length, a percentage, or a <c>calc()</c> sum, as CSSOM serializes it.</summary>
    public string Serialize()
    {
        switch (_kind)
        {
            case Kind.Length:
                return Number(Px) + "px";
            case Kind.Percentage:
                return Number(Percent) + "%";
            default:
                var sign = Px < 0 ? " - " : " + ";
                return "calc(" + Number(Percent) + "%" + sign + Number(Math.Abs(Px)) + "px)";
        }

        static string Number(double value)
        {
            var rounded = Math.Round(value, 6);
            return rounded == 0 ? "0" : rounded.ToString("0.######", CultureInfo.InvariantCulture);
        }
    }
}

/// <summary>CSS Backgrounds 3 §3.9 one axis of <c>background-repeat</c>.</summary>
public enum BackgroundRepeatStyle
{
    Repeat,
    Space,
    Round,
    NoRepeat,
}

/// <summary>CSS Backgrounds 3 §3.9 <c>&lt;repeat-style&gt;</c>, one value per axis.</summary>
public readonly record struct BackgroundRepeat(BackgroundRepeatStyle X, BackgroundRepeatStyle Y)
{
    public static BackgroundRepeat Initial { get; } = new(BackgroundRepeatStyle.Repeat, BackgroundRepeatStyle.Repeat);
}

/// <summary>CSS Backgrounds 3 §3.10 <c>background-attachment</c>.</summary>
public enum BackgroundAttachment
{
    Scroll,
    Fixed,
    Local,
}

/// <summary>CSS Backgrounds 3 §3.11 <c>background-origin</c>.</summary>
public enum BackgroundOrigin
{
    BorderBox,
    PaddingBox,
    ContentBox,
}

/// <summary>CSS Backgrounds 3 §3.12 and CSS Backgrounds 4 §3.8 <c>background-clip</c>.</summary>
public enum BackgroundClip
{
    BorderBox,
    PaddingBox,
    ContentBox,
    Text,
}

/// <summary>The edge a <c>background-position</c> offset is measured from.</summary>
public enum BackgroundEdge
{
    /// <summary>The left or top edge.</summary>
    Start,

    /// <summary>The right or bottom edge.</summary>
    End,
}

/// <summary>
/// One axis of a <c>background-position</c> (CSS Backgrounds 3 §3.6, CSS
/// Backgrounds 4 §3.4): an offset from an edge. A percentage offset aligns the
/// same point of the image and of the positioning area.
/// </summary>
public readonly record struct BackgroundPositionAxis(BackgroundEdge Edge, LinearLengthPercentage Offset)
{
    // With a step, clamp or comparison, sampling at two bases cannot
    // predict the value for a different, possibly negative free space.
    internal CalcNode? Calculation { get; init; }

    public static BackgroundPositionAxis Initial { get; } = new(BackgroundEdge.Start, LinearLengthPercentage.Percentage(0));

    public static BackgroundPositionAxis Center { get; } = new(BackgroundEdge.Start, LinearLengthPercentage.Percentage(50));

    /// <summary>The offset in px of the image's start edge from the area's start edge.</summary>
    public double Resolve(double areaSize, double imageSize)
    {
        var free = areaSize - imageSize;
        var offset = Calculation is { } expression && CssCalcResolver.ResolveNode(expression,
            CssResolutionContext.Default with { PercentageBasisPx = free }) is CalcLength length
            ? length.Value : Offset.Resolve(free);
        return Edge == BackgroundEdge.Start ? offset : free - offset;
    }

    internal CalcNode FromStart()
    {
        var node = Calculation ?? (Offset.ToCssValue() switch
        {
            CssPercentage p => new CalcPercentage(p.Value),
            CssLength l => new CalcLength(l.Value, l.Unit),
            CssCalc c => c.Expression,
            _ => throw new InvalidOperationException(),
        });
        return Edge == BackgroundEdge.Start ? node
            : new CalcBinary(CalcOperator.Subtract, new CalcPercentage(100), node, NumericType.LengthPercentage);
    }

    internal string Serialize()
    {
        if (Calculation is null)
        {
            return (Edge == BackgroundEdge.Start ? Offset : Offset.FromOppositeEdge()).Serialize();
        }
        var text = new StringBuilder();
        Cssom.CalculationText.AppendCalculation(text, FromStart());
        return text.ToString();
    }
}

/// <summary>CSS Backgrounds 3 §3.6 a resolved <c>&lt;bg-position&gt;</c>.</summary>
public readonly record struct BackgroundPosition(BackgroundPositionAxis X, BackgroundPositionAxis Y);

/// <summary>One axis of an explicit <c>background-size</c>; null length means <c>auto</c>.</summary>
public readonly record struct BackgroundSizeAxis(LinearLengthPercentage? Length)
{
    public static BackgroundSizeAxis Auto { get; } = new(null);

    public bool IsAuto => Length is null;
}

/// <summary>CSS Backgrounds 3 §3.9 <c>&lt;bg-size&gt;</c>.</summary>
public abstract record BackgroundSize
{
    private BackgroundSize()
    {
    }

    public static BackgroundSize Initial { get; } = new Explicit(BackgroundSizeAxis.Auto, BackgroundSizeAxis.Auto);

    public sealed record Cover : BackgroundSize;

    public sealed record Contain : BackgroundSize;

    public sealed record Explicit(BackgroundSizeAxis Width, BackgroundSizeAxis Height) : BackgroundSize;
}

/// <summary>A <c>background-image</c> layer.</summary>
public abstract record BackgroundImage
{
    private BackgroundImage()
    {
    }

    /// <summary><c>none</c>, or a value that is not a usable image.</summary>
    public sealed record None : BackgroundImage
    {
        public static None Instance { get; } = new();
    }

    /// <summary>A <c>url()</c>. <see cref="Resolution"/> is the image's pixel density in
    /// dppx: an <c>image-set()</c> candidate's resolution, otherwise 1.</summary>
    public sealed record Url(string Value, double Resolution) : BackgroundImage;

    /// <summary>A gradient, which has no natural size.</summary>
    public sealed record Gradient(CssGradient Value) : BackgroundImage;

    /// <summary>A solid image with no natural dimensions. A null color follows currentcolor.</summary>
    public sealed record Solid(CssColor? Color) : BackgroundImage;

    /// <summary>Images mixed in premultiplied sRGB. The weights can sum to less than one.</summary>
    public sealed record CrossFade(IReadOnlyList<CrossFadePart> Parts) : BackgroundImage;

    /// <summary>An <c>image-set()</c>. The option depends on the device, so paint
    /// picks it with <see cref="CssBackground.SelectImageSetOption"/>.</summary>
    public sealed record ImageSet(IReadOnlyList<ImageSetOption> Options) : BackgroundImage;
}

/// <summary>
/// One <c>image-set()</c> option (CSS Images 4 §2.4): a url or gradient, its
/// resolution in dppx, and its <c>type()</c> MIME type, if given.
/// </summary>
public sealed record ImageSetOption(BackgroundImage Image, double Resolution, string? Type);

public readonly record struct CrossFadePart(BackgroundImage Image, double Weight);

/// <summary>
/// One painted background layer: the <c>background-*</c> longhands at one
/// index, with the shorter lists repeated (CSS Backgrounds 3 §3.1).
/// </summary>
public sealed record BackgroundLayer
{
    public required BackgroundImage Image { get; init; }

    public required BackgroundSize Size { get; init; }

    public required BackgroundPosition Position { get; init; }

    public required BackgroundRepeat Repeat { get; init; }

    public required BackgroundAttachment Attachment { get; init; }

    public required BackgroundOrigin Origin { get; init; }

    public required BackgroundClip Clip { get; init; }
}

/// <summary>
/// Converts the stored values of the layered <c>background-*</c> longhands to
/// typed layers, and serializes their computed values. A stored value is one
/// layer's components, or a list whose layers are separated by the empty
/// keyword the value parser makes of a top-level comma. A component that is
/// not valid for the property takes the initial value.
/// </summary>
public static partial class CssBackground
{
    private static readonly CssKeyword CommaSeparator = new(string.Empty);

    /// <summary>The empty keyword that separates layers in a stored list.</summary>
    public static bool IsLayerSeparator(CssValue value) => value is CssKeyword { Name: "" or "," };

    /// <summary>Joins per-layer values into the stored shape: the value itself
    /// for one layer, otherwise one flat list with a separator between layers.</summary>
    public static CssValue JoinLayers(IReadOnlyList<CssValue> layers)
    {
        if (layers.Count == 1)
        {
            return layers[0];
        }

        var flat = new List<CssValue>(layers.Count * 2);
        for (var i = 0; i < layers.Count; i++)
        {
            if (i > 0)
            {
                flat.Add(CommaSeparator);
            }

            if (layers[i] is CssValueList components)
            {
                flat.AddRange(components.Values);
            }
            else
            {
                flat.Add(layers[i]);
            }
        }

        return new CssValueList(flat);
    }

    /// <summary>Splits a stored value into the components of each layer.</summary>
    public static List<IReadOnlyList<CssValue>> SplitLayers(CssValue? value)
    {
        var layers = new List<IReadOnlyList<CssValue>>();
        switch (value)
        {
            case null:
                break;
            case CssValueList list:
                {
                    var current = new List<CssValue>();
                    foreach (var item in list.Values)
                    {
                        if (IsLayerSeparator(item))
                        {
                            layers.Add(current);
                            current = [];
                        }
                        else
                        {
                            current.Add(item);
                        }
                    }

                    layers.Add(current);
                    break;
                }

            // The initial background-position is one keyword holding "0% 0%".
            case CssKeyword { Name: "0% 0%" }:
                layers.Add([new CssPercentage(0), new CssPercentage(0)]);
                break;
            default:
                layers.Add([value]);
                break;
        }

        return layers;
    }

    /// <summary>The layers of <c>background-image</c>. Each image is one
    /// component, so a list without separators, as interpolation builds, holds
    /// one layer per item.</summary>
    public static BackgroundImage[] ParseImages(CssValue? value)
    {
        if (value is CssValueList list && !list.Values.Any(IsLayerSeparator))
        {
            return [.. list.Values.Select(ParseImage)];
        }

        return [.. SplitLayers(value).Select(layer => layer.Count == 1 ? ParseImage(layer[0]) : BackgroundImage.None.Instance)];
    }

    // CSS Color 5 §7 permits two colors or two images, never one of each.
    // The grammar checks the pair before shorthands choose a longhand.
    internal static bool IsImageChoice(CssValue value)
        => value is CssFunctionValue { Name: "light-dark", Arguments: [var first, _] }
            && !CssColorExpression.IsColor(first);

    private static BackgroundImage ParseImage(CssValue value)
    {
        switch (value)
        {
            case CssUrl url when url.Value.Length > 0:
                return new BackgroundImage.Url(url.Value, 1);
            case CssGradient gradient when gradient.IsPaintable:
                return new BackgroundImage.Gradient(gradient);
            case CssFunctionValue { Name: "image", Arguments: [var color] }:
                return SolidImage(color) ?? BackgroundImage.None.Instance;
            case CssFunctionValue { Name: "cross-fade" } fade:
                return ParseCrossFade(fade);
            case CssFunctionValue { Name: "image-set" or "-webkit-image-set" } set:
                return ParseImageSet(set);
            case CssFunctionValue function when CssGradientParser.TryParseFunction(function, out var parsed) && parsed.IsPaintable:
                return new BackgroundImage.Gradient(parsed);
            default:
                return BackgroundImage.None.Instance;
        }
    }

    private static BackgroundImage ParseImageSet(CssFunctionValue set)
    {
        var options = new List<ImageSetOption>(set.Arguments.Count);
        foreach (var argument in set.Arguments)
        {
            var parts = argument is CssValueList option ? option.Values : [argument];
            if (parts.Count == 0)
            {
                continue;
            }

            var image = parts[0] switch
            {
                CssString text when text.Value.Length > 0 => new BackgroundImage.Url(text.Value, 1),
                CssFunctionValue { Name: "image-set" or "-webkit-image-set" } => BackgroundImage.None.Instance,
                var other => ParseImage(other),
            };
            if (image is BackgroundImage.None)
            {
                continue;
            }

            var resolution = 1d;
            string? type = null;
            for (var i = 1; i < parts.Count; i++)
            {
                switch (parts[i])
                {
                    case CssResolution r:
                        resolution = r.InDppx;
                        break;
                    case CssCalc:
                        // Valid at parse time. The element's context supplies
                        // the resolution before layout selects a candidate.
                        resolution = double.NaN;
                        break;
                    case CssFunctionValue { Name: "type", Arguments: [CssString mime] }:
                        type = mime.Value;
                        break;
                    default:
                        // A descriptor awaiting substitution cannot select
                        // a source yet. Never guess a URL during prefetch.
                        return BackgroundImage.None.Instance;
                }
            }

            options.Add(new ImageSetOption(image, resolution, type));
        }

        return options.Count == 0 ? BackgroundImage.None.Instance : new BackgroundImage.ImageSet(options);
    }

    /// <summary>
    /// [Spec] CSS Images 4 §2.4: the image of the <c>image-set()</c> option to
    /// use on a display of <paramref name="deviceScale"/> device pixels per
    /// CSS px. Options whose <c>type()</c> fails
    /// <paramref name="isTypeSupported"/> are skipped. Of the rest, the lowest
    /// resolution at or above the device scale wins, else the highest, as in
    /// Chrome and Firefox. A url carries the option's resolution. Returns
    /// null when no option is usable.
    /// </summary>
    public static BackgroundImage? SelectImageSetOption(IReadOnlyList<ImageSetOption> options, double deviceScale, Func<string, bool> isTypeSupported)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(isTypeSupported);
        if (!(deviceScale > 0) || !double.IsFinite(deviceScale) || options.Count == 0)
        {
            return null;
        }

        // Decoder support belongs to the host. Zero marks an unavailable
        // option because a zero-resolution image cannot paint either.
        Span<double> densities = options.Count <= 32 ? stackalloc double[options.Count] : new double[options.Count];
        for (var i = 0; i < options.Count; i++)
        {
            var option = options[i];
            densities[i] = option.Type is { } type && !isTypeSupported(type) ? 0 : option.Resolution;
        }
        var selected = CandidateIndex(densities, deviceScale);
        if (selected < 0)
        {
            return null;
        }
        var chosen = options[selected];
        return chosen.Image is BackgroundImage.Url url ? url with { Resolution = chosen.Resolution } : chosen.Image;
    }

    private static int CandidateIndex(ReadOnlySpan<double> densities, double scale)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.CssImageDensity(densities, scale) is { } index)
        {
            return index > 0 && index <= densities.Length ? index - 1 : -1;
        }
#endif
        int above = -1, highest = -1;
        for (var i = 0; i < densities.Length; i++)
        {
            var density = densities[i];
            if (density <= 0 || !double.IsFinite(density))
            {
                continue;
            }
            if (density >= scale && (above < 0 || density < densities[above]))
            {
                above = i;
            }
            if (highest < 0 || density > densities[highest])
            {
                highest = i;
            }
        }
        return above < 0 ? highest : above;
    }

    /// <summary>The layers of <c>background-position-x</c> (CSS Backgrounds 4 §3.4).</summary>
    public static BackgroundPositionAxis[] ParsePositionsX(CssValue? value)
        => [.. SplitLayers(value).Select(layer => TryParsePositionAxis(layer, horizontal: true, out var axis) ? axis : BackgroundPositionAxis.Initial)];

    /// <summary>The layers of <c>background-position-y</c> (CSS Backgrounds 4 §3.4).</summary>
    public static BackgroundPositionAxis[] ParsePositionsY(CssValue? value)
        => [.. SplitLayers(value).Select(layer => TryParsePositionAxis(layer, horizontal: false, out var axis) ? axis : BackgroundPositionAxis.Initial)];

    /// <summary>The layers of <c>background-size</c>.</summary>
    public static BackgroundSize[] ParseSizes(CssValue? value)
        => [.. SplitLayers(value).Select(ParseSize)];

    /// <summary>The layers of <c>background-repeat</c>.</summary>
    public static BackgroundRepeat[] ParseRepeats(CssValue? value)
        => [.. SplitLayers(value).Select(layer => TryParseRepeat(layer, out var repeat) ? repeat : BackgroundRepeat.Initial)];

    /// <summary>The layers of <c>background-attachment</c>.</summary>
    public static BackgroundAttachment[] ParseAttachments(CssValue? value)
        => [.. SplitLayers(value).Select(layer => Keyword(layer) switch
        {
            "fixed" => BackgroundAttachment.Fixed,
            "local" => BackgroundAttachment.Local,
            _ => BackgroundAttachment.Scroll,
        })];

    /// <summary>The layers of <c>background-origin</c>.</summary>
    public static BackgroundOrigin[] ParseOrigins(CssValue? value)
        => [.. SplitLayers(value).Select(layer => Keyword(layer) switch
        {
            "border-box" => BackgroundOrigin.BorderBox,
            "content-box" => BackgroundOrigin.ContentBox,
            _ => BackgroundOrigin.PaddingBox,
        })];

    /// <summary>The layers of <c>background-clip</c>.</summary>
    public static BackgroundClip[] ParseClips(CssValue? value)
        => [.. SplitLayers(value).Select(layer => Keyword(layer) switch
        {
            "padding-box" => BackgroundClip.PaddingBox,
            "content-box" => BackgroundClip.ContentBox,
            "text" => BackgroundClip.Text,
            _ => BackgroundClip.BorderBox,
        })];

    /// <summary>The bottom layer's clip: the clip list repeated to the number of
    /// <paramref name="images"/> entries, counting <c>none</c> entries too.</summary>
    public static BackgroundClip BottomClip(CssValue? images, CssValue? clips)
    {
        var parsed = ParseClips(clips);
        if (parsed.Length == 0)
        {
            return BackgroundClip.BorderBox;
        }

        return parsed[(Math.Max(SplitLayers(images).Count, 1) - 1) % parsed.Length];
    }

    /// <summary>
    /// The painted layers, top layer first. The number of layers is the number
    /// of <c>background-image</c> values; the other lists repeat to match
    /// (CSS Backgrounds 3 §3.1). Returns an empty list when every image is
    /// <c>none</c>.
    /// </summary>
    public static IReadOnlyList<BackgroundLayer> ResolveLayers(
        CssValue? images,
        CssValue? positionsX,
        CssValue? positionsY,
        CssValue? sizes,
        CssValue? repeats,
        CssValue? attachments,
        CssValue? origins,
        CssValue? clips)
    {
        var imageList = ParseImages(images);
        if (imageList.All(static i => i is BackgroundImage.None))
        {
            return [];
        }

        var x = ParsePositionsX(positionsX);
        var y = ParsePositionsY(positionsY);
        var size = ParseSizes(sizes);
        var repeat = ParseRepeats(repeats);
        var attachment = ParseAttachments(attachments);
        var origin = ParseOrigins(origins);
        var clip = ParseClips(clips);
        var layers = new BackgroundLayer[imageList.Length];
        for (var i = 0; i < layers.Length; i++)
        {
            layers[i] = new BackgroundLayer
            {
                Image = imageList[i],
                Position = new BackgroundPosition(x[i % x.Length], y[i % y.Length]),
                Size = size[i % size.Length],
                Repeat = repeat[i % repeat.Length],
                Attachment = attachment[i % attachment.Length],
                Origin = origin[i % origin.Length],
                Clip = clip[i % clip.Length],
            };
        }

        return layers;
    }

    /// <summary>
    /// Parses a <c>&lt;bg-position&gt;</c> (CSS Backgrounds 3 §3.6): one to
    /// four components. Returns false when the components do not form one.
    /// </summary>
    public static bool TryParsePosition(IReadOnlyList<CssValue> components, out BackgroundPosition position)
    {
        if (TrySplitPosition(components, out var x, out var y)
            && TryParsePositionAxis(x, horizontal: true, out var xAxis)
            && TryParsePositionAxis(y, horizontal: false, out var yAxis))
        {
            position = new(xAxis, yAxis);
            return true;
        }

        position = default;
        return false;
    }

    /// <summary>
    /// Splits the components of a <c>&lt;bg-position&gt;</c> into the
    /// components of <c>background-position-x</c> and <c>-y</c> (CSS
    /// Backgrounds 4 §3.4). A missing axis is <c>center</c>.
    /// </summary>
    public static bool TrySplitPosition(IReadOnlyList<CssValue> components, out IReadOnlyList<CssValue> x, out IReadOnlyList<CssValue> y)
    {
        CssValue center = new CssKeyword("center");
        x = [];
        y = [];
        switch (components.Count)
        {
            case 1:
                {
                    var c = components[0];
                    var name = KeywordName(c);
                    if (name is "top" or "bottom")
                    {
                        (x, y) = ([center], [c]);
                        return true;
                    }

                    if (IsLengthPercentage(c) || name is "left" or "right" or "center")
                    {
                        (x, y) = ([c], [center]);
                        return true;
                    }

                    return false;
                }

            case 2:
                {
                    var (a, b) = (components[0], components[1]);
                    var aName = KeywordName(a);
                    var bName = KeywordName(b);

                    // Two keywords may come in either order.
                    if (aName is "top" or "bottom" || bName is "left" or "right")
                    {
                        if (aName is null || bName is null)
                        {
                            return false;
                        }

                        (a, b, aName, bName) = (b, a, bName, aName);
                    }

                    if (!(IsLengthPercentage(a) || aName is "left" or "right" or "center")
                        || !(IsLengthPercentage(b) || bName is "top" or "bottom" or "center"))
                    {
                        return false;
                    }

                    (x, y) = ([a], [b]);
                    return true;
                }

            case 3:
            case 4:
                return TrySplitEdgeOffsets(components, out x, out y);
            default:
                return false;
        }
    }

    // The three- and four-value forms: each axis is `center` or an edge
    // keyword with an optional offset, in either order.
    private static bool TrySplitEdgeOffsets(IReadOnlyList<CssValue> components, out IReadOnlyList<CssValue> x, out IReadOnlyList<CssValue> y)
    {
        List<CssValue>? xs = null;
        List<CssValue>? ys = null;
        var centers = 0;
        var i = 0;
        x = [];
        y = [];
        while (i < components.Count)
        {
            var name = KeywordName(components[i]);
            var hasOffset = i + 1 < components.Count && IsLengthPercentage(components[i + 1]);
            var axis = hasOffset ? new List<CssValue> { components[i], components[i + 1] } : [components[i]];
            switch (name)
            {
                case "left" or "right" when xs is null:
                    xs = axis;
                    break;
                case "top" or "bottom" when ys is null:
                    ys = axis;
                    break;
                case "center" when !hasOffset:
                    centers++;
                    break;
                default:
                    return false;
            }

            i += axis.Count;
        }

        CssValue center = new CssKeyword("center");
        if (centers > 1 || (xs is null && ys is null) || (xs is not null && ys is not null && centers > 0))
        {
            return false;
        }

        x = xs ?? [center];
        y = ys ?? [center];
        return true;
    }

    /// <summary>
    /// Parses one layer of <c>background-position-x</c> or <c>-y</c> (CSS
    /// Backgrounds 4 §3.4): <c>center</c>, an edge keyword with an optional
    /// offset, or an offset alone.
    /// </summary>
    public static bool TryParsePositionAxis(IReadOnlyList<CssValue> components, bool horizontal, out BackgroundPositionAxis axis)
    {
        axis = default;
        var calculation = components.Count is 1 or 2 && components[^1] is CssCalc calc
            && HasFunction(calc.Expression) ? calc.Expression : null;
        if (components.Count == 1 && TryLength(components[0], out var only))
        {
            axis = new(BackgroundEdge.Start, only) { Calculation = calculation };
            return true;
        }

        if (components.Count is 0 or > 2)
        {
            return false;
        }

        var name = KeywordName(components[0]);
        var offset = LinearLengthPercentage.Percentage(0);
        if (components.Count == 2 && !TryLength(components[1], out offset))
        {
            return false;
        }

        var (start, end, logicalStart, logicalEnd) = horizontal
            ? ("left", "right", "x-start", "x-end")
            : ("top", "bottom", "y-start", "y-end");
        if (name == "center" && components.Count == 1)
        {
            axis = BackgroundPositionAxis.Center;
            return true;
        }

        if (name == start || name == logicalStart)
        {
            axis = new(BackgroundEdge.Start, offset) { Calculation = calculation };
            return true;
        }

        if (name == end || name == logicalEnd)
        {
            axis = new(BackgroundEdge.End, offset) { Calculation = calculation };
            return true;
        }

        return false;

        static bool HasFunction(CalcNode node) => node switch
        {
            CalcFunction => true,
            CalcBinary b => HasFunction(b.Left) || HasFunction(b.Right),
            CalcNegate n => HasFunction(n.Operand),
            _ => false,
        };
    }

    private static BackgroundSize ParseSize(IReadOnlyList<CssValue> layer)
    {
        if (layer.Count == 1)
        {
            switch (KeywordName(layer[0]))
            {
                case "cover":
                    return new BackgroundSize.Cover();
                case "contain":
                    return new BackgroundSize.Contain();
            }
        }

        if (layer.Count == 1 && TrySizeAxis(layer[0], out var only))
        {
            return new BackgroundSize.Explicit(only, BackgroundSizeAxis.Auto);
        }

        if (layer.Count == 2 && TrySizeAxis(layer[0], out var width) && TrySizeAxis(layer[1], out var height))
        {
            return new BackgroundSize.Explicit(width, height);
        }

        return BackgroundSize.Initial;

        static bool TrySizeAxis(CssValue value, out BackgroundSizeAxis axis)
        {
            if (value is CssKeyword { Name: "auto" })
            {
                axis = BackgroundSizeAxis.Auto;
                return true;
            }

            // A negative term in calc() can combine with a positive percentage.
            // Clamp the sum after the positioning area supplies the basis.
            if (TryLength(value, out var length) && (value is CssCalc || (length.Px >= 0 && length.Percent >= 0)))
            {
                axis = new(length);
                return true;
            }

            axis = default;
            return false;
        }
    }

    private static bool TryParseRepeat(IReadOnlyList<CssValue> layer, out BackgroundRepeat repeat)
    {
        repeat = BackgroundRepeat.Initial;
        if (layer.Count == 1)
        {
            switch (KeywordName(layer[0]))
            {
                case "repeat-x":
                    repeat = new(BackgroundRepeatStyle.Repeat, BackgroundRepeatStyle.NoRepeat);
                    return true;
                case "repeat-y":
                    repeat = new(BackgroundRepeatStyle.NoRepeat, BackgroundRepeatStyle.Repeat);
                    return true;
            }

            if (TryRepeatStyle(layer[0], out var both))
            {
                repeat = new(both, both);
                return true;
            }

            return false;
        }

        if (layer.Count == 2 && TryRepeatStyle(layer[0], out var x) && TryRepeatStyle(layer[1], out var y))
        {
            repeat = new(x, y);
            return true;
        }

        return false;

        static bool TryRepeatStyle(CssValue value, out BackgroundRepeatStyle style)
        {
            (var known, style) = KeywordName(value) switch
            {
                "repeat" => (true, BackgroundRepeatStyle.Repeat),
                "space" => (true, BackgroundRepeatStyle.Space),
                "round" => (true, BackgroundRepeatStyle.Round),
                "no-repeat" => (true, BackgroundRepeatStyle.NoRepeat),
                _ => (false, BackgroundRepeatStyle.Repeat),
            };
            return known;
        }
    }

    // Resolves absolute units only: a relative unit comes out NaN. Computed
    // values reach paint with relative units already resolved against the
    // element's own length context, so none are guessed here.
    private static readonly CssResolutionContext AbsoluteOnly = new(
        double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN,
        double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN,
        double.NaN, double.NaN, double.NaN);

    /// <summary>
    /// True when <paramref name="value"/> is a <c>&lt;length-percentage&gt;</c>
    /// in any unit. It checks a specified value's syntax and resolves nothing.
    /// </summary>
    public static bool IsLengthPercentage(CssValue value)
        => TryLength(CssCalcResolver.Resolve(value, CssResolutionContext.Default), out _);

    /// <summary>
    /// Reduces a length, percentage, unitless zero or linear <c>calc()</c> to
    /// its px and percentage parts. Fails for a length in a relative unit,
    /// which only the element's computed style can resolve.
    /// </summary>
    public static bool TryLength(CssValue value, out LinearLengthPercentage length)
    {
        switch (value)
        {
            case CssPercentage p:
                length = LinearLengthPercentage.Percentage(p.Value);
                return true;
            case CssNumber { Value: 0 }:
                length = LinearLengthPercentage.Zero;
                return true;
            case CssLength l when Px(l) is { } px:
                length = LinearLengthPercentage.Length(px);
                return true;
            case CssCalc calc:
                {
                    var at0 = CssCalcResolver.Resolve(calc, AbsoluteOnly with { PercentageBasisPx = 0 });
                    var at100 = CssCalcResolver.Resolve(calc, AbsoluteOnly with { PercentageBasisPx = 100 });
                    if (at0 is CssLength l0 && at100 is CssLength l100 && Px(l0) is { } px0 && Px(l100) is { } px100)
                    {
                        length = LinearLengthPercentage.Sum(px0, px100 - px0);
                        return true;
                    }

                    break;
                }
        }

        length = default;
        return false;

        static double? Px(CssLength l)
            => CssCalcResolver.Resolve(l, AbsoluteOnly) is CssLength { Unit: CssLengthUnit.Px, Value: var px } && double.IsFinite(px) ? px : null;
    }

    private static string? KeywordName(CssValue value) => value is CssKeyword k ? k.Name.ToLowerInvariant() : null;

    private static string? Keyword(IReadOnlyList<CssValue> layer) => layer.Count == 1 ? KeywordName(layer[0]) : null;

    // ---- computed-value serialization (CSSOM §6.7.2) -------------------------

    /// <summary>The resolved value of <c>background-image</c>.</summary>
    public static string SerializeImages(CssValue? value)
        => Join(SplitImageComponents(value), layer => layer switch
        {
            CssUrl url => "url(\"" + url.Value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\")",
            var other => Cascade.ComputedStyle.ToCssText(other),
        });

    private static IEnumerable<CssValue> SplitImageComponents(CssValue? value)
    {
        if (value is CssValueList list && !list.Values.Any(IsLayerSeparator))
        {
            return list.Values;
        }

        return SplitLayers(value).Select(layer => layer.Count == 1 ? layer[0] : new CssKeyword("none"));
    }

    /// <summary>The resolved value of <c>background-position-x</c> or <c>-y</c>:
    /// one length-percentage per layer, measured from the start edge.</summary>
    public static string SerializePositionAxes(BackgroundPositionAxis[] axes)
        => Join(axes, static axis => axis.Serialize());

    /// <summary>The resolved value of <c>background-size</c>.</summary>
    public static string SerializeSizes(BackgroundSize[] sizes)
        => Join(sizes, size => size switch
        {
            BackgroundSize.Cover => "cover",
            BackgroundSize.Contain => "contain",
            BackgroundSize.Explicit { Height.IsAuto: true } e => Axis(e.Width),
            BackgroundSize.Explicit e => Axis(e.Width) + " " + Axis(e.Height),
            _ => "auto",
        });

    /// <summary>The resolved value of <c>background-repeat</c>, in its shortest form.</summary>
    public static string SerializeRepeats(BackgroundRepeat[] repeats)
        => Join(repeats, repeat => repeat switch
        {
            { X: BackgroundRepeatStyle.Repeat, Y: BackgroundRepeatStyle.NoRepeat } => "repeat-x",
            { X: BackgroundRepeatStyle.NoRepeat, Y: BackgroundRepeatStyle.Repeat } => "repeat-y",
            var r when r.X == r.Y => Style(r.X),
            var r => Style(r.X) + " " + Style(r.Y),
        });

    /// <summary>The resolved value of <c>background-attachment</c>.</summary>
    public static string SerializeAttachments(BackgroundAttachment[] attachments)
        => Join(attachments, a => a switch
        {
            BackgroundAttachment.Fixed => "fixed",
            BackgroundAttachment.Local => "local",
            _ => "scroll",
        });

    /// <summary>The resolved value of <c>background-origin</c>.</summary>
    public static string SerializeOrigins(BackgroundOrigin[] origins)
        => Join(origins, o => o switch
        {
            BackgroundOrigin.BorderBox => "border-box",
            BackgroundOrigin.ContentBox => "content-box",
            _ => "padding-box",
        });

    /// <summary>The resolved value of <c>background-clip</c>.</summary>
    public static string SerializeClips(BackgroundClip[] clips)
        => Join(clips, c => c switch
        {
            BackgroundClip.PaddingBox => "padding-box",
            BackgroundClip.ContentBox => "content-box",
            BackgroundClip.Text => "text",
            _ => "border-box",
        });

    private static string Axis(BackgroundSizeAxis axis) => axis.Length is { } length ? length.Serialize() : "auto";

    private static string Style(BackgroundRepeatStyle style) => style switch
    {
        BackgroundRepeatStyle.Space => "space",
        BackgroundRepeatStyle.Round => "round",
        BackgroundRepeatStyle.NoRepeat => "no-repeat",
        _ => "repeat",
    };

    private static string Join<T>(IEnumerable<T> items, Func<T, string> serialize)
    {
        var builder = new StringBuilder();
        foreach (var item in items)
        {
            if (builder.Length > 0)
            {
                builder.Append(", ");
            }

            builder.Append(serialize(item));
        }

        return builder.ToString();
    }
}
