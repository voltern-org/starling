// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Dom;
using Starling.Dom.Media;
using Starling.Html.Tokenizer;

namespace Starling.Html;

/// <summary>The kinds of WebVTT Internal Node Object (W3C WebVTT §6.4).</summary>
public enum WebVttSpanKind
{
    Unknown = 0,
    Class,
    Italic,
    Bold,
    Underline,
    Ruby,
    RubyText,
    Voice,
    Language,
}

/// <summary>A WebVTT Node Object: a span, a text run or a timestamp.</summary>
public abstract class WebVttNode
{
    private protected WebVttNode()
    {
    }
}

/// <summary>A WebVTT Text Object.</summary>
public sealed class WebVttText(string value) : WebVttNode
{
    public string Value { get; } = value;
}

/// <summary>A WebVTT Timestamp Object, in seconds.</summary>
public sealed class WebVttTimestamp(double seconds) : WebVttNode
{
    public double Seconds { get; } = seconds;
}

/// <summary>A WebVTT Internal Node Object other than the root list.</summary>
public sealed class WebVttSpan(WebVttSpanKind kind, IReadOnlyList<string> classes, string? language, string annotation) : WebVttNode
{
    private readonly List<WebVttNode> _children = [];

    public WebVttSpanKind Kind { get; } = kind;

    /// <summary>The applicable classes, without empty ones.</summary>
    public IReadOnlyList<string> Classes { get; } = classes;

    /// <summary>The applicable language, or null when the language stack was empty.</summary>
    public string? Language { get; } = language;

    /// <summary>The voice name of a <see cref="WebVttSpanKind.Voice"/> span. Empty for other kinds.</summary>
    public string Annotation { get; } = annotation;

    public IReadOnlyList<WebVttNode> Children => _children;

    internal WebVttSpan? Parent { get; init; }

    internal void Add(WebVttNode node) => _children.Add(node);
}

/// <summary>
/// W3C WebVTT §6.4 cue text parsing rules and §6.5 DOM construction rules. Only the tags the specification defines
/// become nodes: other tags, such as <c>script</c>, are dropped and their content stays text.
/// </summary>
public static class WebVttCueText
{
    private enum TokenKind
    {
        Unknown = 0,
        Text,
        StartTag,
        EndTag,
        Timestamp,
    }

    private readonly record struct Token(TokenKind Kind, string Value, List<string> Classes, string? Annotation);

    /// <summary>Parses cue text into its node tree. The result is the list of top-level nodes.</summary>
    public static IReadOnlyList<WebVttNode> Parse(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var root = new WebVttSpan(WebVttSpanKind.Unknown, [], null, "");
        var current = root;
        var languages = new Stack<string>();
        var position = 0;
        while (position < input.Length)
        {
            var token = NextToken(input, ref position);
            switch (token.Kind)
            {
                case TokenKind.Text:
                    current.Add(new WebVttText(token.Value));
                    break;
                case TokenKind.StartTag:
                    current = StartTag(token, current, languages);
                    break;
                case TokenKind.EndTag:
                    current = EndTag(token.Value, current, languages);
                    break;
                case TokenKind.Timestamp:
                    if (WebVttParser.ParseTimestamp(token.Value) is { } seconds)
                    {
                        current.Add(new WebVttTimestamp(seconds));
                    }

                    break;
            }
        }

        return root.Children;
    }

    /// <summary>The text that a caption shows: the text runs in tree order, without ruby text.</summary>
    public static string PlainText(IReadOnlyList<WebVttNode> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        var text = new StringBuilder();
        Append(nodes, text);
        return text.ToString();

        static void Append(IReadOnlyList<WebVttNode> nodes, StringBuilder text)
        {
            foreach (var node in nodes)
            {
                if (node is WebVttText run)
                {
                    text.Append(run.Value);
                }
                else if (node is WebVttSpan { Kind: not WebVttSpanKind.RubyText } span)
                {
                    Append(span.Children, text);
                }
            }
        }
    }

