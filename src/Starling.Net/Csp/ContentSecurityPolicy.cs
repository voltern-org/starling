// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;

namespace Starling.Net.Csp;

/// <summary>The directives Starling enforces. The parser ignores every other directive name.</summary>
public enum CspDirective
{
    ChildSrc = 1,
    ConnectSrc,
    DefaultSrc,
    FontSrc,
    FrameSrc,
    ImgSrc,
    ManifestSrc,
    MediaSrc,
    ObjectSrc,
    ScriptSrc,
    ScriptSrcElem,
    ScriptSrcAttr,
    StyleSrc,
    StyleSrcElem,
    StyleSrcAttr,
    WorkerSrc,
    BaseUri,
    FormAction,
    FrameAncestors,
    RequireTrustedTypesFor,
    TrustedTypes,
    Sandbox,
    Webrtc,
}

public enum CspDisposition
{
    Enforce = 1,
    Report,
}

/// <summary>Where a policy came from. A <c>meta</c> policy ignores <c>frame-ancestors</c>.</summary>
public enum CspSource
{
    Header = 1,
    Meta,
}

/// <summary>A source list. Holds the valid expressions in their order, at most
/// <see cref="ContentSecurityPolicy.MaxTokensPerDirective"/>.</summary>
public sealed class SourceList
{
    internal SourceList(IReadOnlyList<SourceExpression> expressions, int tokenCount)
    {
        Expressions = expressions;
        foreach (var expression in expressions)
        {
            switch (expression)
            {
                case SourceExpression.Keyword { Value: var keyword }:
                    _keywords |= 1 << (int)keyword;
                    break;
                case SourceExpression.Nonce or SourceExpression.Hash:
                    HasNonceOrHash = true;
                    break;
            }
        }

        // §6.7.2.7: a list whose only token is 'none' matches nothing; so does an empty list.
        IsNone = tokenCount == 0 || (tokenCount == 1 && Has(CspKeyword.None));
    }

    private readonly int _keywords;

    public IReadOnlyList<SourceExpression> Expressions { get; }

    /// <summary>True for an empty list or a list of only <c>'none'</c>.</summary>
    public bool IsNone { get; }

    public bool HasNonceOrHash { get; }

    public bool Has(CspKeyword keyword) => (_keywords & (1 << (int)keyword)) != 0;
}

/// <summary>The value of a <c>trusted-types</c> directive (Trusted Types §4.2.2).</summary>
/// <param name="PolicyNames">The tt-policy-name tokens.</param>
/// <param name="AnyName">True with a <c>*</c> token.</param>
/// <param name="AllowDuplicates">True with an <c>'allow-duplicates'</c> token.</param>
/// <param name="OnlyNone">True when the only token is <c>'none'</c>.</param>
public sealed record TrustedTypesDirective(FrozenSet<string> PolicyNames, bool AnyName, bool AllowDuplicates, bool OnlyNone);

/// <summary>
/// One parsed Content Security Policy (CSP Level 3 §2.2). Each directive name
/// appears at most once: the parser keeps the first.
/// </summary>
public sealed class ContentSecurityPolicy
{
    /// <summary>The most tokens one directive may have. A longer source list
    /// matches nothing, a longer <c>trusted-types</c> list allows no policy
    /// name, and a longer <c>require-trusted-types-for</c> requires Trusted Types.</summary>
    public const int MaxTokensPerDirective = 4096;

