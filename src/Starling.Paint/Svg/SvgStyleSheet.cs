using System.Text.RegularExpressions;

namespace Starling.Paint.Svg;

/// <summary>
/// Applies simple type, class and ID selectors in an SVG image's style sheets.
/// </summary>
internal sealed partial class SvgStyleSheet
{
    private readonly record struct Declaration(string Property, string Value, int Order);

    private readonly Dictionary<string, List<Declaration>> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Declaration>> _byClass = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Declaration>> _byElement = new(StringComparer.OrdinalIgnoreCase);
    private int _nextOrder;

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex CommentRegex();

    /// <summary>Parse and accumulate the rules in one <c>&lt;style&gt;</c> body.</summary>
    public void AddCss(string? css)
    {
        if (string.IsNullOrWhiteSpace(css))
        {
            return;
        }

        css = CommentRegex().Replace(css, " ");

        int i = 0;
        while (i < css.Length)
        {
            int brace = css.IndexOf('{', i);
            if (brace < 0)
            {
                break;
            }

            int end = css.IndexOf('}', brace + 1);
            if (end < 0)
            {
                break;
            }

            var selectors = css[i..brace];
            var body = css[(brace + 1)..end];
            var decls = ParseDecls(body);

            foreach (var sel in selectors.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var token = LastSimpleToken(sel);
                if (token.StartsWith('#') && token == sel)
                {
                    Append(_byId, token[1..], decls);
                }
                else if (token.StartsWith('.'))
                {
                    Append(_byClass, token[1..], decls);
                }
                else if (token.Length > 0 && (char.IsLetter(token[0])))
                {
                    Append(_byElement, token, decls);
                }
            }

            i = end + 1;
        }
    }

    public void Apply(SvgStyleDelta style, string elementName, string? classAttr, string? id)
    {
        if (_byElement.TryGetValue(elementName, out var elemDecls))
        {
            foreach (var declaration in elemDecls)
            {
                style.Declare(declaration.Property, declaration.Value);
            }
        }

        if (_byClass.Count > 0 && !string.IsNullOrWhiteSpace(classAttr))
        {
            ApplyClasses(style, classAttr);
        }

        if (id is not null && _byId.TryGetValue(id, out var declarations))
        {
            foreach (var declaration in declarations)
            {
                style.Declare(declaration.Property, declaration.Value);
            }
        }
    }

    private void ApplyClasses(SvgStyleDelta style, string classAttr)
    {
        // Equal specificity follows stylesheet order, not the order of class tokens.
        if (!_byClass.TryGetValue(classAttr, out var matches))
        {
            if (classAttr.AsSpan().IndexOfAny(" \t\r\n") < 0)
            {
                return;
            }

            matches = [];
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cls in classAttr.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (seen.Add(cls) && _byClass.TryGetValue(cls, out var clsDecls))
                {
                    matches.AddRange(clsDecls);
                }
            }

            matches.Sort(static (a, b) => a.Order.CompareTo(b.Order));
        }

        foreach (var declaration in matches)
        {
            style.Declare(declaration.Property, declaration.Value);
        }
    }

    public bool IsEmpty => _byId.Count == 0 && _byClass.Count == 0 && _byElement.Count == 0;

    private static string LastSimpleToken(string selector)
    {
        var parts = selector.Split([' ', '\t', '\r', '\n', '>'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? selector.Trim() : parts[^1];
    }

    private List<Declaration> ParseDecls(string body)
    {
        var list = new List<Declaration>();
        foreach (var decl in body.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int colon = decl.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            list.Add(new Declaration(decl[..colon].Trim(), decl[(colon + 1)..].Trim(), _nextOrder++));
        }
        return list;
    }

    private static void Append(
        Dictionary<string, List<Declaration>> map, string key, List<Declaration> decls)
    {
        if (!map.TryGetValue(key, out var list))
        {
            map[key] = list = [];
        }

        list.AddRange(decls);
    }
}
