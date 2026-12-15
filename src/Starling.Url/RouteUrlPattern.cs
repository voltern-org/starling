// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Starling.Url;

/// <summary>URLPatternInit. An omitted component can inherit from the base URL. An empty component matches only the empty string.</summary>
public sealed record UrlPatternInit
{
    public string? BaseUrl { get; init; }
    public string? Protocol { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? Hostname { get; init; }
    public string? Port { get; init; }
    public string? Pathname { get; init; }
    public string? Search { get; init; }
    public string? Hash { get; init; }
}

/// <summary>
/// A URL pattern that a service worker static routing rule matches requests with. It follows
/// "create a URL pattern" of the WHATWG URL Pattern Standard for a string and a base URL, and
/// Service Workers "verify router condition", which rejects a pattern with custom regular
/// expression groups. A relative pattern takes its scheme, host and port from the base URL, and
/// a relative pathname resolves against the base URL's path.
/// </summary>
public sealed class RouteUrlPattern
{
    private const int Protocol = 0;
    private const int Username = 1;
    private const int Password = 2;
    private const int Hostname = 3;
    private const int Port = 4;
    private const int Pathname = 5;
    private const int Search = 6;
    private const int Hash = 7;
    private const int ComponentCount = 8;

    private static readonly string[] s_specialSchemes = ["ftp", "file", "http", "https", "ws", "wss"];

    private readonly Regex[] _components;

    private RouteUrlPattern(UrlPatternInit pattern, Regex[] components)
    {
        Pattern = pattern;
        _components = components;
    }

    /// <summary>The constructor input before resolving it against the worker's script URL.</summary>
    public UrlPatternInit Pattern { get; }

    /// <summary>Parses <paramref name="pattern"/> against <paramref name="baseUrl"/>, the service
    /// worker's script URL. Returns null when the pattern is invalid, has a custom regular
    /// expression group, or uses syntax this type does not support.</summary>
    public static RouteUrlPattern? Parse(string pattern, Url baseUrl)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(baseUrl);
        try
        {
            var init = ConstructorStringParser.Parse(pattern);
            return Create(new UrlPatternInit
            {
                Protocol = init[Protocol],
                Username = init[Username],
                Password = init[Password],
                Hostname = init[Hostname],
                Port = init[Port],
                Pathname = init[Pathname],
                Search = init[Search],
                Hash = init[Hash],
            }, baseUrl);
        }
        catch (PatternException)
        {
            return null;
        }
    }

    /// <summary>An explicit baseURL replaces the script URL and must parse without a base.</summary>
    public static RouteUrlPattern? Parse(UrlPatternInit init, Url scriptUrl)
    {
        ArgumentNullException.ThrowIfNull(init);
        ArgumentNullException.ThrowIfNull(scriptUrl);
        try
        {
            if (init.BaseUrl is not { } input)
            {
                return Create(init, scriptUrl);
            }

            var parsed = UrlParser.Parse(input);
            return parsed.IsOk ? Create(init, parsed.Value) : null;
        }
        catch (PatternException)
        {
            return null;
        }
    }

    /// <summary>Whether every component of <paramref name="url"/> matches the pattern.</summary>
    public bool Matches(Url url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return _components[Protocol].IsMatch(url.Scheme)
            && _components[Username].IsMatch(url.Username ?? "")
            && _components[Password].IsMatch(url.Password ?? "")
            && _components[Hostname].IsMatch(url.Host ?? "")
            && _components[Port].IsMatch(url.Port?.ToString(CultureInfo.InvariantCulture) ?? "")
            && _components[Pathname].IsMatch(url.Path)
            && _components[Search].IsMatch(url.Query ?? "")
            && _components[Hash].IsMatch(url.Fragment ?? "");
    }

