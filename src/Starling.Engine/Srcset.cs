using System.Globalization;
using Starling.Css.Media;
using Starling.Dom;

namespace Starling.Engine;

/// <summary>
/// HTML <c>srcset</c> + <c>sizes</c> parser and source selector.
/// Implements the subset of <see href="https://html.spec.whatwg.org/multipage/images.html#image-candidate-string">
/// "Parse a srcset attribute"</see> and "Parse a sizes attribute" that the
/// engine needs to pick a candidate URL and its pixel density.
/// </summary>
/// <remarks>
/// <para>Supported:
/// <list type="bullet">
///   <item><c>srcset</c> candidates with bare URLs and <c>Nw</c> widths with optional <c>Nh</c> heights.</item>
///   <item><c>x</c> pixel-density descriptors.</item>
///   <item>The <c>src</c> attribute as a <c>1x</c> candidate when no candidate is <c>1x</c> or uses a width descriptor.</item>
///   <item><c>sizes</c> as media conditions and CSS lengths or math expressions.</item>
/// </list>
/// </para>
/// <para>A <c>w</c> candidate's density is its width over the source size. The selector
/// picks the lowest density at or above the device scale, or the highest density when none
/// reaches it. The image's density-corrected natural size is its bitmap size divided by the
/// selected density, so a 200×200 bitmap chosen as <c>2x</c> lays out at 100×100 CSS px.
/// A missing or unusable <c>sizes</c> attribute defaults to 100vw.</para>
/// </remarks>
internal static class Srcset
{
    internal readonly record struct Candidate(string Url, double Width, double Density, double Height = 0);

    /// <summary>
    /// Pick an image source for the element and return its URL and pixel density.
    /// <paramref name="fallbackSrc"/> is the verbatim <c>src</c> attribute, returned at density 1
    /// when no usable srcset is present. <paramref name="deviceScale"/> is device pixels per CSS pixel.
    /// </summary>
    public static (string Url, double Density) Select(
        string? srcset, string? sizes, string? fallbackSrc,
        double viewportWidthCssPx, double fontSizeCssPx, double deviceScale, MediaContext? media = null,
        ImageSourceSize? autoSize = null, Element? dimensions = null)
    {
        var candidates = Parse(srcset);
        if (candidates.Count == 0)
        {
            return (fallbackSrc ?? string.Empty, 1);
        }

        if (!string.IsNullOrEmpty(fallbackSrc) && !candidates.Exists(static c => c.Width > 0 || c.Density == 1))
        {
            candidates.Add(new Candidate(fallbackSrc, 0, 1));
        }

        var sourceSize = candidates.Exists(static candidate => candidate.Width > 0)
            ? SourceSize(sizes, viewportWidthCssPx, fontSizeCssPx, media, autoSize) : default;
        var ratio = sourceSize.Fit == ImageSourceFit.Width || dimensions is null ? 0 : AttributeRatio(dimensions);
        if (PickCandidate(candidates, sourceSize, ratio, deviceScale) is not { } picked)
        {
            return (fallbackSrc ?? string.Empty, 1);
        }

        return (picked.Candidate.Url, picked.Density);
    }

    /// <summary>The most candidates one srcset yields. Later ones are ignored.</summary>
    public const int MaxCandidates = 1000;

    /// <summary>
    /// Parses a srcset attribute as the WHATWG HTML Standard's "parse a srcset attribute" does.
    /// <see cref="Candidate.Width"/> is 0 without a width descriptor, and
    /// <see cref="Candidate.Density"/> is 1 without a density descriptor.
    /// A candidate with a descriptor the standard rejects is dropped.
    /// </summary>
    public static List<Candidate> Parse(string? srcset)
    {
        var list = new List<Candidate>();
        if (string.IsNullOrEmpty(srcset))
        {
            return list;
        }

        var input = srcset.AsSpan();
        var position = 0;
        Span<Range> descriptors = stackalloc Range[4];
        // A hostile srcset cannot make selection hold or scan an unbounded list.
        while (list.Count < MaxCandidates)
        {
            while (position < input.Length && (IsAsciiWhitespace(input[position]) || input[position] == ','))
            {
                position++;
            }

            if (position == input.Length)
            {
                break;
            }

            var urlStart = position;
            while (position < input.Length && !IsAsciiWhitespace(input[position]))
            {
                position++;
            }

            var url = input[urlStart..position];
            var count = 0;
            var valid = true;
            if (url[^1] == ',')
            {
                // A URL that ends in a comma has no descriptors.
                url = url.TrimEnd(',');
            }
            else
            {
                valid = ReadDescriptors(input, ref position, descriptors, out count);
            }

            if (valid && url.Length > 0
                && TryReadCandidate(input, descriptors[..count], out var width, out var density, out var height))
            {
                list.Add(new Candidate(url.ToString(), width, density, height));
            }
        }

        return list;
    }

    /// <summary>
    /// Reads the descriptors of one candidate, up to the comma that ends it. A comma inside
    /// parentheses does not end it. False when there are more descriptors than a valid candidate has.
    /// </summary>
    private static bool ReadDescriptors(ReadOnlySpan<char> input, ref int position, Span<Range> descriptors, out int count)
    {
        count = 0;
        var valid = true;
        var start = -1;
        var inParens = false;
        for (; ; position++)
        {
            var end = position == input.Length;
            var c = end ? '\0' : input[position];
            var closes = end || (!inParens && (IsAsciiWhitespace(c) || c == ','));
            if (closes && start >= 0)
            {
                if (count < descriptors.Length)
                {
                    descriptors[count++] = start..position;
                }
                else
                {
                    valid = false;
                }

                start = -1;
            }

            if (end)
            {
                return valid;
            }

            if (!inParens && c == ',')
            {
                position++;
                return valid;
            }

            if (!closes && start < 0)
            {
                start = position;
            }

            if (c == '(' && !inParens)
            {
                inParens = true;
            }
            else if (c == ')' && inParens)
            {
                inParens = false;
            }
        }
    }

