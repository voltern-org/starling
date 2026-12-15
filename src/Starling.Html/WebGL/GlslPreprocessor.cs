// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;

namespace Starling.Html.WebGL;

internal enum GlslTokenKind
{
    End,
    Identifier,
    Int,
    Float,
    Punct,
}

internal readonly record struct GlslToken(GlslTokenKind Kind, string Text, int Line)
{
    public bool Is(string text) => Kind is GlslTokenKind.Punct or GlslTokenKind.Identifier && Text == text;

    public override string ToString() => Text;
}

/// <summary>A compile error with the line it was found on.</summary>
#pragma warning disable RCS1194 // Only the compiler throws it, always with a line.
internal sealed class GlslError(int line, string message) : Exception(message)
#pragma warning restore RCS1194
{
    public int Line { get; } = line;
}

/// <summary>
/// Splits GLSL ES 1.00 source into tokens and runs the preprocessor of
/// GLSL ES 1.00 §3.4: macros, conditional sections, <c>#version</c>,
/// <c>#extension</c>, <c>#error</c>, <c>#pragma</c> and <c>#line</c>.
/// </summary>
internal sealed class GlslPreprocessor
{
    private static readonly string[] Puncts =
    [
        "<<=", ">>=", "++", "--", "<<", ">>", "<=", ">=", "==", "!=", "&&", "||", "^^", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "##",
        "(", ")", "[", "]", "{", "}", ".", ",", ";", ":", "?", "+", "-", "*", "/", "%", "<", ">", "!", "~", "=", "&", "|", "^", "#",
    ];

    private readonly Dictionary<string, Macro> _macros = new(StringComparer.Ordinal);
    private readonly List<GlslToken> _output = [];
    private readonly Func<string, bool> _supportsExtension;

    private sealed record Macro(List<GlslToken> Body, List<string>? Parameters);

    private GlslPreprocessor(bool fragment, Func<string, bool> supportsExtension)
    {
        _supportsExtension = supportsExtension;
        Define("GL_ES", "1");
        Define("__VERSION__", "100");
        Define("__FILE__", "0");
        Define("__LINE__", "0");
        if (fragment)
        {
            Define("GL_FRAGMENT_PRECISION_HIGH", "1");
        }

        // Each GLSL extension defines a macro of its name when supported.
        foreach (var name in SupportedMacros)
        {
            if (supportsExtension(name))
            {
                Define(name, "1");
            }
        }
    }

    private static readonly string[] SupportedMacros = ["GL_OES_standard_derivatives", "GL_EXT_shader_texture_lod", "GL_EXT_frag_depth", "GL_EXT_draw_buffers"];

    /// <summary>Extensions the source enabled with <c>#extension</c>.</summary>
    public HashSet<string> EnabledExtensions { get; } = new(StringComparer.Ordinal);

    /// <summary>The preprocessed tokens, ending with an <see cref="GlslTokenKind.End"/> token.
    /// Throws <see cref="GlslError"/> for invalid source.</summary>
    public static (List<GlslToken> Tokens, HashSet<string> Extensions) Run(string source, bool fragment, Func<string, bool> supportsExtension)
    {
        var preprocessor = new GlslPreprocessor(fragment, supportsExtension);
        preprocessor.Process(StripComments(source));
        return (preprocessor._output, preprocessor.EnabledExtensions);
    }

    // GLSL ES 1.00 §3.3: each comment becomes a space; a block comment keeps
    // its line breaks so line numbers stay right.
    private static string StripComments(string source)
    {
        var builder = new StringBuilder(source.Length);
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                while (i < source.Length && source[i] != '\n')
                {
                    i++;
                }

                builder.Append(' ');
                if (i < source.Length)
                {
                    builder.Append('\n');
                }
            }
            else if (source[i] == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                var end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    throw new GlslError(LineAt(source, i), "unterminated comment");
                }

                builder.Append(' ');
                for (var j = i; j < end; j++)
                {
                    if (source[j] == '\n')
                    {
                        builder.Append('\n');
                    }
                }