    private static RouteUrlPattern Create(UrlPatternInit input, Url baseUrl)
    {
        var processed = ProcessInit([input.Protocol, input.Username, input.Password, input.Hostname,
            input.Port, input.Pathname, input.Search, input.Hash], baseUrl);
        for (var i = 0; i < ComponentCount; i++)
        {
            processed[i] ??= "*";
        }

        if (SpecialSchemes.IsSpecial(processed[Protocol]!)
            && SpecialSchemes.DefaultPort(processed[Protocol]!) is int port
            && processed[Port] == port.ToString(CultureInfo.InvariantCulture))
        {
            processed[Port] = "";
        }

        var components = new Regex[ComponentCount];
        components[Protocol] = Compile(processed[Protocol]!, CanonicalizeProtocol, Options.Default);
        components[Username] = Compile(processed[Username]!, CanonicalizeUserinfo, Options.Default);
        components[Password] = Compile(processed[Password]!, CanonicalizeUserinfo, Options.Default);
        components[Hostname] = Compile(processed[Hostname]!,
            IsIPv6HostnamePattern(processed[Hostname]!) ? CanonicalizeIPv6Hostname : CanonicalizeHostname, Options.Hostname);
        components[Port] = Compile(processed[Port]!, CanonicalizePort, Options.Default);
        components[Pathname] = MatchesSpecialScheme(components[Protocol])
            ? Compile(processed[Pathname]!, CanonicalizePathname, Options.Pathname)
            : Compile(processed[Pathname]!, CanonicalizeOpaquePathname, Options.Default);
        components[Search] = Compile(processed[Search]!, value => Encode(value, Percent.Set.Query), Options.Default);
        components[Hash] = Compile(processed[Hash]!, value => Encode(value, Percent.Set.Fragment), Options.Default);
        return new RouteUrlPattern(input, components);
    }

    private static bool MatchesSpecialScheme(Regex protocol)
    {
        foreach (var scheme in s_specialSchemes)
        {
            if (protocol.IsMatch(scheme))
            {
                return true;
            }
        }

        return false;
    }

    // URL Pattern "process a URLPatternInit" with type "pattern".
    private static string?[] ProcessInit(string?[] init, Url baseUrl)
    {
        var result = new string?[ComponentCount];
        result[Protocol] = EscapePatternString(baseUrl.Scheme);
        if (init[Protocol] is null && init[Hostname] is null)
        {
            result[Hostname] = EscapePatternString(baseUrl.Host ?? "");
        }

        if (init[Protocol] is null && init[Hostname] is null && init[Port] is null)
        {
            result[Port] = EscapePatternString(baseUrl.Port?.ToString(CultureInfo.InvariantCulture) ?? "");
        }

        if (NoneFrom(init, Pathname))
        {
            result[Pathname] = EscapePatternString(baseUrl.Path);
        }

        if (NoneFrom(init, Search))
        {
            result[Search] = EscapePatternString(baseUrl.Query ?? "");
        }

        if (NoneFrom(init, Hash))
        {
            result[Hash] = EscapePatternString(baseUrl.Fragment ?? "");
        }

        if (init[Protocol] is { } protocol)
        {
            result[Protocol] = protocol.EndsWith(':') ? protocol[..^1] : protocol;
        }

        result[Username] = init[Username] ?? result[Username];
        result[Password] = init[Password] ?? result[Password];
        result[Hostname] = init[Hostname] ?? result[Hostname];
        result[Port] = init[Port] ?? result[Port];
        if (init[Pathname] is { } pathname)
        {
            if (!UrlComponents.HasOpaquePath(baseUrl) && !IsAbsolutePathname(pathname))
            {
                var basePath = EscapePatternString(baseUrl.Path);
                var slash = basePath.LastIndexOf('/');
                if (slash >= 0)
                {
                    pathname = basePath[..(slash + 1)] + pathname;
                }
            }

            result[Pathname] = pathname;
        }

        if (init[Search] is { } search)
        {
            result[Search] = search.StartsWith('?') ? search[1..] : search;
        }

        if (init[Hash] is { } hash)
        {
            result[Hash] = hash.StartsWith('#') ? hash[1..] : hash;
        }

        return result;
    }