    private static bool TryReadCandidate(
        ReadOnlySpan<char> input, ReadOnlySpan<Range> descriptors, out double width, out double density, out double height)
    {
        width = 0;
        height = 0;
        density = 1;
        var hasWidth = false;
        var hasDensity = false;
        var hasHeight = false;
        foreach (var range in descriptors)
        {
            var descriptor = input[range];
            var number = descriptor[..^1];
            switch (descriptor[^1])
            {
                case 'w' when !hasWidth && !hasDensity && TryParsePositiveInteger(number, out var w):
                    width = w;
                    hasWidth = true;
                    break;
                case 'x' when !hasWidth && !hasDensity && !hasHeight
                    && Starling.Dom.HtmlInputTypes.TryValidFloat(number, out var x) && x >= 0:
                    density = x == 0 ? 0 : x;
                    hasDensity = true;
                    break;
                case 'h' when !hasHeight && !hasDensity && TryParsePositiveInteger(number, out var h):
                    height = h;
                    hasHeight = true;
                    break;
                default:
                    return false;
            }
        }

        return !hasHeight || hasWidth;
    }

    private static bool TryParsePositiveInteger(ReadOnlySpan<char> text, out int value)
        => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;

    private static bool IsAsciiWhitespace(char c) => c is ' ' or '\t' or '\n' or '\f' or '\r';

    /// <summary>Evaluate a source size in CSS pixels. A missing or unmatched
    /// clause defaults to 100vw.</summary>
    public static double ParseSourceSize(string? sizes, double viewportWidthCssPx, double fontSizeCssPx,
        MediaContext? media = null, double? autoSize = null)
        => SourceSize(sizes, viewportWidthCssPx, fontSizeCssPx, media,
            autoSize is { } width ? new ImageSourceSize(width) : null).Width;

    internal static double AttributeRatio(Element element) =>
        ReflectedAttributes.ParseInteger(element.GetAttribute("width")) is > 0 and var width
        && ReflectedAttributes.ParseInteger(element.GetAttribute("height")) is > 0 and var height
        && double.IsFinite(width / height) ? width / height : 0;

    private static ImageSourceSize SourceSize(string? sizes, double viewportWidthCssPx, double fontSizeCssPx,
        MediaContext? media, ImageSourceSize? autoSize)
    {
        if (string.IsNullOrEmpty(sizes))
        {
            return new ImageSourceSize(viewportWidthCssPx);
        }

        var environment = media ?? MediaContext.Default;
        if (environment.ViewportWidthPx != viewportWidthCssPx)
        {
            environment = environment with { ViewportWidthPx = viewportWidthCssPx };
        }
        return CssSourceSize.Parse(sizes, environment, fontSizeCssPx, autoSize);
    }

    private static (Candidate Candidate, double Density)? PickCandidate(
        List<Candidate> candidates, ImageSourceSize sourceSize, double ratio, double deviceScale)
    {
        // The HTML standard leaves the choice to the user agent. Chromium and Firefox take the
        // fewest pixels that still cover the device scale.
#if STARLING_BLOOD_ENGINE
        var count = 5 + candidates.Count * 3;
        Span<double> values = candidates.Count <= 16 ? stackalloc double[count] : new double[count];
        values[0] = sourceSize.Width;
        values[1] = sourceSize.Height;
        values[2] = (int)sourceSize.Fit;
        values[3] = ratio;
        values[4] = deviceScale;
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            var offset = 5 + i * 3;
            values[offset] = candidate.Width;
            values[offset + 1] = candidate.Height;
            values[offset + 2] = candidate.Density;
        }
        if (Starling.Codecs.BloodNative.ImageSourceSet(values) is > 0 and var selected)
        {
            return (candidates[selected - 1], values[0]);
        }
#endif
        (Candidate Candidate, double Density)? lowestCovering = null;
        (Candidate Candidate, double Density)? densest = null;
        foreach (var c in candidates)
        {
            var density = Density(c, sourceSize, ratio);
            if (density >= deviceScale && (lowestCovering is null || density < lowestCovering.Value.Density))
            {
                lowestCovering = (c, density);
            }

            if (densest is null || density > densest.Value.Density)
            {
                densest = (c, density);
            }
        }

        return lowestCovering ?? densest;
    }

    private static double Density(Candidate candidate, ImageSourceSize sourceSize, double ratio)
    {
        if (candidate.Width == 0)
        {
            return candidate.Density;
        }
        var width = sourceSize.Width;
        if (sourceSize.Fit != ImageSourceFit.Width)
        {
            var aspect = candidate.Height > 0 ? candidate.Width / candidate.Height : ratio;
            if (aspect > 0)
            {
                var fromHeight = sourceSize.Height * aspect;
                width = sourceSize.Fit == ImageSourceFit.Contain ? Math.Min(width, fromHeight) : Math.Max(width, fromHeight);
            }
        }
        return width == 0 ? double.PositiveInfinity : candidate.Width / width;
    }
}
