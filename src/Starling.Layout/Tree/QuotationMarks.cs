// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Layout.Tree;

internal enum QuoteAction
{
    Open,
    Close,
    NoOpen,
    NoClose,
}

internal static class QuotationMarks
{
    public static QuoteAction? Action(string name) => name switch
    {
        "open-quote" => QuoteAction.Open,
        "close-quote" => QuoteAction.Close,
        "no-open-quote" => QuoteAction.NoOpen,
        "no-close-quote" => QuoteAction.NoClose,
        _ => null,
    };

    public static void Append(StringBuilder output, Element origin, CssValue quotes, QuoteAction action, ref int depth)
    {
        var strings = (quotes as CssValueList)?.Values;
        var pairs = quotes is CssKeyword { Name: "none" } ? 0 : strings?.Count / 2 ?? 2;
        var index = Advance(ref depth, action, pairs);
        if (index < 0)
        {
            return;
        }

        if (strings is not null)
        {
            if (strings[index] is CssString mark)
            {
                output.Append(mark.Value);
            }
            return;
        }

        var parent = FlatTree.InheritanceParent(origin) ?? origin;
        var language = HtmlLanguage.Resolve(parent);
        var offset = language.Length == 0 ? -1 : FindLanguage(language);
        output.Append(offset < 0 ? QuoteData.Default[index] : QuoteData.Rows[offset + index]);
    }

    private static int Advance(ref int depth, QuoteAction action, int pairs)
    {
#if STARLING_BLOOD_ENGINE
        if (Codecs.BloodNative.QuoteStep(depth, (int)action, pairs) is { } result)
        {
            depth = result.Depth;
            return result.Index;
        }
#endif
        var closing = action is QuoteAction.Close or QuoteAction.NoClose;
        if (closing && depth == 0)
        {
            return -1;
        }
        var level = closing ? depth - 1 : depth;
        depth = closing ? level : depth < int.MaxValue ? depth + 1 : depth;
        return pairs == 0 || action is QuoteAction.NoClose or QuoteAction.NoOpen
            ? -1 : 2 * Math.Min(level, pairs - 1) + (closing ? 1 : 0);
    }

    private static int FindLanguage(ReadOnlySpan<char> tag)
    {
        const int width = QuoteData.Width;
        const int key = width - 4;
        const string table = QuoteData.Rows;
#if STARLING_BLOOD_ENGINE
        if (Codecs.BloodNative.QuoteLanguage(tag, table, width) is { } result)
        {
            return result;
        }
#endif
        // Trim whole subtags from the end. The longest possible key bounds
        // this search even for a very long extension or private-use suffix.
        while (!tag.IsEmpty)
        {
            if (tag.Length <= key)
            {
                var low = 0;
                var high = table.Length / width;
                while (low < high)
                {
                    var mid = (low + high) / 2;
                    var row = table.AsSpan(mid * width, key).TrimEnd(' ');
                    var order = tag.CompareTo(row, StringComparison.OrdinalIgnoreCase);
                    if (order == 0)
                    {
                        return mid * width + key;
                    }
                    if (order < 0)
                    {
                        high = mid;
                    }
                    else
                    {
                        low = mid + 1;
                    }
                }
            }
            var separator = tag[..Math.Min(key + 1, tag.Length)].LastIndexOf('-');
            if (separator <= 0)
            {
                break;
            }
            tag = tag[..separator];
        }
        return -1;
    }
}