    // Protocol, hostname and port count for each later component; username and password do not.
    private static bool NoneFrom(string?[] init, int last)
    {
        for (var i = Protocol; i <= last; i++)
        {
            if (i is not (Username or Password) && init[i] is not null)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAbsolutePathname(string value)
        => value.StartsWith('/') || value.StartsWith("\\/", StringComparison.Ordinal) || value.StartsWith("{/", StringComparison.Ordinal);

    private static string EscapePatternString(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '+' or '*' or '?' or ':' or '{' or '}' or '(' or ')' or '\\')
            {
                builder.Append('\\');
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    private static string EscapeRegexpString(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '.' or '+' or '*' or '?' or '^' or '$' or '{' or '}' or '(' or ')' or '[' or ']' or '|' or '/' or '\\')
            {
                builder.Append('\\');
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    private static string CanonicalizeProtocol(string value)
    {
        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '-' or '.'))
            {
                throw new PatternException();
            }
        }

        return value.ToLowerInvariant();
    }

    private static string CanonicalizeUserinfo(string value) => Encode(value, Percent.Set.Userinfo);

    private static bool IsIPv6HostnamePattern(string value)
        => value.Length >= 2 && (value[0] == '[' || (value[0] is '{' or '\\' && value[1] == '['));

    private static string CanonicalizeIPv6Hostname(string value)
    {
        foreach (var c in value)
        {
            if (!char.IsAsciiHexDigit(c) && c is not ('[' or ']' or ':'))
            {
                throw new PatternException();
            }
        }

        return value.ToLowerInvariant();
    }

    // URL Pattern "canonicalize a hostname": the URL parser's hostname state, with a state
    // override, on the special URL https://dummy.invalid/. A ':' outside brackets fails, and
    // '/', '\', '?' or '#' ends the host.
    private static string CanonicalizeHostname(string value)
    {
        if (value.Length == 0)
        {
            return "";
        }

        var buffer = new StringBuilder(value.Length);
        var insideBrackets = false;
        foreach (var c in value)
        {
            if (c is '\t' or '\n' or '\r')
            {
                continue;
            }

            if (c == ':' && !insideBrackets)
            {
                throw new PatternException();
            }

            if (c is '/' or '\\' or '?' or '#')
            {
                break;
            }

            if (c == '[')
            {
                insideBrackets = true;
            }
            else if (c == ']')
            {
                insideBrackets = false;
            }

            buffer.Append(c);
        }

        var host = HostParser.Parse(buffer.ToString(), isSpecial: true);
        return host.IsOk ? host.Host! : throw new PatternException();
    }

    private static string CanonicalizePort(string value)
    {
        if (value.Length == 0)
        {
            return "";
        }

        if (!value.AsSpan().ContainsAnyExceptInRange('0', '9')
            && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port <= 65535)
        {
            return port.ToString(CultureInfo.InvariantCulture);
        }

        throw new PatternException();
    }

    // URL Pattern "canonicalize a pathname": the path state of the URL parser on a non-special URL,
    // so dot segments resolve and the path percent-encode set applies.
    private static string CanonicalizePathname(string value)
    {
        if (value.Length == 0)
        {
            return "";
        }

        var leadingSlash = value.StartsWith('/');
        var modified = (leadingSlash ? "" : "/-") + value.Replace("?", "%3F", StringComparison.Ordinal).Replace("#", "%23", StringComparison.Ordinal);
        var parsed = UrlParser.Parse("starling-pattern://host" + modified);
        if (!parsed.IsOk)
        {
            throw new PatternException();
        }

        var path = parsed.Value.Path;
        return leadingSlash ? path : path[2..];
    }

    private static string CanonicalizeOpaquePathname(string value) => Encode(value, Percent.Set.C0Control);

    private static string Encode(string value, Percent.Set set)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            Percent.AppendEncoded(builder, rune.Value, set);
        }

