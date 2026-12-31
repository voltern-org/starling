// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;
using Starling.Dom;

namespace Starling.Css.Selectors;

internal readonly record struct LanguageRange(string Value, bool Quoted)
{
    public static bool Matches(Element element, object? argument)
    {
        var tag = HtmlLanguage.Resolve(element).AsSpan();
        if (!tag.IsEmpty && !HasValidSubtags(tag))
        {
            return false;
        }

        if (argument is string range)
        {
            return Matches(tag, range);
        }

        if (argument is List<LanguageRange> ranges)
        {
            foreach (var language in ranges)
            {
                if (Matches(tag, language.Value))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool HasValidSubtags(ReadOnlySpan<char> tag)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.LanguageValid(tag) is { } valid)
        {
            return valid;
        }
#endif
        foreach (var part in tag.Split('-'))
        {
            var subtag = tag[part];
            if (subtag.Length is 0 or > 8)
            {
                return false;
            }
            foreach (var c in subtag)
            {
                if (!char.IsAsciiLetter(c) && (part.Start.Value == 0 || !char.IsAsciiDigit(c)))
                {
                    return false;
                }
            }
        }
        return true;
    }

    // Selectors 4 §8.2 uses RFC 4647 §3.3.2 extended filtering. After the
    // primary language, skipped subtags cannot cross a singleton such as x.
    private static bool Matches(ReadOnlySpan<char> tag, ReadOnlySpan<char> range)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.LanguageMatches(range, tag) is { } matches)
        {
            return matches;
        }
#endif
        if (tag.IsEmpty || range.IsEmpty)
        {
            return tag.IsEmpty && range.IsEmpty;
        }

        var subtags = tag.Split('-');
        foreach (var part in range.Split('-'))
        {
            var expected = range[part];
            var first = part.Start.Value == 0;
            var wildcard = expected.SequenceEqual("*");
            if (wildcard && !first)
            {
                continue;
            }

            while (true)
            {
                if (!subtags.MoveNext())
                {
                    return false;
                }

                var actual = tag[subtags.Current];
                if (wildcard || AsciiCase.EqualsIgnoreCase(actual, expected))
                {
                    break;
                }
                if (first || actual.Length == 1)
                {
                    return false;
                }
            }
        }
        return true;
    }
}
