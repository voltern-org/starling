// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>HTML §4.3.11 computed heading levels and offsets.</summary>
internal static class HtmlHeading
{
    internal static int Rank(Element element)
        => element.Namespace == Element.HtmlNamespace && element.LocalName is ['h', >= '1' and <= '6']
            ? element.LocalName[1] - '0' : 0;

    /// <summary>Returns 1 through 9 for an HTML heading and 0 for other elements.</summary>
    internal static int Level(Element element)
    {
        var level = Rank(element);
        if (level == 0)
        {
            return 0;
        }

        // The offset follows DOM ancestors and shadow hosts, ignoring assigned slots.
        for (Element? ancestor = element; ancestor is not null;
            ancestor = ancestor.ParentNode is ShadowRoot shadow ? shadow.Host : ancestor.ParentNode as Element)
        {
            if (ancestor.Namespace != Element.HtmlNamespace)
            {
                continue;
            }
            if (ancestor.GetAttributeNS(null, "headingoffset") is { } text
                && SelectorInteger.ParseHtml(text) is > 0 and var offset)
            {
                if (offset >= 9 - level)
                {
                    return 9;
                }
                level += (int)offset;
            }
            if (ancestor.HasAttributeNS(null, "headingreset"))
            {
                break;
            }
        }
        return level;
    }
}
