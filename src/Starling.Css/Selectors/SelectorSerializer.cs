using System.Buffers;
using System.Globalization;
using System.Text;

namespace Starling.Css.Selectors;

/// <summary>
/// Serializes parsed selectors for CSSStyleRule.selectorText (CSSOM §6.7.2).
/// </summary>
public static class SelectorSerializer
{
    private const string Controls = "\0\u0001\u0002\u0003\u0004\u0005\u0006\u0007\b\t\n\v\f\r\u000e\u000f"
        + "\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001a\u001b\u001c\u001d\u001e\u001f\u007f";

    private static readonly SearchValues<char> StringEscapes = SearchValues.Create(Controls + "\"\\");
    private static readonly SearchValues<char> IdentEscapes = SearchValues.Create(Controls + " !\"#$%&'()*+,./:;<=>?@[\\]^`{|}~");

    public static string Serialize(SelectorList list)
    {
        ArgumentNullException.ThrowIfNull(list);
        var sb = new StringBuilder();
        Append(sb, list);
        return sb.ToString();
    }

    public static string Serialize(ComplexSelector complex)
    {
        ArgumentNullException.ThrowIfNull(complex);
        var sb = new StringBuilder();
        Append(sb, complex);
        return sb.ToString();
    }

    public static string Serialize(CompoundSelector compound)
    {
        ArgumentNullException.ThrowIfNull(compound);
        var sb = new StringBuilder();
        Append(sb, compound);
        return sb.ToString();
    }

    public static string Serialize(SimpleSelector simple)
    {
        ArgumentNullException.ThrowIfNull(simple);
        var sb = new StringBuilder();
        Append(sb, simple);
        return sb.ToString();
    }

    private static void Append(StringBuilder sb, SelectorList list)
    {
        var invalid = list.InvalidItems;
        var count = list.Selectors.Count + (invalid?.Count ?? 0);
        var skipped = 0;
        for (var i = 0; i < count; i++)
        {
            if (i != 0)
            {
                sb.Append(", ");
            }
            if (invalid is not null && skipped < invalid.Count && invalid[skipped].Index == i)
            {
                sb.Append(invalid[skipped++].Text);
            }
            else
            {
                Append(sb, list.Selectors[i - skipped]);
            }
        }
    }

    private static void Append(StringBuilder sb, ComplexSelector complex)
    {
        for (var i = 0; i < complex.Parts.Count; i++)
        {
            var part = complex.Parts[i];
            if (i > 0)
            {
                sb.Append(Combinator(part.CombinatorFromPrevious));
            }
            else if (part.CombinatorFromPrevious is not (SelectorCombinator.None or SelectorCombinator.Descendant))
            {
                // A leading explicit combinator, as in :has(> a).
                sb.Append(Combinator(part.CombinatorFromPrevious).AsSpan().TrimStart());
            }

            Append(sb, part.Compound);
        }
    }

    private static void Append(StringBuilder sb, CompoundSelector compound)
    {
        var selectors = compound.SimpleSelectors;
        for (var i = 0; i < selectors.Count; i++)
        {
            var simple = selectors[i];
            // A bare universal is omitted only when another selector is present.
            if (selectors.Count > 1 && simple is UniversalSelector { SerializedPrefix: null, KeepStar: false })
            {
                continue;
            }

            Append(sb, simple);
        }
    }

    private static void Append(StringBuilder sb, SimpleSelector simple)
    {
        switch (simple)
        {
            case NestingSelector:
                sb.Append('&');
                break;
            case TypeSelector type:
                AppendNamespace(sb, type.SerializedPrefix);
                AppendIdent(sb, type.LocalName);
                break;
            case UniversalSelector universal:
                AppendNamespace(sb, universal.SerializedPrefix);
                sb.Append('*');
                break;
            case IdSelector id:
                AppendIdent(sb.Append('#'), id.Id);
                break;
            case ClassSelector cls:
                AppendIdent(sb.Append('.'), cls.ClassName);
                break;
            case ClassPrefixSelector prefix:
                AppendIdent(sb.Append('.'), prefix.Prefix);
                sb.Append('*');
                break;
            case AttributeSelector attribute:
                AppendAttribute(sb, attribute);
                break;
            case PseudoClassSelector pseudo:
                AppendPseudoClass(sb, pseudo);
                break;
            case PartSelector part:
                sb.Append("::part(");
                for (var i = 0; i < part.Names.Count; i++)
                {
                    if (i != 0)
                    {
                        sb.Append(' ');
                    }
                    AppendIdent(sb, part.Names[i]);
                }
                sb.Append(')');
                break;
            case SlottedSelector slotted:
                Append(sb.Append("::slotted("), slotted.Argument);
                sb.Append(')');
                break;
            case NamedPseudoElementSelector named:
                sb.Append("::").Append(named.Name).Append('(');
                if (named.Argument is { } argument)
                {
                    AppendIdent(sb, argument);
                }
                else if (!named.ImplicitWildcard)
                {
                    sb.Append('*');
                }
                foreach (var cls in named.Classes)
                {
                    AppendIdent(sb.Append('.'), cls);
                }
                sb.Append(')');
                break;
            case ScrollButtonSelector button:
                sb.Append("::scroll-button(").Append(button.Direction).Append(')');
                break;
            case PseudoElementSelector element:
                AppendIdent(sb.Append("::"), element.Name);
                break;
        }
    }

