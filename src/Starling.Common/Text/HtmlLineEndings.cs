// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Text;

internal enum HtmlLineEnding
{
    LineFeed,
    Submission,
    PlainText,
    Strip,
}

internal static class HtmlLineEndings
{
    internal delegate int Transform(ReadOnlySpan<char> input, int mode, Span<char> output);

    // Infra §4.6 treats CR and LF as newlines. String.ReplaceLineEndings
    // would also convert NEL and Unicode line and paragraph separators.
    internal static string Apply(string value, HtmlLineEnding mode, Transform? transform)
    {
        var changed = mode switch
        {
            HtmlLineEnding.LineFeed => value.Contains('\r', StringComparison.Ordinal),
            HtmlLineEnding.PlainText => value.AsSpan().IndexOfAny('\r', '\0') >= 0,
            _ => value.AsSpan().IndexOfAny('\r', '\n') >= 0,
        };
        if (!changed)
        {
            return value;
        }

        if (transform is not null && (mode != HtmlLineEnding.Submission || value.Length <= Array.MaxLength / 2))
        {
            var capacity = mode == HtmlLineEnding.Submission ? 2 * value.Length : value.Length;
            Span<char> output = capacity <= 256 ? stackalloc char[capacity] : new char[capacity];
            var count = transform(value, (int)mode, output);
            if (count > 0 && count - 1 <= output.Length)
            {
                var result = output[..(count - 1)];
                return result.SequenceEqual(value) ? value : result.ToString();
            }
        }

        if (mode == HtmlLineEnding.Strip)
        {
            return value.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
        }

        var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return mode switch
        {
            HtmlLineEnding.Submission => normalized.Replace("\n", "\r\n", StringComparison.Ordinal),
            HtmlLineEnding.PlainText => normalized.Replace('\0', '\uFFFD'),
            _ => normalized,
        };
    }
}
