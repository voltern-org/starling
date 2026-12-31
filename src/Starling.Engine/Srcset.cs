using System.Globalization;

namespace Starling.Engine;

/// <summary>
/// Minimal HTML <c>srcset</c> + <c>sizes</c> parser and source selector.
/// Implements the subset of <see href="https://html.spec.whatwg.org/multipage/images.html#image-candidate-string">
/// "Parse a srcset attribute"</see> and "Parse a sizes attribute" that the
/// engine needs to pick a candidate URL and its pixel density.
/// </summary>
/// <remarks>
/// <para>Supported:
/// <list type="bullet">
///   <item><c>srcset</c> candidates with bare URLs and <c>Nw</c> width descriptors.</item>
///   <item><c>x</c> pixel-density descriptors.</item>
///   <item>The <c>src</c> attribute as a <c>1x</c> candidate when no candidate is <c>1x</c> or uses a width descriptor.</item>
///   <item><c>sizes</c> as a comma-separated list of <c>(media-query) length</c>
///     pairs plus an optional bare default length. Only
///     <c>(min-width: Nx)</c> and <c>(max-width: Nx)</c> media queries are
///     evaluated against the viewport width; unknown queries are skipped.</item>
///   <item>Length units: px, em, rem, vw (relative to viewport width), pt.</item>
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
    internal readonly record struct Candidate(string Url, double Width, double Density);

    /// <summary>
    /// Pick an image source for the element and return its URL and pixel density.
    /// <paramref name="fallbackSrc"/> is the verbatim <c>src</c> attribute, returned at density 1
    /// when no usable srcset is present. <paramref name="deviceScale"/> is device pixels per CSS pixel.
    /// </summary>
    public static (string Url, double Density) Select(
        string? srcset, string? sizes, string? fallbackSrc,
        double viewportWidthCssPx, double fontSizeCssPx, double deviceScale)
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

        var sourceSize = ParseSourceSize(sizes, viewportWidthCssPx, fontSizeCssPx);
        if (PickCandidate(candidates, sourceSize, deviceScale) is not { } picked)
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
        if (string.IsNullOrWhiteSpace(srcset))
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

            if (valid && url.Length > 0 && TryReadCandidate(input, descriptors[..count], out var width, out var density))
            {
                list.Add(new Candidate(url.ToString(), width, density));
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
        ReadOnlySpan<char> input, ReadOnlySpan<Range> descriptors, out double width, out double density)
    {
        width = 0;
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
                    && double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                    && double.IsFinite(x) && x >= 0:
                    density = x;
                    hasDensity = true;
                    break;
                // The standard reads a height descriptor for future use and gives it no effect.
                case 'h' when !hasHeight && !hasDensity && TryParsePositiveInteger(number, out _):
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

    /// <summary>
    /// Evaluate <paramref name="sizes"/> against the viewport, returning the
    /// resulting source-size length in CSS pixels. A missing matching
    /// clause or bare length defaults to 100vw.
    /// </summary>
    public static double ParseSourceSize(string? sizes, double viewportWidthCssPx, double fontSizeCssPx)
    {
        if (string.IsNullOrWhiteSpace(sizes))
        {
            return viewportWidthCssPx;
        }

        foreach (var raw in sizes.Split(','))
        {
            var clause = raw.Trim();
            if (clause.Length == 0)
            {
                continue;
            }

            // Either "<media-query> <length>" or bare "<length>".
            string lengthPart;
            if (clause[0] == '(')
            {
                var close = clause.IndexOf(')');
                if (close < 0)
                {
                    continue;
                }

                var query = clause[1..close].Trim();
                lengthPart = clause[(close + 1)..].Trim();
                if (!EvaluateMediaQuery(query, viewportWidthCssPx, fontSizeCssPx))
                {
                    continue;
                }
            }
            else
            {
                lengthPart = clause;
            }
            if (ResolveLengthCssPx(lengthPart, viewportWidthCssPx, fontSizeCssPx) is >= 0 and var px)
            {
                return px;
            }
        }
        return viewportWidthCssPx;
    }

    private static bool EvaluateMediaQuery(string query, double viewportWidth, double fontSize)
    {
        var colon = query.IndexOf(':');
        if (colon < 0)
        {
            return false;
        }

        var feature = query[..colon].Trim().ToLowerInvariant();
        var value = query[(colon + 1)..].Trim();
        if (ResolveLengthCssPx(value, viewportWidth, fontSize) is not { } px)
        {
            return false;
        }

        return feature switch
        {
            "min-width" => viewportWidth >= px,
            "max-width" => viewportWidth <= px,
            _ => false,
        };
    }

    private static double? ResolveLengthCssPx(string raw, double viewportWidth, double fontSize)
    {
        raw = raw.Trim();
        if (raw.Length == 0)
        {
            return null;
        }

        string num; string unit;
        var unitStart = raw.Length;
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (!(char.IsDigit(c) || c == '.' || c == '-' || c == '+'))
            {
                unitStart = i;
                break;
            }
        }
        num = raw[..unitStart];
        unit = raw[unitStart..].Trim().ToLowerInvariant();

        if (!double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
        {
            return null;
        }

        return unit switch
        {
            "" when n == 0 => 0,
            "px" => n,
            "em" or "rem" => n * fontSize,
            "vw" => n * viewportWidth / 100.0,
            "pt" => n * 96.0 / 72.0,
            _ => null,
        };
    }

    private static (Candidate Candidate, double Density)? PickCandidate(
        List<Candidate> candidates, double sourceSize, double deviceScale)
    {
        // The HTML standard leaves the choice to the user agent. Chromium and Firefox take the
        // fewest pixels that still cover the device scale.
        // A zero source size makes width descriptors infinite. Rank them
        // above finite densities in Blood and retain infinity for layout.
        static double Density(Candidate candidate, double size) =>
            candidate.Width == 0 ? candidate.Density : size == 0 ? double.PositiveInfinity : candidate.Width / size;
#if STARLING_BLOOD_ENGINE
        Span<double> densities = candidates.Count <= 32 ? stackalloc double[candidates.Count] : new double[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
        {
            densities[i] = Math.Min(double.MaxValue, Density(candidates[i], sourceSize));
        }
        if (Starling.Codecs.BloodNative.CssImageDensity(densities, deviceScale) is > 0 and var selected)
        {
            var candidate = candidates[selected - 1];
            return (candidate, Density(candidate, sourceSize));
        }
#endif
        (Candidate Candidate, double Density)? lowestCovering = null;
        (Candidate Candidate, double Density)? densest = null;
        foreach (var c in candidates)
        {
            var density = Density(c, sourceSize);
            if (density <= 0)
            {
                continue;
            }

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
}