    private static void AppendNamespace(StringBuilder sb, string? ns)
    {
        if (ns is not null)
        {
            if (ns == "*")
            {
                sb.Append('*');
            }
            else
            {
                AppendIdent(sb, ns);
            }
            sb.Append('|');
        }
    }

    private static void AppendAttribute(StringBuilder sb, AttributeSelector attribute)
    {
        sb.Append('[');
        if (attribute.Prefix is "*")
        {
            sb.Append("*|");
        }
        else if (attribute.Prefix is { Length: > 0 } prefix && attribute.NamespaceUri is { Length: > 0 })
        {
            // CSSOM §6.6.2: a prefix that maps to no namespace is not written.
            AppendIdent(sb, prefix);
            sb.Append('|');
        }
        AppendIdent(sb, attribute.Name);
        if (attribute.Operator != AttributeOperator.Exists)
        {
            sb.Append(attribute.Operator switch
            {
                AttributeOperator.Includes => "~=",
                AttributeOperator.DashMatch => "|=",
                AttributeOperator.Prefix => "^=",
                AttributeOperator.Suffix => "$=",
                AttributeOperator.Substring => "*=",
                _ => "=",
            });
            AppendString(sb, attribute.Value ?? string.Empty);
            sb.Append(attribute.Case switch
            {
                AttributeValueCase.Insensitive => " i",
                AttributeValueCase.Sensitive => " s",
                _ => string.Empty,
            });
        }
        sb.Append(']');
    }

    private static void AppendPseudoClass(StringBuilder sb, PseudoClassSelector pseudo)
    {
        AppendIdent(sb.Append(':'), pseudo.Name);
        if (pseudo.Argument is not (NthArgument or NthPattern or SelectorList or HeadingArgument or string or List<LanguageRange>))
        {
            return;
        }

        sb.Append('(');
        switch (pseudo.Argument)
        {
            case NthArgument nth:
                AppendAnb(sb, nth.Pattern);
                if (nth.OfSelector is { Selectors.Count: > 0 } of)
                {
                    Append(sb.Append(" of "), of);
                }
                break;
            case NthPattern pattern:
                AppendAnb(sb, pattern);
                break;
            case SelectorList selectors:
                Append(sb, selectors);
                break;
            case HeadingArgument headings:
                for (var i = 0; i < headings.Levels.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(", ");
                    }
                    sb.Append(CultureInfo.InvariantCulture, $"{headings.Levels[i]}");
                }
                break;
            case List<LanguageRange> ranges:
                for (var i = 0; i < ranges.Count; i++)
                {
                    if (i != 0)
                    {
                        sb.Append(", ");
                    }
                    if (ranges[i].Quoted)
                    {
                        AppendString(sb, ranges[i].Value);
                    }
                    else
                    {
                        AppendIdent(sb, ranges[i].Value);
                    }
                }
                break;
            case string ident when pseudo.Name == "lang":
                AppendIdent(sb, ident);
                break;
            case string argument:
                sb.Append(argument);
                break;
        }