    private static readonly FrozenDictionary<string, CspDirective> Names = new Dictionary<string, CspDirective>(StringComparer.Ordinal)
    {
        ["child-src"] = CspDirective.ChildSrc,
        ["connect-src"] = CspDirective.ConnectSrc,
        ["default-src"] = CspDirective.DefaultSrc,
        ["font-src"] = CspDirective.FontSrc,
        ["frame-src"] = CspDirective.FrameSrc,
        ["img-src"] = CspDirective.ImgSrc,
        ["manifest-src"] = CspDirective.ManifestSrc,
        ["media-src"] = CspDirective.MediaSrc,
        ["object-src"] = CspDirective.ObjectSrc,
        ["script-src"] = CspDirective.ScriptSrc,
        ["script-src-elem"] = CspDirective.ScriptSrcElem,
        ["script-src-attr"] = CspDirective.ScriptSrcAttr,
        ["style-src"] = CspDirective.StyleSrc,
        ["style-src-elem"] = CspDirective.StyleSrcElem,
        ["style-src-attr"] = CspDirective.StyleSrcAttr,
        ["worker-src"] = CspDirective.WorkerSrc,
        ["base-uri"] = CspDirective.BaseUri,
        ["form-action"] = CspDirective.FormAction,
        ["frame-ancestors"] = CspDirective.FrameAncestors,
        ["require-trusted-types-for"] = CspDirective.RequireTrustedTypesFor,
        ["trusted-types"] = CspDirective.TrustedTypes,
        ["sandbox"] = CspDirective.Sandbox,
        ["webrtc"] = CspDirective.Webrtc,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private readonly SourceList?[] _sourceLists = new SourceList?[(int)CspDirective.Sandbox + 1];

    private ContentSecurityPolicy(string serialized, CspDisposition disposition, CspSource source)
    {
        Serialized = serialized;
        Disposition = disposition;
        Source = source;
    }

    /// <summary>The policy text as delivered, for <c>originalPolicy</c>.</summary>
    public string Serialized { get; }

    public CspDisposition Disposition { get; }

    public CspSource Source { get; }

    /// <summary>True when a <c>require-trusted-types-for</c> directive names <c>'script'</c>.</summary>
    public bool RequiresTrustedTypesForScript { get; private set; }

    /// <summary>The <c>trusted-types</c> directive, or null without one.</summary>
    public TrustedTypesDirective? TrustedTypes { get; private set; }

    /// <summary>The value of the <c>sandbox</c> directive, which HTML parses
    /// into sandboxing flags, or null without one.</summary>
    public string? Sandbox { get; private set; }

    /// <summary>CSP §6.2.1.1 "webrtc pre-connect check": false when the policy has a <c>webrtc</c>
    /// directive whose value is not the single item <c>'allow'</c>. True without the directive.</summary>
    public bool AllowsWebRtc { get; private set; } = true;

    /// <summary>True when the policy has no directive Starling enforces.</summary>
    public bool IsEmpty { get; private set; } = true;

    /// <summary>The source list of a source-list directive, or null when the policy lacks it.</summary>
    public SourceList? SourceListOf(CspDirective directive) => _sourceLists[(int)directive];

    /// <summary>CSP §2.2.1 "parse a serialized CSP". Linear in the length of
    /// <paramref name="serialized"/>. A <c>meta</c> policy drops
    /// <c>frame-ancestors</c>, as HTML's Content Security Policy pragma requires.</summary>
    public static ContentSecurityPolicy Parse(string serialized, CspDisposition disposition, CspSource source)
    {
        ArgumentNullException.ThrowIfNull(serialized);
        var policy = new ContentSecurityPolicy(serialized.AsSpan().Trim(AsciiWhitespace).ToString(), disposition, source);
        var seen = 0L;
        var text = serialized.AsSpan();
        while (true)
        {
            var semicolon = text.IndexOf(';');
            var token = (semicolon < 0 ? text : text[..semicolon]).Trim(AsciiWhitespace);
            if (!token.IsEmpty && System.Text.Ascii.IsValid(token))
            {
                var nameEnd = token.IndexOfAny(AsciiWhitespace);
                var name = nameEnd < 0 ? token : token[..nameEnd];
                if (LookUp(name) is { } directive && (seen & (1L << (int)directive)) == 0)
                {
                    seen |= 1L << (int)directive;
                    // HTML ignores frame-ancestors and sandbox in a meta policy.
                    if (!(directive is CspDirective.FrameAncestors or CspDirective.Sandbox && source == CspSource.Meta))
                    {
                        policy.Add(directive, nameEnd < 0 ? [] : token[nameEnd..]);
                    }
                }
            }

            if (semicolon < 0)
            {
                break;
            }

            text = text[(semicolon + 1)..];
        }

        return policy;
    }

    private const string AsciiWhitespace = "\t\n\f\r ";

    private static CspDirective? LookUp(ReadOnlySpan<char> name)
    {
        if (name.Length > 32)
        {
            return null;
        }

        Span<char> lower = stackalloc char[name.Length];
        System.Text.Ascii.ToLower(name, lower, out _);
        return Names.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(lower, out var directive) ? directive : null;
    }

    private void Add(CspDirective directive, ReadOnlySpan<char> value)
    {
        IsEmpty = false;
        switch (directive)
        {
            case CspDirective.RequireTrustedTypesFor:
                var groups = Tokens(value);
                if (groups is null)
                {
                    RequiresTrustedTypesForScript = true;
                    break;
                }

                foreach (var range in groups)
                {
                    if (value[range].Equals("'script'", StringComparison.OrdinalIgnoreCase))
                    {
                        RequiresTrustedTypesForScript = true;
                    }
                }

                break;
            case CspDirective.TrustedTypes:
                TrustedTypes = ParseTrustedTypes(value);
                break;
            case CspDirective.Sandbox:
                Sandbox = value.Trim(AsciiWhitespace).ToString();
                break;
            case CspDirective.Webrtc:
                AllowsWebRtc = Tokens(value) is [var only] && value[only].Equals("'allow'", StringComparison.OrdinalIgnoreCase);
                break;
            default:
                var expressions = new List<SourceExpression>();
                var tokens = Tokens(value);
                if (tokens is null)
                {
                    _sourceLists[(int)directive] = new SourceList([], 0);
                    break;
                }

                var count = 0;
                foreach (var range in tokens)
                {
                    count++;
                    if (SourceExpression.Parse(value[range].ToString()) is { } expression)
                    {
                        expressions.Add(expression);
                    }
                }

                _sourceLists[(int)directive] = new SourceList(expressions, count);
                break;
        }
    }

    private static TrustedTypesDirective ParseTrustedTypes(ReadOnlySpan<char> value)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var anyName = false;
        var allowDuplicates = false;
        var none = false;
        var count = 0;
        var tokens = Tokens(value);
        if (tokens is null)
        {
            return new TrustedTypesDirective(FrozenSet<string>.Empty, false, false, false);
        }

        foreach (var range in tokens)
        {
            count++;
            var token = value[range];
            if (token is "*")
            {
                anyName = true;
            }
            else if (token.Equals("'allow-duplicates'", StringComparison.OrdinalIgnoreCase))
            {
                allowDuplicates = true;
            }
            else if (token.Equals("'none'", StringComparison.OrdinalIgnoreCase))
            {
                none = true;
            }
            else if (IsPolicyName(token))
            {
                names.Add(token.ToString());
            }
        }

        return new TrustedTypesDirective(names.ToFrozenSet(StringComparer.Ordinal), anyName, allowDuplicates, none && count == 1);
    }

    // tt-policy-name = 1*( ALPHA / DIGIT / "-" / "#" / "=" / "_" / "/" / "@" / "." / "%")
    private static bool IsPolicyName(ReadOnlySpan<char> token)
    {
        foreach (var c in token)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '#' or '=' or '_' or '/' or '@' or '.' or '%'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The ranges of the whitespace-separated tokens of <paramref name="value"/>,
    /// or null when there are more than <see cref="MaxTokensPerDirective"/>.</summary>
    private static List<Range>? Tokens(ReadOnlySpan<char> value)
    {
        var tokens = new List<Range>();
        var i = 0;
        while (i < value.Length)
        {
            while (i < value.Length && AsciiWhitespace.Contains(value[i]))
            {
                i++;
            }

            var start = i;
            while (i < value.Length && !AsciiWhitespace.Contains(value[i]))
            {
                i++;
            }

            if (i > start)
            {
                if (tokens.Count == MaxTokensPerDirective)
                {
                    return null;
                }

                tokens.Add(start..i);
            }
        }

        return tokens;
    }
}