        return builder.ToString();
    }

    private static Regex Compile(string input, Func<string, string> encode, Options options)
    {
        var parts = PartParser.Parse(input, encode, options);
        var segment = options.Delimiter.Length == 0 ? @"[\s\S]+?" : "[^" + EscapeRegexpString(options.Delimiter) + "]+?";
        var builder = new StringBuilder("^");
        foreach (var part in parts)
        {
            var modifier = part.Modifier switch
            {
                Modifier.Optional => "?",
                Modifier.ZeroOrMore => "*",
                Modifier.OneOrMore => "+",
                _ => "",
            };
            if (part.Type == PartType.FixedText)
            {
                if (part.Modifier == Modifier.None)
                {
                    builder.Append(EscapeRegexpString(part.Value));
                }
                else
                {
                    builder.Append("(?:").Append(EscapeRegexpString(part.Value)).Append(')').Append(modifier);
                }

                continue;
            }

            var value = part.Type == PartType.SegmentWildcard ? segment : ".*";
            var prefix = EscapeRegexpString(part.Prefix);
            var suffix = EscapeRegexpString(part.Suffix);
            if (part.Prefix.Length == 0 && part.Suffix.Length == 0)
            {
                if (part.Modifier is Modifier.None or Modifier.Optional)
                {
                    builder.Append('(').Append(value).Append(')').Append(modifier);
                }
                else
                {
                    builder.Append("((?:").Append(value).Append(')').Append(modifier).Append(')');
                }

                continue;
            }

            if (part.Modifier is Modifier.None or Modifier.Optional)
            {
                builder.Append("(?:").Append(prefix).Append('(').Append(value).Append(')').Append(suffix).Append(')').Append(modifier);
                continue;
            }

            builder.Append("(?:").Append(prefix).Append("((?:").Append(value).Append(")(?:").Append(suffix).Append(prefix)
                .Append("(?:").Append(value).Append("))*)").Append(suffix).Append(')');
            if (part.Modifier == Modifier.ZeroOrMore)
            {
                builder.Append('?');
            }
        }

        builder.Append('$');
        try
        {
            // Repeated wildcards must take linear time even when the request fails to match.
            return new Regex(builder.ToString(), RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        }
        catch (NotSupportedException)
        {
            // The non-backtracking engine limits the size of a compiled automaton.
            throw new PatternException();
        }
    }

    private sealed class PatternException : Exception
    {
        public PatternException()
        {
        }

        public PatternException(string message)
            : base(message)
        {
        }

        public PatternException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    private sealed record Options(string Delimiter, string Prefix)
    {
        public static readonly Options Default = new("", "");
        public static readonly Options Hostname = new(".", "");
        public static readonly Options Pathname = new("/", "/");
    }

    private enum TokenType
    {
        Unknown,
        Open,
        Close,
        Regexp,
        Name,
        Char,
        EscapedChar,
        OtherModifier,
        Asterisk,
        End,
        InvalidChar,
    }

    private readonly record struct Token(TokenType Type, int Index, string Value);

    private enum PartType
    {
        Unknown,
        FixedText,
        SegmentWildcard,
        FullWildcard,
    }

    private enum Modifier
    {
        None,
        Optional,
        ZeroOrMore,
        OneOrMore,
    }

    private sealed record Part(PartType Type, string Value, Modifier Modifier, string Prefix, string Suffix);

    // URL Pattern §1.6 tokenizing. A lenient tokenizer turns each error into an invalid-char token.
    private static List<Token> Tokenize(string input, bool strict)
    {
        var tokens = new List<Token>();
        var index = 0;
        while (index < input.Length)
        {
            Rune.DecodeFromUtf16(input.AsSpan(index), out var rune, out var length);
            var c = rune.Value;
            var text = input.Substring(index, length);
            switch (c)
            {
                case '*':
                    tokens.Add(new Token(TokenType.Asterisk, index, text));
                    index += length;
                    continue;
                case '+' or '?':
                    tokens.Add(new Token(TokenType.OtherModifier, index, text));
                    index += length;
                    continue;
                case '{':
                    tokens.Add(new Token(TokenType.Open, index, text));
                    index += length;
                    continue;
                case '}':
                    tokens.Add(new Token(TokenType.Close, index, text));
                    index += length;
                    continue;
                case '\\':
                    if (index + 1 >= input.Length)
                    {
                        index = Error(tokens, input, index, strict);
                        continue;
                    }

                    Rune.DecodeFromUtf16(input.AsSpan(index + 1), out _, out var escapedLength);
                    tokens.Add(new Token(TokenType.EscapedChar, index, input.Substring(index + 1, escapedLength)));
                    index += 1 + escapedLength;
                    continue;
                case ':':
                    var end = index + 1;
                    while (end < input.Length)
                    {
                        Rune.DecodeFromUtf16(input.AsSpan(end), out var nameRune, out var nameLength);
                        if (!IsNameCodePoint(nameRune, first: end == index + 1))
                        {
                            break;
                        }

                        end += nameLength;
                    }

                    if (end == index + 1)
                    {
                        index = Error(tokens, input, index, strict);
                        continue;
                    }

                    tokens.Add(new Token(TokenType.Name, index, input[(index + 1)..end]));
                    index = end;
                    continue;
                case '(':
                    if (ScanRegexp(input, index) is not { } regexp)
                    {
                        index = Error(tokens, input, index, strict);
                        continue;
                    }

                    tokens.Add(new Token(TokenType.Regexp, index, regexp.Value));
                    index = regexp.End;
                    continue;
                default:
                    tokens.Add(new Token(TokenType.Char, index, text));
                    index += length;
                    continue;
            }
        }

        tokens.Add(new Token(TokenType.End, input.Length, ""));
        return tokens;
    }

    private static int Error(List<Token> tokens, string input, int index, bool strict)
    {
        if (strict)
        {
            throw new PatternException();
        }

        tokens.Add(new Token(TokenType.InvalidChar, index, input.Substring(index, 1)));
        return index + 1;
    }

    private static (string Value, int End)? ScanRegexp(string input, int start)
    {
        var depth = 1;
        var builder = new StringBuilder();
        var index = start + 1;
        while (index < input.Length)
        {
            var c = input[index];
            if (c > 0x7F || (index == start + 1 && c == '?'))
            {
                return null;
            }

            if (c == '\\')
            {
                if (index + 1 >= input.Length || input[index + 1] > 0x7F)
                {
                    return null;
                }

                builder.Append(c).Append(input[index + 1]);
                index += 2;
                continue;
            }

            if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    index++;
                    break;
                }
            }
            else if (c == '(')
            {
                depth++;
                if (index + 1 >= input.Length || input[index + 1] != '?')
                {
                    return null;
                }
            }

            builder.Append(c);
            index++;
        }

        return depth != 0 || builder.Length == 0 ? null : (builder.ToString(), index);
    }

    private static bool IsNameCodePoint(Rune rune, bool first)
    {
        if (rune.Value is '$' or '_')
        {
            return true;
        }

        if (!first && rune.Value is 0x200C or 0x200D)
        {
            return true;
        }

        return Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
                or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber => true,
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.DecimalDigitNumber
                or UnicodeCategory.ConnectorPunctuation => !first,
            _ => false,
        };
    }

    // URL Pattern "parse a pattern string".
    private sealed class PartParser
    {
        private readonly List<Token> _tokens;
        private readonly Func<string, string> _encode;
        private readonly Options _options;
        private readonly List<Part> _parts = [];
        private readonly HashSet<string> _names = new(StringComparer.Ordinal);
        private readonly StringBuilder _pending = new();
        private int _index;
        private int _nextNumericName;

        private PartParser(List<Token> tokens, Func<string, string> encode, Options options)
        {
            _tokens = tokens;
            _encode = encode;
            _options = options;
        }

        public static List<Part> Parse(string input, Func<string, string> encode, Options options)
        {
            var parser = new PartParser(Tokenize(input, strict: true), encode, options);
            parser.Run();
            return parser._parts;
        }

        private void Run()
        {
            while (_index < _tokens.Count)
            {
                var charToken = TryConsume(TokenType.Char);
                var nameToken = TryConsume(TokenType.Name);
                var regexpToken = TryConsumeRegexpOrWildcard(nameToken);
                if (nameToken is not null || regexpToken is not null)
                {
                    var prefix = charToken?.Value ?? "";
                    if (prefix != _options.Prefix)
                    {
                        _pending.Append(prefix);
                        prefix = "";
                    }

                    AddPendingFixedValue();
                    AddPart(prefix, nameToken, regexpToken, "", TryConsumeModifier());
                    continue;
                }

                var fixedToken = charToken ?? TryConsume(TokenType.EscapedChar);
                if (fixedToken is { } fixedValue)
                {
                    _pending.Append(fixedValue.Value);
                    continue;
                }

                if (TryConsume(TokenType.Open) is not null)
                {
                    var prefix = ConsumeText();
                    var name = TryConsume(TokenType.Name);
                    var regexp = TryConsumeRegexpOrWildcard(name);
                    var suffix = ConsumeText();
                    ConsumeRequired(TokenType.Close);
                    AddPart(prefix, name, regexp, suffix, TryConsumeModifier());
                    continue;
                }

                AddPendingFixedValue();
                ConsumeRequired(TokenType.End);
            }
        }

        private Token? TryConsume(TokenType type)
        {
            var token = _tokens[_index];
            if (token.Type != type)
            {
                return null;
            }

            _index++;
            return token;
        }

        private Token? TryConsumeRegexpOrWildcard(Token? nameToken)
        {
            var token = TryConsume(TokenType.Regexp);
            return token is null && nameToken is null ? TryConsume(TokenType.Asterisk) : token;
        }

        private Token? TryConsumeModifier() => TryConsume(TokenType.OtherModifier) ?? TryConsume(TokenType.Asterisk);

        private void ConsumeRequired(TokenType type)
        {
            if (TryConsume(type) is null)
            {
                throw new PatternException();
            }
        }

        private string ConsumeText()
        {
            var builder = new StringBuilder();
            while ((TryConsume(TokenType.Char) ?? TryConsume(TokenType.EscapedChar)) is { } token)
            {
                builder.Append(token.Value);
            }

            return builder.ToString();
        }

        private void AddPendingFixedValue()
        {
            if (_pending.Length == 0)
            {
                return;
            }

            var encoded = _encode(_pending.ToString());
            _pending.Clear();
            _parts.Add(new Part(PartType.FixedText, encoded, Modifier.None, "", ""));
        }

        private void AddPart(string prefix, Token? nameToken, Token? regexpToken, string suffix, Token? modifierToken)
        {
            var modifier = modifierToken?.Value switch
            {
                "?" => Modifier.Optional,
                "*" => Modifier.ZeroOrMore,
                "+" => Modifier.OneOrMore,
                _ => Modifier.None,
            };
            if (nameToken is null && regexpToken is null && modifier == Modifier.None)
            {
                _pending.Append(prefix);
                return;
            }

            AddPendingFixedValue();
            if (nameToken is null && regexpToken is null)
            {
                if (prefix.Length > 0)
                {
                    _parts.Add(new Part(PartType.FixedText, _encode(prefix), modifier, "", ""));
                }

                return;
            }

            var segment = "[^" + EscapeRegexpString(_options.Delimiter) + "]+?";
            var regexp = regexpToken switch
            {
                null => segment,
                { Type: TokenType.Asterisk } => ".*",
                { } token => token.Value,
            };

            // Service Workers "verify router condition" rejects a pattern with regexp groups.
            var type = regexp == segment ? PartType.SegmentWildcard
                : regexp == ".*" ? PartType.FullWildcard
                : throw new PatternException();
            var name = nameToken?.Value ?? (_nextNumericName++).ToString(CultureInfo.InvariantCulture);
            if (!_names.Add(name))
            {
                throw new PatternException();
            }

            _parts.Add(new Part(type, "", modifier, _encode(prefix), _encode(suffix)));
        }
    }

    // URL Pattern "parse a constructor string".
    private sealed class ConstructorStringParser
    {
        private enum State
        {
            Init,
            Protocol,
            Authority,
            Username,
            Password,
            Hostname,
            Port,
            Pathname,
            Search,
            Hash,
            Done,
        }

        private readonly string _input;
        private readonly List<Token> _tokens;
        private readonly string?[] _result = new string?[ComponentCount];
        private int _componentStart;
        private int _index;
        private int _increment = 1;
        private int _groupDepth;
        private int _ipv6Depth;
        private bool _protocolIsSpecial;
        private State _state = State.Init;

        private ConstructorStringParser(string input)
        {
            _input = input;
            _tokens = Tokenize(input, strict: false);
        }

        public static string?[] Parse(string input)
        {
            var parser = new ConstructorStringParser(input);
            parser.Run();
            return parser._result;
        }

        private void Run()
        {
            while (_index < _tokens.Count)
            {
                _increment = 1;
                if (_tokens[_index].Type == TokenType.End)
                {
                    if (_state == State.Init)
                    {
                        Rewind();
                        if (IsHashPrefix())
                        {
                            ChangeState(State.Hash, 1);
                        }
                        else if (IsSearchPrefix())
                        {
                            ChangeState(State.Search, 1);
                        }
                        else
                        {
                            ChangeState(State.Pathname, 0);
                        }

                        _index += _increment;
                        continue;
                    }

                    if (_state == State.Authority)
                    {
                        RewindAndSetState(State.Hostname);
                        _index += _increment;
                        continue;
                    }

                    ChangeState(State.Done, 0);
                    break;
                }

                if (_tokens[_index].Type == TokenType.Open)
                {
                    _groupDepth++;
                    _index += _increment;
                    continue;
                }

                if (_groupDepth > 0)
                {
                    if (_tokens[_index].Type == TokenType.Close)
                    {
                        _groupDepth--;
                    }
                    else
                    {
                        _index += _increment;
                        continue;
                    }
                }

                Step();
                _index += _increment;
            }

            if (_result[Hostname] is not null && _result[Port] is null)
            {
                _result[Port] = "";
            }
        }

        private void Step()
        {
            switch (_state)
            {
                case State.Init:
                    if (IsNonSpecial(_index, ":"))
                    {
                        RewindAndSetState(State.Protocol);
                    }

                    break;
                case State.Protocol:
                    if (IsNonSpecial(_index, ":"))
                    {
                        _protocolIsSpecial = MatchesSpecialScheme(
                            Compile(ComponentString(), CanonicalizeProtocol, Options.Default));
                        if (IsNonSpecial(_index + 1, "/") && IsNonSpecial(_index + 2, "/"))
                        {
                            ChangeState(State.Authority, 3);
                        }
                        else
                        {
                            ChangeState(_protocolIsSpecial ? State.Authority : State.Pathname, 1);
                        }
                    }

                    break;
                case State.Authority:
                    if (IsNonSpecial(_index, "@"))
                    {
                        RewindAndSetState(State.Username);
                    }
                    else if (IsNonSpecial(_index, "/") || IsSearchPrefix() || IsHashPrefix())
                    {
                        RewindAndSetState(State.Hostname);
                    }

                    break;
                case State.Username:
                    if (IsNonSpecial(_index, ":"))
                    {
                        ChangeState(State.Password, 1);
                    }
                    else if (IsNonSpecial(_index, "@"))
                    {
                        ChangeState(State.Hostname, 1);
                    }

                    break;
                case State.Password:
                    if (IsNonSpecial(_index, "@"))
                    {
                        ChangeState(State.Hostname, 1);
                    }

                    break;
                case State.Hostname:
                    if (IsNonSpecial(_index, "["))
                    {
                        _ipv6Depth++;
                    }
                    else if (IsNonSpecial(_index, "]"))
                    {
                        _ipv6Depth--;
                    }
                    else if (IsNonSpecial(_index, ":") && _ipv6Depth == 0)
                    {
                        ChangeState(State.Port, 1);
                    }
                    else
                    {
                        LeaveAuthorityPart();
                    }

                    break;
                case State.Port:
                    LeaveAuthorityPart();
                    break;
                case State.Pathname:
                    if (IsSearchPrefix())
                    {
                        ChangeState(State.Search, 1);
                    }
                    else if (IsHashPrefix())
                    {
                        ChangeState(State.Hash, 1);
                    }

                    break;
                case State.Search:
                    if (IsHashPrefix())
                    {
                        ChangeState(State.Hash, 1);
                    }

                    break;
            }
        }

        private void LeaveAuthorityPart()
        {
            if (IsNonSpecial(_index, "/"))
            {
                ChangeState(State.Pathname, 0);
            }
            else if (IsSearchPrefix())
            {
                ChangeState(State.Search, 1);
            }
            else if (IsHashPrefix())
            {
                ChangeState(State.Hash, 1);
            }
        }

        private void Rewind()
        {
            _index = _componentStart;
            _increment = 0;
        }

        private void RewindAndSetState(State state)
        {
            Rewind();
            _state = state;
        }

        private void ChangeState(State next, int skip)
        {
            if (_state is not (State.Init or State.Authority or State.Done))
            {
                _result[ComponentOf(_state)] = ComponentString();
            }

            if (_state != State.Init && next != State.Done)
            {
                if (_state is State.Protocol or State.Authority or State.Username or State.Password
                    && next is State.Port or State.Pathname or State.Search or State.Hash)
                {
                    _result[Hostname] ??= "";
                }

                if (_state is State.Protocol or State.Authority or State.Username or State.Password or State.Hostname or State.Port
                    && next is State.Search or State.Hash)
                {
                    _result[Pathname] ??= _protocolIsSpecial ? "/" : "";
                }

                if (_state is State.Protocol or State.Authority or State.Username or State.Password or State.Hostname or State.Port
                    or State.Pathname && next is State.Hash)
                {
                    _result[Search] ??= "";
                }
            }

            _state = next;
            _index += skip;
            _componentStart = _index;
            _increment = 0;
        }

        private static int ComponentOf(State state) => state switch
        {
            State.Protocol => Protocol,
            State.Username => Username,
            State.Password => Password,
            State.Hostname => Hostname,
            State.Port => Port,
            State.Pathname => Pathname,
            State.Search => Search,
            _ => Hash,
        };

        private string ComponentString()
        {
            var start = SafeToken(_componentStart).Index;
            var end = SafeToken(_index).Index;
            return _input[start..end];
        }

        private Token SafeToken(int index) => index < _tokens.Count ? _tokens[index] : _tokens[^1];

        private bool IsNonSpecial(int index, string value)
        {
            var token = SafeToken(index);
            return token.Value == value && token.Type is TokenType.Char or TokenType.EscapedChar or TokenType.InvalidChar;
        }

        private bool IsSearchPrefix()
        {
            if (IsNonSpecial(_index, "?"))
            {
                return true;
            }

            if (_tokens[_index].Value != "?")
            {
                return false;
            }

            return _index == 0
                || SafeToken(_index - 1).Type is not (TokenType.Name or TokenType.Regexp or TokenType.Close or TokenType.Asterisk);
        }

        private bool IsHashPrefix() => IsNonSpecial(_index, "#");
    }
}
