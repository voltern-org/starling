// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Tokenizer;

namespace Starling.Css.Values;

/// <summary>
/// CSS Overflow 4 §5.1 <c>line-clamp</c>: the shorthand of <c>max-lines</c>,
/// <c>block-ellipsis</c> and <c>continue</c>, and the §5.1.1
/// <c>-webkit-line-clamp</c> legacy shorthand. A keyword <c>none</c> is stored
/// as <see cref="CssKeyword"/>; every clamping value uses this record.
/// </summary>
public sealed record CssLineClamp : CssValue
{
    /// <summary>The integer <c>max-lines</c> component, or null when absent.</summary>
    public int? Lines { get; init; }

    /// <summary>True when the <c>max-lines</c> computed value includes <c>auto</c>.</summary>
    public bool Auto { get; init; }

    /// <summary>A custom block-ellipsis string, or null for the ellipsis keyword.</summary>
    public string? Text { get; init; }

    /// <summary>True for <c>block-ellipsis: no-ellipsis</c>.</summary>
    public bool NoEllipsis { get; init; }

    /// <summary>True for the <c>-webkit-legacy</c> continue value.</summary>
    public bool WebkitLegacy { get; init; }

    /// <summary>True when a block overflow ellipsis is rendered on the clamped line.</summary>
    public bool RendersEllipsis => !NoEllipsis && Text is not { Length: 0 };

    /// <summary>The text painted as the block overflow ellipsis.</summary>
    public string EllipsisText => Text is { Length: > 0 } text ? text : "\u2026";

    /// <summary>Parses the tokens of a <c>line-clamp</c> or
    /// <c>-webkit-line-clamp</c> declaration. <paramref name="webkitOnly"/>
    /// selects the legacy property's restricted <c>none | &lt;integer&gt;</c>
    /// grammar.</summary>
    public static bool TryParse(IReadOnlyList<CssComponentValue> input, bool webkitOnly, out CssValue result)
    {
        result = null!;
        var wide = PropertyRegistry.CssWideKeyword(input);
        if (wide is not null)
        {
            result = new CssKeyword(wide);
            return true;
        }

        int? lines = null;
        var auto = false;
        var noEllipsis = false;
        string? text = null;
        var hasBlockEllipsis = false;
        var legacy = false;
        var none = false;
        var componentCount = 0;
        foreach (var component in input)
        {
            if (component is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }

            componentCount++;
            if (component is not CssTokenValue { Token: var token })
            {
                return false;
            }

            switch (token.Type)
            {
                case CssTokenType.Ident:
                    var ident = token.Value.ToLowerInvariant();
                    if (ident == "none")
                    {
                        if (none)
                        {
                            return false;
                        }

                        none = true;
                        break;
                    }

                    if (webkitOnly)
                    {
                        return false;
                    }

                    if (ident == "auto")
                    {
                        if (auto)
                        {
                            return false;
                        }

                        auto = true;
                    }
                    else if (ident == "-webkit-legacy")
                    {
                        if (legacy)
                        {
                            return false;
                        }

                        legacy = true;
                    }
                    else if (ident is "ellipsis" or "no-ellipsis")
                    {
                        if (hasBlockEllipsis)
                        {
                            return false;
                        }

                        hasBlockEllipsis = true;
                        noEllipsis = ident == "no-ellipsis";
                    }
                    else
                    {
                        return false;
                    }

                    break;

                case CssTokenType.Number when token.IsInteger && token.Number >= 1 && token.Number <= int.MaxValue:
                    if (lines is not null)
                    {
                        return false;
                    }

                    lines = (int)token.Number;
                    break;

                case CssTokenType.String when !webkitOnly:
                    if (hasBlockEllipsis)
                    {
                        return false;
                    }

                    hasBlockEllipsis = true;
                    text = token.Value;
                    break;

                default:
                    return false;
            }
        }

        if (componentCount == 0)
        {
            return false;
        }

        if (none)
        {
            if (componentCount != 1)
            {
                return false;
            }

            result = new CssKeyword("none");
            return true;
        }

        if (webkitOnly)
        {
            if (lines is null)
            {
                return false;
            }

            result = new CssLineClamp { Lines = lines, WebkitLegacy = true };
            return true;
        }

        // -webkit-legacy alone is not a value of the shorthand.
        if (lines is null && !auto && !hasBlockEllipsis)
        {
            return false;
        }

        // Omitting max-lines from the shorthand leaves its initial `auto`.
        result = new CssLineClamp
        {
            Lines = lines,
            Auto = auto || lines is null,
            Text = text,
            NoEllipsis = noEllipsis,
            WebkitLegacy = legacy,
        };
        return true;
    }

    /// <summary>Serializes the shorthand in canonical order. The computed
    /// value omits the <c>-webkit-legacy</c> keyword; the specified value
    /// keeps it.</summary>
    public string Serialize(bool includeLegacy)
    {
        var parts = new List<string>(4);
        if (Lines is { } lines)
        {
            parts.Add(lines.ToString(CultureInfo.InvariantCulture));
        }

        var hasCustomBlock = NoEllipsis || Text is not null;
        if (Auto && (Lines is not null || !(WebkitLegacy && hasCustomBlock)))
        {
            parts.Add("auto");
        }

        if (NoEllipsis)
        {
            parts.Add("no-ellipsis");
        }
        else if (Text is not null)
        {
            parts.Add(Quote(Text));
        }

        if (includeLegacy && WebkitLegacy)
        {
            parts.Add("-webkit-legacy");
        }

        if (parts.Count == 0)
        {
            parts.Add("auto");
        }

        return string.Join(' ', parts);
    }

    private static string Quote(string text)
        => "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
}