                i = end + 1;
            }
            else
            {
                builder.Append(source[i]);
            }
        }

        return builder.ToString();
    }

    private static int LineAt(string source, int index) => source.AsSpan(0, index).Count('\n') + 1;

    private void Define(string name, string value) => _macros[name] = new Macro([new GlslToken(char.IsAsciiDigit(value[0]) ? GlslTokenKind.Int : GlslTokenKind.Identifier, value, 0)], null);

    private void Process(string source)
    {
        var lines = source.Split('\n');
        // Each conditional level: whether its section is active and whether a
        // branch was already taken, and whether #else was seen.
        var conditions = new Stack<(bool Active, bool Taken, bool SeenElse)>();
        var seenToken = false;
        for (var index = 0; index < lines.Length; index++)
        {
            var lineNumber = index + 1;
            var tokens = Tokenize(lines[index], lineNumber);
            var active = conditions.All(static c => c.Active);
            if (tokens.Count > 0 && tokens[0].Is("#"))
            {
                var directive = tokens.Count > 1 ? tokens[1].Text : "";
                var rest = tokens.Skip(2).ToList();
                switch (directive)
                {
                    case "ifdef" or "ifndef":
                        {
                            var defined = active && rest.Count > 0 && _macros.ContainsKey(rest[0].Text);
                            var taken = active && (directive == "ifdef" ? defined : rest.Count > 0 && !defined);
                            if (active && rest.Count == 0)
                            {
                                throw new GlslError(lineNumber, $"#{directive} needs a macro name");
                            }

                            conditions.Push((taken, taken, false));
                            continue;
                        }

                    case "if":
                        {
                            var taken = active && Evaluate(rest, lineNumber) != 0;
                            conditions.Push((taken, taken, false));
                            continue;
                        }

                    case "elif":
                        {
                            if (conditions.Count == 0 || conditions.Peek().SeenElse)
                            {
                                throw new GlslError(lineNumber, "#elif without #if");
                            }

                            var (_, taken, _) = conditions.Pop();
                            var outer = conditions.All(static c => c.Active);
                            var now = outer && !taken && Evaluate(rest, lineNumber) != 0;
                            conditions.Push((now, taken || now, false));
                            continue;
                        }

                    case "else":
                        {
                            if (conditions.Count == 0 || conditions.Peek().SeenElse)
                            {
                                throw new GlslError(lineNumber, "#else without #if");
                            }

                            var (_, taken, _) = conditions.Pop();
                            var outer = conditions.All(static c => c.Active);
                            conditions.Push((outer && !taken, true, true));
                            continue;
                        }

                    case "endif":
                        if (conditions.Count == 0)
                        {
                            throw new GlslError(lineNumber, "#endif without #if");
                        }

                        conditions.Pop();
                        continue;
                }

                if (!active)
                {
                    continue;
                }

                switch (directive)
                {
                    case "":
                        break;
                    case "define":
                        DefineMacro(rest, lineNumber);
                        break;
                    case "undef":
                        if (rest.Count == 0 || rest[0].Text.StartsWith("GL_", StringComparison.Ordinal) || rest[0].Text.StartsWith("__", StringComparison.Ordinal))
                        {
                            throw new GlslError(lineNumber, "invalid #undef");
                        }

                        _macros.Remove(rest[0].Text);
                        break;
                    case "version":
                        if (seenToken || rest.Count != 1 || rest[0].Text != "100")
                        {
                            throw new GlslError(lineNumber, seenToken ? "#version must come first" : "unsupported #version; only 100 is supported");
                        }

                        break;
                    case "extension":
                        Extension(rest, lineNumber);
                        break;
                    case "error":
                        throw new GlslError(lineNumber, "#error " + string.Join(' ', rest.Select(static t => t.Text)));
                    case "pragma" or "line":
                        break;
                    default:
                        throw new GlslError(lineNumber, $"invalid directive #{directive}");
                }

                seenToken = true;
                continue;
            }

            if (!active || tokens.Count == 0)
            {
                continue;
            }

            seenToken = true;
            _output.AddRange(Expand(tokens, 0, tokens.Count, [], lineNumber));
        }

        if (conditions.Count > 0)
        {
            throw new GlslError(lines.Length, "unterminated #if");
        }

        _output.Add(new GlslToken(GlslTokenKind.End, "", lines.Length));
    }

    private void Extension(List<GlslToken> rest, int line)
    {
        if (rest.Count != 3 || !rest[1].Is(":"))
        {
            throw new GlslError(line, "invalid #extension");
        }

        var (name, behavior) = (rest[0].Text, rest[2].Text);
        if (behavior is not ("require" or "enable" or "warn" or "disable"))
        {
            throw new GlslError(line, $"invalid extension behavior '{behavior}'");
        }

        if (name == "all")
        {
            if (behavior is "require" or "enable")
            {
                throw new GlslError(line, "#extension all may only warn or disable");
            }

            EnabledExtensions.Clear();
            return;
        }

        if (!_supportsExtension(name))
        {
            if (behavior == "require")
            {
                throw new GlslError(line, $"extension '{name}' is not supported");
            }

            return;
        }

        if (behavior == "disable")
        {
            EnabledExtensions.Remove(name);
        }
        else
        {
            EnabledExtensions.Add(name);
        }
    }

    private void DefineMacro(List<GlslToken> rest, int line)
    {
        if (rest.Count == 0 || rest[0].Kind != GlslTokenKind.Identifier)
        {
            throw new GlslError(line, "#define needs a macro name");
        }

        var name = rest[0].Text;
        if (name.StartsWith("GL_", StringComparison.Ordinal) || name.Contains("__", StringComparison.Ordinal) || name == "defined")
        {
            throw new GlslError(line, $"macro name '{name}' is reserved");
        }

        List<string>? parameters = null;
        var bodyStart = 1;
        // A function-like macro has its '(' right after the name.
        if (rest.Count > 1 && rest[1].Is("(") && rest[1].Line == -1)
        {
            parameters = [];
            var i = 2;
            while (i < rest.Count && !rest[i].Is(")"))
            {
                if (rest[i].Kind == GlslTokenKind.Identifier)
                {
                    parameters.Add(rest[i].Text);
                }
                else if (!rest[i].Is(","))
                {
                    throw new GlslError(line, "invalid macro parameter list");
                }

                i++;
            }

            if (i == rest.Count)
            {
                throw new GlslError(line, "unterminated macro parameter list");
            }

            bodyStart = i + 1;
        }

        var body = rest.Skip(bodyStart).Select(t => t with { Line = line }).ToList();
        if (_macros.TryGetValue(name, out var existing) && !SameDefinition(existing, body, parameters))
        {
            throw new GlslError(line, $"macro '{name}' redefined");
        }

        _macros[name] = new Macro(body, parameters);
    }

    private static bool SameDefinition(Macro macro, List<GlslToken> body, List<string>? parameters) =>
        macro.Body.Select(static t => t.Text).SequenceEqual(body.Select(static t => t.Text))
        && (macro.Parameters is null) == (parameters is null)
        && (parameters is null || macro.Parameters!.SequenceEqual(parameters));

    private List<GlslToken> Expand(List<GlslToken> tokens, int start, int end, HashSet<string> hidden, int line)
    {
        var result = new List<GlslToken>();
        for (var i = start; i < end; i++)
        {
            var token = tokens[i] with { Line = line };
            if (token.Kind != GlslTokenKind.Identifier || hidden.Contains(token.Text) || !_macros.TryGetValue(token.Text, out var macro))
            {
                result.Add(token);
                continue;
            }

            if (token.Text == "__LINE__")
            {
                result.Add(new GlslToken(GlslTokenKind.Int, line.ToString(CultureInfo.InvariantCulture), line));
                continue;
            }

            var inner = new HashSet<string>(hidden) { token.Text };
            if (macro.Parameters is null)
            {
                result.AddRange(Expand(macro.Body, 0, macro.Body.Count, inner, line));
                continue;
            }

            if (i + 1 >= end || !tokens[i + 1].Is("("))
            {
                result.Add(token);
                continue;
            }

            var arguments = new List<List<GlslToken>> { new() };
            var depth = 0;
            var j = i + 2;
            for (; j < end; j++)
            {
                if (tokens[j].Is("("))
                {
                    depth++;
                }
                else if (tokens[j].Is(")"))
                {
                    if (depth == 0)
                    {
                        break;
                    }

                    depth--;
                }
                else if (tokens[j].Is(",") && depth == 0)
                {
                    arguments.Add([]);
                    continue;
                }

                arguments[^1].Add(tokens[j]);
            }

            if (j >= end)
            {
                throw new GlslError(line, $"unterminated call of macro '{token.Text}'");
            }

            if (macro.Parameters.Count == 0 && arguments is [{ Count: 0 }])
            {
                arguments.Clear();
            }

            if (arguments.Count != macro.Parameters.Count)
            {
                throw new GlslError(line, $"macro '{token.Text}' takes {macro.Parameters.Count} arguments");
            }

            var substituted = new List<GlslToken>();
            foreach (var bodyToken in macro.Body)
            {
                var parameter = bodyToken.Kind == GlslTokenKind.Identifier ? macro.Parameters.IndexOf(bodyToken.Text) : -1;
                if (parameter >= 0)
                {
                    substituted.AddRange(Expand(arguments[parameter], 0, arguments[parameter].Count, hidden, line));
                }
                else
                {
                    substituted.Add(bodyToken);
                }
            }

            result.AddRange(Expand(substituted, 0, substituted.Count, inner, line));
            i = j;
        }

        return result;
    }

    // GLSL ES 1.00 §3.4: an integer constant expression of #if and #elif.
    private long Evaluate(List<GlslToken> tokens, int line)
    {
        var resolved = new List<GlslToken>();
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Is("defined"))
            {
                var parenthesized = i + 1 < tokens.Count && tokens[i + 1].Is("(");
                var nameIndex = parenthesized ? i + 2 : i + 1;
                if (nameIndex >= tokens.Count || (parenthesized && (nameIndex + 1 >= tokens.Count || !tokens[nameIndex + 1].Is(")"))))
                {
                    throw new GlslError(line, "invalid defined()");
                }

                resolved.Add(new GlslToken(GlslTokenKind.Int, _macros.ContainsKey(tokens[nameIndex].Text) ? "1" : "0", line));
                i = parenthesized ? nameIndex + 1 : nameIndex;
            }
            else
            {
                resolved.Add(tokens[i]);
            }
        }

        var expanded = Expand(resolved, 0, resolved.Count, [], line);
        if (expanded.Count == 0)
        {
            throw new GlslError(line, "#if needs an expression");
        }

        var position = 0;
        var value = Conditional(expanded, ref position, line);
        if (position != expanded.Count)
        {
            throw new GlslError(line, "invalid #if expression");
        }

        return value;
    }

    private static readonly string[][] BinaryLevels =
    [
        ["||"], ["&&"], ["|"], ["^"], ["&"], ["==", "!="], ["<", ">", "<=", ">="], ["<<", ">>"], ["+", "-"], ["*", "/", "%"],
    ];

    private static long Conditional(List<GlslToken> tokens, ref int position, int line) => Binary(tokens, ref position, 0, line);

    private static long Binary(List<GlslToken> tokens, ref int position, int level, int line)
    {
        if (level == BinaryLevels.Length)
        {
            return Unary(tokens, ref position, line);
        }

        var left = Binary(tokens, ref position, level + 1, line);
        while (position < tokens.Count && tokens[position].Kind == GlslTokenKind.Punct && BinaryLevels[level].Contains(tokens[position].Text))
        {
            var op = tokens[position++].Text;
            var right = Binary(tokens, ref position, level + 1, line);
            left = op switch
            {
                "||" => left != 0 || right != 0 ? 1 : 0,
                "&&" => left != 0 && right != 0 ? 1 : 0,
                "|" => left | right,
                "^" => left ^ right,
                "&" => left & right,
                "==" => left == right ? 1 : 0,
                "!=" => left != right ? 1 : 0,
                "<" => left < right ? 1 : 0,
                ">" => left > right ? 1 : 0,
                "<=" => left <= right ? 1 : 0,
                ">=" => left >= right ? 1 : 0,
                "<<" => left << (int)right,
                ">>" => left >> (int)right,
                "+" => left + right,
                "-" => left - right,
                "*" => left * right,
                _ => right == 0 ? throw new GlslError(line, "division by zero in #if") : op == "/" ? left / right : left % right,
            };
        }

        return left;
    }

    private static long Unary(List<GlslToken> tokens, ref int position, int line)
    {
        if (position >= tokens.Count)
        {
            throw new GlslError(line, "invalid #if expression");
        }

        var token = tokens[position++];
        switch (token.Text)
        {
            case "+":
                return Unary(tokens, ref position, line);
            case "-":
                return -Unary(tokens, ref position, line);
            case "!":
                return Unary(tokens, ref position, line) == 0 ? 1 : 0;
            case "~":
                return ~Unary(tokens, ref position, line);
            case "(":
                var value = Conditional(tokens, ref position, line);
                if (position >= tokens.Count || !tokens[position++].Is(")"))
                {
                    throw new GlslError(line, "missing ')' in #if");
                }

                return value;
        }

        if (token.Kind == GlslTokenKind.Int)
        {
            return ParseInt(token.Text, line);
        }

        throw new GlslError(line, $"unexpected '{token.Text}' in #if");
    }

    public static long ParseInt(string text, int line)
    {
        try
        {
            if (text.Length > 2 && text[0] == '0' && (text[1] is 'x' or 'X'))
            {
                return Convert.ToInt64(text[2..], 16);
            }

            if (text.Length > 1 && text[0] == '0')
            {
                return Convert.ToInt64(text[1..], 8);
            }

            return long.Parse(text, CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException)
        {
            throw new GlslError(line, $"invalid integer constant '{text}'");
        }
    }

    private static List<GlslToken> Tokenize(string text, int line)
    {
        var tokens = new List<GlslToken>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c is ' ' or '\t' or '\r' or '\v' or '\f')
            {
                i++;
                continue;
            }

            var start = i;
            if (char.IsAsciiLetter(c) || c == '_')
            {
                while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_'))
                {
                    i++;
                }

                tokens.Add(new GlslToken(GlslTokenKind.Identifier, text[start..i], line));
                // Marks a '(' that touches a #define name, which makes a function-like macro.
                if (i < text.Length && text[i] == '(' && tokens.Count == 3 && tokens[1].Text == "define")
                {
                    tokens.Add(new GlslToken(GlslTokenKind.Punct, "(", -1));
                    i++;
                }

                continue;
            }

            if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < text.Length && char.IsAsciiDigit(text[i + 1])))
            {
                var isFloat = false;
                if (c == '0' && i + 1 < text.Length && text[i + 1] is 'x' or 'X')
                {
                    i += 2;
                    while (i < text.Length && char.IsAsciiHexDigit(text[i]))
                    {
                        i++;
                    }
                }
                else
                {
                    while (i < text.Length && char.IsAsciiDigit(text[i]))
                    {
                        i++;
                    }

                    if (i < text.Length && text[i] == '.')
                    {
                        isFloat = true;
                        i++;
                        while (i < text.Length && char.IsAsciiDigit(text[i]))
                        {
                            i++;
                        }
                    }

                    if (i < text.Length && text[i] is 'e' or 'E')
                    {
                        isFloat = true;
                        i++;
                        if (i < text.Length && text[i] is '+' or '-')
                        {
                            i++;
                        }

                        if (i >= text.Length || !char.IsAsciiDigit(text[i]))
                        {
                            throw new GlslError(line, "invalid floating-point constant");
                        }

                        while (i < text.Length && char.IsAsciiDigit(text[i]))
                        {
                            i++;
                        }
                    }
                }

                if (i < text.Length && (char.IsAsciiLetter(text[i]) || text[i] == '_'))
                {
                    throw new GlslError(line, $"invalid suffix on constant '{text[start..(i + 1)]}'");
                }

                tokens.Add(new GlslToken(isFloat ? GlslTokenKind.Float : GlslTokenKind.Int, text[start..i], line));
                continue;
            }

            var matched = false;
            foreach (var punct in Puncts)
            {
                if (string.CompareOrdinal(text, i, punct, 0, punct.Length) == 0)
                {
                    tokens.Add(new GlslToken(GlslTokenKind.Punct, punct, line));
                    i += punct.Length;
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                throw new GlslError(line, $"invalid character '{c}'");
            }
        }

        return tokens;
    }
}