        sb.Append(')');
    }

    /// <summary>Serialize an &lt;an+b&gt; value (CSS Syntax 3 §9.2).</summary>
    public static string SerializeAnb(NthPattern p)
    {
        ArgumentNullException.ThrowIfNull(p);
        if (p.A == 0)
        {
            return p.B.ToString(CultureInfo.InvariantCulture);
        }

        var sb = new StringBuilder();
        AppendAnb(sb, p);
        return sb.ToString();
    }

    private static void AppendAnb(StringBuilder sb, NthPattern p)
    {
        if (p.A == 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{p.B}");
            return;
        }

        if (p.A == -1)
        {
            sb.Append('-');
        }
        else if (p.A != 1)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{p.A}");
        }
        sb.Append('n');

        if (p.B > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $"+{p.B}");
        }
        else if (p.B < 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{p.B}");
        }
    }

    private static string Combinator(SelectorCombinator c) => c switch
    {
        SelectorCombinator.Child => " > ",
        SelectorCombinator.NextSibling => " + ",
        SelectorCombinator.SubsequentSibling => " ~ ",
        SelectorCombinator.Column => " || ",
        _ => " ",
    };

    /// <summary>Serialize an identifier (CSSOM §6.7.1).</summary>
    public static string SerializeIdent(string ident)
    {
        if (string.IsNullOrEmpty(ident))
        {
            return string.Empty;
        }
        if (!LeadingEscape(ident) && !ident.AsSpan().ContainsAny(IdentEscapes))
        {
            return ident;
        }

#if STARLING_BLOOD_ENGINE
        // At most four UTF-16 units per character (backslash, two hex
        // digits and a space). Keep long names on the growing buffer.
        if (ident.Length <= 128)
        {
            Span<char> escaped = stackalloc char[4 * ident.Length];
            if (Starling.Codecs.BloodNative.SerializeIdent(ident, escaped) is { } length)
            {
                return new string(escaped[..length]);
            }
        }
#endif
        var sb = new StringBuilder(ident.Length + 2);
        AppendIdent(sb, ident);
        return sb.ToString();
    }

    private static bool LeadingEscape(string ident) =>
        char.IsAsciiDigit(ident[0]) || (ident[0] == '-' && (ident.Length == 1 || char.IsAsciiDigit(ident[1])));

    private static void AppendIdent(StringBuilder sb, string ident)
    {
        if (string.IsNullOrEmpty(ident))
        {
            return;
        }

        var text = ident.AsSpan();
        if (LeadingEscape(ident))
        {
            if (ident == "-")
            {
                sb.Append("\\-");
                return;
            }
            if (ident[0] == '-')
            {
                sb.Append('-');
                text = text[1..];
            }
            AppendCodePointEscape(sb, text[0]);
            text = text[1..];
        }

        AppendEscaped(sb, text, IdentEscapes);
    }

    /// <summary>Serialize a string (CSSOM §6.7.1).</summary>
    public static string SerializeString(string value)
    {
        int first = value.AsSpan().IndexOfAny(StringEscapes);
        if (first < 0)
        {
            return string.Concat("\"", value, "\"");
        }

        int length = checked(value.Length + 2);
        foreach (var c in value.AsSpan(first))
        {
            length = checked(length + (c switch
            {
                '"' or '\\' => 1,
                >= '\u0001' and <= '\u000f' => 2,
                >= '\u0010' and <= '\u001f' or '\u007f' => 3,
                _ => 0,
            }));
        }

        return string.Create(length, value, static (destination, input) =>
        {
            destination[0] = '"';
            int pos = 1;
            foreach (var c in input)
            {
                if (c == '\0')
                {
                    destination[pos++] = '�';
                }
                else if (c <= '\u001f' || c == '\u007f')
                {
                    pos += WriteCodePointEscape(destination[pos..], c);
                }
                else
                {
                    if (c is '"' or '\\')
                    {
                        destination[pos++] = '\\';
                    }
                    destination[pos++] = c;
                }
            }
            destination[pos] = '"';
        });
    }

    internal static void AppendString(StringBuilder sb, string value)
    {
        sb.Append('"');
        AppendEscaped(sb, value, StringEscapes);
        sb.Append('"');
    }

    private static void AppendEscaped(StringBuilder sb, ReadOnlySpan<char> text, SearchValues<char> escapes)
    {
        int index;
        while ((index = text.IndexOfAny(escapes)) >= 0)
        {
            sb.Append(text[..index]);
            var c = text[index];
            if (c == '\0')
            {
                sb.Append('�');
            }
            else if (c <= '\u001f' || c == '\u007f')
            {
                AppendCodePointEscape(sb, c);
            }
            else
            {
                sb.Append('\\').Append(c);
            }

            text = text[(index + 1)..];
        }
        sb.Append(text);
    }

    private static void AppendCodePointEscape(StringBuilder sb, char c)
    {
        Span<char> escape = stackalloc char[4];
        int length = WriteCodePointEscape(escape, c);
        sb.Append(escape[..length]);
    }

    // All escaped code points here are ASCII controls or digits.
    private static int WriteCodePointEscape(Span<char> destination, char c)
    {
        const string Hex = "0123456789abcdef";
        destination[0] = '\\';
        int pos = 1;
        if (c >= 16)
        {
            destination[pos++] = Hex[c >> 4];
        }
        destination[pos++] = Hex[c & 15];
        destination[pos++] = ' ';
        return pos;
    }
}