    /// <summary>§6.5: the nodes as a <c>DocumentFragment</c> of <paramref name="owner"/>. Text stays text, so cue
    /// text never creates script, style or other elements outside the WebVTT tags.</summary>
    public static DocumentFragment ToFragment(IReadOnlyList<WebVttNode> nodes, Document owner)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(owner);
        var fragment = owner.CreateDocumentFragment();
        AppendNodes(nodes, fragment, owner);
        return fragment;
    }

    private static void AppendNodes(IReadOnlyList<WebVttNode> nodes, Node parent, Document owner)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case WebVttText text:
                    parent.AppendChild(owner.CreateTextNode(text.Value));
                    break;
                case WebVttTimestamp timestamp:
                    parent.AppendChild(owner.CreateProcessingInstruction("timestamp", FormatTimestamp(timestamp.Seconds)));
                    break;
                case WebVttSpan span:
                    var element = owner.CreateElementNS(Element.HtmlNamespace, span.Kind switch
                    {
                        WebVttSpanKind.Italic => "i",
                        WebVttSpanKind.Bold => "b",
                        WebVttSpanKind.Underline => "u",
                        WebVttSpanKind.Ruby => "ruby",
                        WebVttSpanKind.RubyText => "rt",
                        _ => "span",
                    });
                    if (span.Classes.Count > 0)
                    {
                        element.SetAttribute("class", string.Join(' ', span.Classes));
                    }

                    if (span.Kind == WebVttSpanKind.Voice)
                    {
                        element.SetAttribute("title", span.Annotation);
                    }
                    else if (span.Kind == WebVttSpanKind.Language)
                    {
                        element.SetAttribute("lang", span.Language ?? "");
                    }

                    AppendNodes(span.Children, element, owner);
                    parent.AppendChild(element);
                    break;
            }
        }
    }

    // All components, with hours as at least two digits.
    private static string FormatTimestamp(double seconds)
    {
        var milliseconds = (long)Math.Round(seconds * 1000);
        var hours = milliseconds / 3_600_000;
        var minutes = milliseconds / 60_000 % 60;
        var wholeSeconds = milliseconds / 1000 % 60;
        return string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{minutes:00}:{wholeSeconds:00}.{milliseconds % 1000:000}");
    }

    private static WebVttSpan StartTag(Token token, WebVttSpan current, Stack<string> languages)
    {
        WebVttSpanKind kind;
        switch (token.Value)
        {
            case "c":
                kind = WebVttSpanKind.Class;
                break;
            case "i":
                kind = WebVttSpanKind.Italic;
                break;
            case "b":
                kind = WebVttSpanKind.Bold;
                break;
            case "u":
                kind = WebVttSpanKind.Underline;
                break;
            case "ruby":
                kind = WebVttSpanKind.Ruby;
                break;
            case "rt" when current.Kind == WebVttSpanKind.Ruby:
                kind = WebVttSpanKind.RubyText;
                break;
            case "v":
                kind = WebVttSpanKind.Voice;
                break;
            case "lang":
                languages.Push(token.Annotation ?? "");
                kind = WebVttSpanKind.Language;
                break;
            default:
                return current;
        }

        var classes = token.Classes.FindAll(static c => c.Length > 0);
        var span = new WebVttSpan(kind, classes, languages.Count > 0 ? languages.Peek() : null,
            kind == WebVttSpanKind.Voice ? token.Annotation ?? "" : "")
        {
            Parent = current,
        };
        current.Add(span);
        return span;
    }

    private static WebVttSpan EndTag(string name, WebVttSpan current, Stack<string> languages)
    {
        var closes = (name, current.Kind) switch
        {
            ("c", WebVttSpanKind.Class) or ("i", WebVttSpanKind.Italic) or ("b", WebVttSpanKind.Bold)
                or ("u", WebVttSpanKind.Underline) or ("ruby", WebVttSpanKind.Ruby) or ("rt", WebVttSpanKind.RubyText)
                or ("v", WebVttSpanKind.Voice) => true,
            _ => false,
        };
        if (closes)
        {
            return current.Parent ?? current;
        }

        if (name == "lang" && current.Kind == WebVttSpanKind.Language)
        {
            languages.TryPop(out _);
            return current.Parent ?? current;
        }

        if (name == "ruby" && current.Kind == WebVttSpanKind.RubyText)
        {
            return current.Parent?.Parent ?? current;
        }

        return current;
    }

    // §6.4 WebVTT cue text tokenizer. Character references consume from the character after the ampersand, as
    // browsers do; a failed reference leaves that character for the next state.
    private static Token NextToken(string input, ref int position)
    {
        var result = new StringBuilder();
        var buffer = new StringBuilder();
        var classes = new List<string>();
        var state = 'd';
        while (true)
        {
            var eof = position >= input.Length;
            var c = eof ? '\0' : input[position];
            switch (state)
            {
                case 'd':
                    if (eof)
                    {
                        return new Token(TokenKind.Text, result.ToString(), classes, null);
                    }

                    if (c == '&')
                    {
                        position++;
                        if (!TryConsumeReference(input, ref position, null, result))
                        {
                            result.Append('&');
                        }

                        continue;
                    }

                    if (c == '<')
                    {
                        if (result.Length > 0)
                        {
                            return new Token(TokenKind.Text, result.ToString(), classes, null);
                        }

                        state = 't';
                        break;
                    }

                    result.Append(c);
                    break;
                case 't':
                    if (eof || c == '>')
                    {
                        position += eof ? 0 : 1;
                        return new Token(TokenKind.StartTag, "", classes, null);
                    }

                    if (c is '\t' or '\n' or '\f' or ' ')
                    {
                        state = 'a';
                    }
                    else if (c == '.')
                    {
                        state = 'c';
                    }
                    else if (c == '/')
                    {
                        state = 'e';
                    }
                    else if (char.IsAsciiDigit(c))
                    {
                        result.Append(c);
                        state = 's';
                    }
                    else
                    {
                        result.Append(c);
                        state = 'n';
                    }

                    break;
                case 'n':
                    if (eof || c == '>')
                    {
                        position += eof ? 0 : 1;
                        return new Token(TokenKind.StartTag, result.ToString(), classes, null);
                    }

                    if (c is '\t' or '\f' or ' ')
                    {
                        state = 'a';
                    }
                    else if (c == '\n')
                    {
                        buffer.Append(c);
                        state = 'a';
                    }
                    else if (c == '.')
                    {
                        state = 'c';
                    }
                    else
                    {
                        result.Append(c);
                    }

                    break;
                case 'c':
                    if (eof || c == '>')
                    {
                        position += eof ? 0 : 1;
                        classes.Add(buffer.ToString());
                        return new Token(TokenKind.StartTag, result.ToString(), classes, null);
                    }

                    if (c is '\t' or '\f' or ' ' or '\n' or '.')
                    {
                        classes.Add(buffer.ToString());
                        buffer.Clear();
                        if (c == '\n')
                        {
                            buffer.Append(c);
                        }

                        state = c == '.' ? 'c' : 'a';
                    }
                    else
                    {
                        buffer.Append(c);
                    }

                    break;
                case 'a':
                    if (eof || c == '>')
                    {
                        position += eof ? 0 : 1;
                        var annotation = string.Join(' ', buffer.ToString().Split([' ', '\t', '\n', '\f', '\r'], StringSplitOptions.RemoveEmptyEntries));
                        return new Token(TokenKind.StartTag, result.ToString(), classes, annotation);
                    }

                    if (c == '&')
                    {
                        position++;
                        if (!TryConsumeReference(input, ref position, '>', buffer))
                        {
                            buffer.Append('&');
                        }

                        continue;
                    }

                    buffer.Append(c);
                    break;
                case 'e':
                case 's':
                    if (eof || c == '>')
                    {
                        position += eof ? 0 : 1;
                        return new Token(state == 'e' ? TokenKind.EndTag : TokenKind.Timestamp, result.ToString(), classes, null);
                    }

                    result.Append(c);
                    break;
            }

            position++;
        }
    }

    // HTML "attempt to consume a character reference" with an optional additional allowed character. Appends the
    // decoded characters and moves past the reference, or returns false and consumes nothing.
    private static bool TryConsumeReference(string input, ref int position, char? additional, StringBuilder output)
    {
        if (position >= input.Length)
        {
            return false;
        }

        var c = input[position];
        if (c is '\t' or '\n' or '\f' or ' ' or '<' or '&' || c == additional)
        {
            return false;
        }

        if (c != '#')
        {
            if (NamedCharacterReferences.FindLongest(input.AsSpan(position)) is not { } match)
            {
                return false;
            }

            output.Append(char.ConvertFromUtf32(match.CodePoint1));
            if (match.CodePoint2 is { } second)
            {
                output.Append(char.ConvertFromUtf32(second));
            }

            position += match.Length;
            return true;
        }

        var at = position + 1;
        var hex = at < input.Length && input[at] is 'x' or 'X';
        if (hex)
        {
            at++;
        }

        var start = at;
        long code = 0;
        while (at < input.Length && (hex ? char.IsAsciiHexDigit(input[at]) : char.IsAsciiDigit(input[at])))
        {
            code = Math.Min((code * (hex ? 16 : 10)) + Convert.ToInt32(input[at].ToString(), hex ? 16 : 10), 0x110000);
            at++;
        }

        if (at == start)
        {
            return false;
        }

        if (at < input.Length && input[at] == ';')
        {
            at++;
        }

        var codePoint = code is 0 or > 0x10FFFF or (>= 0xD800 and <= 0xDFFF) ? 0xFFFD : HtmlTokenizer.C1Replacement((int)code);
        output.Append(char.ConvertFromUtf32(codePoint));
        position = at;
        return true;
    }
}
