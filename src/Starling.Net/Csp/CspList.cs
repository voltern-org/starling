// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Origin = global::Starling.Url.Origin;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Net.Csp;

/// <summary>The destination of a request (Fetch §2.2.5), for the destinations Starling fetches.</summary>
public enum RequestDestination
{
    /// <summary>The empty string: <c>fetch()</c>, XHR, EventSource, WebSocket.</summary>
    Empty = 1,
    Audio,
    Embed,
    Font,
    Frame,
    IFrame,
    Image,
    Manifest,
    Object,
    Script,
    SharedWorker,
    Style,
    Track,
    Video,
    Worker,

    /// <summary>A top-level document. No fetch directive governs it.</summary>
    Document,

    /// <summary>A JSON module script. <c>connect-src</c> governs it.</summary>
    Json,
    Text,
}

/// <summary>A request's parser metadata (Fetch §2.2.5).</summary>
public enum ParserMetadata
{
    None = 1,
    ParserInserted,
    NotParserInserted,
}

/// <summary>Fetch §2.2.5 metadata for CSP and Resource Timing.</summary>
/// <param name="Destination">The destination, which selects the governing directive.</param>
/// <param name="CryptographicNonce">The initiating element's nonce, or empty.</param>
/// <param name="Parser">Whether the HTML parser inserted the initiating element.</param>
public readonly record struct RequestMetadata(RequestDestination Destination, string CryptographicNonce, ParserMetadata Parser)
{
    /// <summary>An element can initiate requests with several different destinations.</summary>
    public string? InitiatorType { get; init; }

    internal string? IntegrityMetadata { get; init; }

    public bool RenderBlocking { get; init; }

    /// <summary>A request from a script API, such as <c>fetch()</c>: no element starts it.</summary>
    public static RequestMetadata ScriptApi(RequestDestination destination) => new(destination, "", ParserMetadata.None);
}

/// <summary>The kind of an inline check (CSP §4.2.3).</summary>
public enum InlineCheckType
{
    Script = 1,
    ScriptAttribute,
    Style,
    StyleAttribute,
    Navigation,
}

/// <summary>The origin <c>'self'</c> matches against (CSP §2.2 "self-origin").</summary>
/// <param name="Origin">The origin.</param>
/// <param name="Url">The URL the origin came from, for its scheme, host and port. Null for an opaque origin.</param>
public sealed record CspSelfOrigin(Origin Origin, StarlingUrl? Url)
{
    public static CspSelfOrigin Of(Origin origin, StarlingUrl url)
    {
        ArgumentNullException.ThrowIfNull(origin);
        return new CspSelfOrigin(origin, origin.IsOpaque ? null : url);
    }
}

/// <summary>The element facts an inline check reads (CSP §6.7.3).</summary>
/// <param name="Nonce">The element's nonce, or null when it is not nonceable.</param>
public readonly record struct InlineElement(string? Nonce)
{
    /// <summary>For checks with no element: attributes, <c>javascript:</c> URLs.</summary>
    public static InlineElement None => new(null);
}

/// <summary>The outcome of a check: whether an enforced policy blocks, and
/// every violation to report, report-only ones included.</summary>
public readonly record struct CspVerdict(bool Blocked, ImmutableArray<CspViolation> Violations)
{
    public static CspVerdict Allowed => new(false, []);
}

/// <summary>
/// A CSP list (CSP §2.2): the policies of one document or worker and its
/// self-origin. Policies are added as headers and <c>meta</c> elements
/// deliver them. Reads are lock-free, so fetches on other threads see a
/// complete list.
/// </summary>
public sealed class CspList
{
    /// <summary>The network error message of a request that a policy blocked.</summary>
    public const string BlockedMessage = "Content Security Policy blocked the request.";

    private ImmutableArray<ContentSecurityPolicy> _policies;

    public CspList(CspSelfOrigin selfOrigin, IEnumerable<ContentSecurityPolicy> policies)
    {
        ArgumentNullException.ThrowIfNull(selfOrigin);
        SelfOrigin = selfOrigin;
        _policies = [.. policies];
    }

    public CspSelfOrigin SelfOrigin { get; }

    public ImmutableArray<ContentSecurityPolicy> Policies => _policies;

    /// <summary>True when no policy applies, so every check allows.</summary>
    public bool IsEmpty => _policies.IsEmpty;

    // A snapshot reports through the list it was taken from.
    private CspList? _reportsThrough;

    /// <summary>Runs for each violation of a request check, on the fetching
    /// thread. The owner of the list sets it and fires the
    /// <c>securitypolicyviolation</c> event from its event loop.</summary>
    public Action<CspViolation>? RequestViolationSink
    {
        get => _reportsThrough is { } owner ? owner.RequestViolationSink : field;
        set;
    }

    /// <summary>A new list with the same policies, as a document or worker
    /// inherits a copy of its creator's policy container.</summary>
    public CspList Clone() => new(SelfOrigin, _policies);

    /// <summary>A fixed copy of the current policies that reports through this list.</summary>
    public CspList Snapshot() => new(SelfOrigin, _policies) { _reportsThrough = this };

    /// <summary>Enforces or monitors <paramref name="policy"/> from now on.</summary>
    public void Add(ContentSecurityPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ImmutableInterlocked.Update(ref _policies, static (list, added) => list.Add(added), policy);
    }

    /// <summary>CSP §2.2.2 "parse a response's Content Security Policies".</summary>
    public static CspList FromResponse(HttpHeaders headers, CspSelfOrigin selfOrigin) => new(selfOrigin, PoliciesOf(headers));

    /// <summary>The policies of a response's <c>Content-Security-Policy</c> and
    /// <c>Content-Security-Policy-Report-Only</c> headers, in that order.</summary>
    public static ImmutableArray<ContentSecurityPolicy> PoliciesOf(HttpHeaders headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var policies = new List<ContentSecurityPolicy>();
        AddPolicies(policies, headers, "Content-Security-Policy", CspDisposition.Enforce);
        AddPolicies(policies, headers, "Content-Security-Policy-Report-Only", CspDisposition.Report);
        return [.. policies];
    }

    private static void AddPolicies(List<ContentSecurityPolicy> policies, HttpHeaders headers, string name, CspDisposition disposition)
    {
        var values = FetchHeaderRules.ListValues(headers, name);
        while (values.MoveNext())
        {
            var policy = ContentSecurityPolicy.Parse(values.CurrentString, disposition, CspSource.Header);
            if (!policy.IsEmpty)
            {
                policies.Add(policy);
            }
        }
    }

    /// <summary>CSP §4.1.2 "should request be blocked by Content Security
    /// Policy?" for one hop, with report-only policies monitored as §4.1.1
    /// does. Violations go to <see cref="RequestViolationSink"/>.</summary>
    /// <param name="request">The request. Its URL is the violation's resource.</param>
    /// <param name="current">The URL of this hop.</param>
    /// <param name="redirectCount">How many redirects led to <paramref name="current"/>.</param>
    public bool BlocksRequest(NetworkRequest request, StarlingUrl current, int redirectCount)
    {
        ArgumentNullException.ThrowIfNull(request);
        return BlocksRequest(request.Metadata, request.Integrity, request.Url, current, redirectCount);
    }

    /// <summary>The check of <see cref="BlocksRequest(NetworkRequest, StarlingUrl, int)"/>
    /// for a response a cache already holds, or a URL answered without a network request.</summary>
    /// <param name="metadata">The request's metadata.</param>
    /// <param name="integrity">The request's integrity metadata, or empty.</param>
    /// <param name="requestUrl">The request's URL, the violation's resource.</param>
    /// <param name="current">The URL of this hop.</param>
    /// <param name="redirectCount">How many redirects led to <paramref name="current"/>.</param>
    public bool BlocksRequest(RequestMetadata metadata, string integrity, StarlingUrl requestUrl, StarlingUrl current, int redirectCount)
    {
        ArgumentNullException.ThrowIfNull(integrity);
        ArgumentNullException.ThrowIfNull(requestUrl);
        ArgumentNullException.ThrowIfNull(current);
        var policies = _policies;
        // CSP §6.8.1: a document request has no effective directive.
        if (policies.IsEmpty || metadata.Destination == RequestDestination.Document)
        {
            return false;
        }

        var directive = EffectiveDirectiveFor(metadata.Destination);
        var blocked = false;
        foreach (var policy in policies)
        {
            if (!Violates(policy, metadata, integrity, directive, current, redirectCount))
            {
                continue;
            }

            RequestViolationSink?.Invoke(new CspViolation(policy, NameOf(directive), new CspResource.Url(requestUrl)));
            blocked |= policy.Disposition == CspDisposition.Enforce;
        }

        return blocked;
    }

    private bool Violates(ContentSecurityPolicy policy, RequestMetadata request, string integrity, CspDirective effective, StarlingUrl current, int redirectCount)
    {
        if (SourceListFor(policy, effective) is not var (supplier, list))
        {
            return false;
        }

        // §6.7.1.1 applies through script-src-elem and script-src only; worker-src and child-src match URLs alone.
        if (IsScriptLike(request.Destination) && (effective == CspDirective.ScriptSrcElem || supplier == CspDirective.ScriptSrc))
        {
            if (NonceMatches(request.CryptographicNonce, list) || IntegrityMatches(integrity, list))
            {
                return false;
            }

            if (list.Has(CspKeyword.StrictDynamic))
            {
                return request.Parser == ParserMetadata.ParserInserted;
            }
        }
        else if (effective == CspDirective.StyleSrcElem && NonceMatches(request.CryptographicNonce, list))
        {
            return false;
        }

        return !UrlMatches(current, list, redirectCount);
    }

    /// <summary>CSP §6.8.3 and §6.8.4: the first directive of the fallback
    /// list that <paramref name="policy"/> has, and its source list.</summary>
    private static (CspDirective Supplier, SourceList List)? SourceListFor(ContentSecurityPolicy policy, CspDirective effective)
    {
        foreach (var candidate in FallbackList(effective))
        {
            if (policy.SourceListOf(candidate) is { } list)
            {
                return (candidate, list);
            }
        }

        return null;
    }

    private static ReadOnlySpan<CspDirective> FallbackList(CspDirective effective) => effective switch
    {
        CspDirective.ScriptSrcElem => [CspDirective.ScriptSrcElem, CspDirective.ScriptSrc, CspDirective.DefaultSrc],
        CspDirective.ScriptSrcAttr => [CspDirective.ScriptSrcAttr, CspDirective.ScriptSrc, CspDirective.DefaultSrc],
        CspDirective.StyleSrcElem => [CspDirective.StyleSrcElem, CspDirective.StyleSrc, CspDirective.DefaultSrc],
        CspDirective.StyleSrcAttr => [CspDirective.StyleSrcAttr, CspDirective.StyleSrc, CspDirective.DefaultSrc],
        CspDirective.WorkerSrc => [CspDirective.WorkerSrc, CspDirective.ChildSrc, CspDirective.ScriptSrc, CspDirective.DefaultSrc],
        CspDirective.FrameSrc => [CspDirective.FrameSrc, CspDirective.ChildSrc, CspDirective.DefaultSrc],
        CspDirective.ScriptSrc => [CspDirective.ScriptSrc, CspDirective.DefaultSrc],
        CspDirective.ConnectSrc or CspDirective.ManifestSrc or CspDirective.ObjectSrc or CspDirective.MediaSrc
            or CspDirective.FontSrc or CspDirective.ImgSrc => effective switch
            {
                CspDirective.ConnectSrc => [CspDirective.ConnectSrc, CspDirective.DefaultSrc],
                CspDirective.ManifestSrc => [CspDirective.ManifestSrc, CspDirective.DefaultSrc],
                CspDirective.ObjectSrc => [CspDirective.ObjectSrc, CspDirective.DefaultSrc],
                CspDirective.MediaSrc => [CspDirective.MediaSrc, CspDirective.DefaultSrc],
                CspDirective.FontSrc => [CspDirective.FontSrc, CspDirective.DefaultSrc],
                _ => [CspDirective.ImgSrc, CspDirective.DefaultSrc],
            },
        _ => [],
    };

    /// <summary>CSP §6.8.1 "get the effective directive for request".</summary>
    public static CspDirective EffectiveDirectiveFor(RequestDestination destination) => destination switch
    {
        RequestDestination.Manifest => CspDirective.ManifestSrc,
        RequestDestination.Object or RequestDestination.Embed => CspDirective.ObjectSrc,
        RequestDestination.Frame or RequestDestination.IFrame => CspDirective.FrameSrc,
        RequestDestination.Audio or RequestDestination.Track or RequestDestination.Video => CspDirective.MediaSrc,
        RequestDestination.Font => CspDirective.FontSrc,
        RequestDestination.Image => CspDirective.ImgSrc,
        RequestDestination.Style => CspDirective.StyleSrcElem,
        RequestDestination.Script => CspDirective.ScriptSrcElem,
        RequestDestination.SharedWorker or RequestDestination.Worker => CspDirective.WorkerSrc,
        _ => CspDirective.ConnectSrc,
    };

    private static bool IsScriptLike(RequestDestination destination) =>
        destination is RequestDestination.Script or RequestDestination.Worker or RequestDestination.SharedWorker;

    /// <summary>The directive name as it appears in a policy.</summary>
    public static string NameOf(CspDirective directive) => directive switch
    {
        CspDirective.ChildSrc => "child-src",
        CspDirective.ConnectSrc => "connect-src",
        CspDirective.DefaultSrc => "default-src",
        CspDirective.FontSrc => "font-src",
        CspDirective.FrameSrc => "frame-src",
        CspDirective.ImgSrc => "img-src",
        CspDirective.ManifestSrc => "manifest-src",
        CspDirective.MediaSrc => "media-src",
        CspDirective.ObjectSrc => "object-src",
        CspDirective.ScriptSrc => "script-src",
        CspDirective.ScriptSrcElem => "script-src-elem",
        CspDirective.ScriptSrcAttr => "script-src-attr",
        CspDirective.StyleSrc => "style-src",
        CspDirective.StyleSrcElem => "style-src-elem",
        CspDirective.StyleSrcAttr => "style-src-attr",
        CspDirective.WorkerSrc => "worker-src",
        CspDirective.BaseUri => "base-uri",
        CspDirective.FormAction => "form-action",
        CspDirective.FrameAncestors => "frame-ancestors",
        CspDirective.RequireTrustedTypesFor => "require-trusted-types-for",
        CspDirective.Sandbox => "sandbox",
        CspDirective.Webrtc => "webrtc",
        _ => "trusted-types",
    };

    /// <summary>CSP §4.2.3 "should element's inline type behavior be blocked
    /// by Content Security Policy?". The caller reports the violations at the element.</summary>
    /// <param name="type">The kind of inline content.</param>
    /// <param name="element">The element facts the nonce and <c>'strict-dynamic'</c> checks read.</param>
    /// <param name="source">The script or style text, or the <c>javascript:</c> URL.</param>
    public CspVerdict CheckInline(InlineCheckType type, InlineElement element, string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var policies = _policies;
        if (policies.IsEmpty)
        {
            return CspVerdict.Allowed;
        }

        var effective = type switch
        {
            InlineCheckType.ScriptAttribute => CspDirective.ScriptSrcAttr,
            InlineCheckType.Style => CspDirective.StyleSrcElem,
            InlineCheckType.StyleAttribute => CspDirective.StyleSrcAttr,
            _ => CspDirective.ScriptSrcElem,
        };
        var blocked = false;
        var violations = ImmutableArray.CreateBuilder<CspViolation>(0);
        foreach (var policy in policies)
        {
            if (SourceListFor(policy, effective) is not var (_, list) || ElementMatches(element, list, type, source))
            {
                continue;
            }

            violations.Add(new CspViolation(policy, NameOf(effective), new CspResource.Inline())
            {
                Sample = list.Has(CspKeyword.ReportSample) ? Sample(source) : "",
            });
            blocked |= policy.Disposition == CspDisposition.Enforce;
        }

        return new CspVerdict(blocked, violations.ToImmutable());
    }

    /// <summary>CSP §4.4.1 "EnsureCSPDoesNotBlockStringCompilation", CSP part:
    /// whether the <c>script-src</c> (or <c>default-src</c>) of each policy
    /// allows <c>'unsafe-eval'</c>, or <c>'trusted-types-eval'</c> while an
    /// enforced policy requires Trusted Types.</summary>
    /// <param name="source">The code, for the sample.</param>
    public CspVerdict CheckEval(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var policies = _policies;
        if (policies.IsEmpty)
        {
            return CspVerdict.Allowed;
        }

        var blocked = false;
        var violations = ImmutableArray.CreateBuilder<CspViolation>(0);
        // 'trusted-types-eval' allows only where an enforced policy requires Trusted Types.
        var trustedTypesEnforced = RequiresTrustedTypes(includeReportOnly: false);
        foreach (var policy in policies)
        {
            var list = policy.SourceListOf(CspDirective.ScriptSrc) ?? policy.SourceListOf(CspDirective.DefaultSrc);
            if (list is null || list.Has(CspKeyword.UnsafeEval) || (trustedTypesEnforced && list.Has(CspKeyword.TrustedTypesEval)))
            {
                continue;
            }

            violations.Add(new CspViolation(policy, "script-src", new CspResource.Eval())
            {
                Sample = list.Has(CspKeyword.ReportSample) ? Sample(source) : "",
            });
            blocked |= policy.Disposition == CspDisposition.Enforce;
        }

        return new CspVerdict(blocked, violations.ToImmutable());
    }

    /// <summary>CSP §4.5.1 "EnsureCSPDoesNotBlockWasmByteCompilation": whether
    /// the <c>script-src</c> (or <c>default-src</c>) of each policy allows
    /// <c>'unsafe-eval'</c> or <c>'wasm-unsafe-eval'</c>.</summary>
    public CspVerdict CheckWasm()
    {
        var policies = _policies;
        if (policies.IsEmpty)
        {
            return CspVerdict.Allowed;
        }

        var blocked = false;
        var violations = ImmutableArray.CreateBuilder<CspViolation>(0);
        foreach (var policy in policies)
        {
            var list = policy.SourceListOf(CspDirective.ScriptSrc) ?? policy.SourceListOf(CspDirective.DefaultSrc);
            if (list is null || list.Has(CspKeyword.UnsafeEval) || list.Has(CspKeyword.WasmUnsafeEval))
            {
                continue;
            }

            violations.Add(new CspViolation(policy, "script-src", new CspResource.WasmEval()));
            blocked |= policy.Disposition == CspDisposition.Enforce;
        }

        return new CspVerdict(blocked, violations.ToImmutable());
    }

    /// <summary>CSP §4.3.1 "Should RTC connections be blocked for global?". Report-only
    /// policies report violations without blocking.</summary>
    public CspVerdict CheckWebRtc()
    {
        var blocked = false;
        var violations = ImmutableArray.CreateBuilder<CspViolation>(0);
        foreach (var policy in _policies)
        {
            if (policy.AllowsWebRtc)
            {
                continue;
            }

            violations.Add(new CspViolation(policy, "webrtc", new CspResource.WebRtc()));
            blocked |= policy.Disposition == CspDisposition.Enforce;
        }

        return new CspVerdict(blocked, violations.ToImmutable());
    }

    /// <summary>A check of <paramref name="url"/> against one document
    /// directive with no fallback, such as <c>base-uri</c> (§6.3.1.1) and
    /// <c>form-action</c> (§6.4.1.1).</summary>
    /// <param name="directive">The directive.</param>
    /// <param name="url">The URL to match.</param>
    /// <param name="resource">The violation's resource.</param>
    public CspVerdict CheckDocumentDirective(CspDirective directive, StarlingUrl url, CspResource resource)
    {
        ArgumentNullException.ThrowIfNull(url);
        var policies = _policies;
        if (policies.IsEmpty)
        {
            return CspVerdict.Allowed;
        }

        var blocked = false;
        var violations = ImmutableArray.CreateBuilder<CspViolation>(0);
        foreach (var policy in policies)
        {
            if (policy.SourceListOf(directive) is not { } list || UrlMatches(url, list, redirectCount: 0))
            {
                continue;
            }

            violations.Add(new CspViolation(policy, NameOf(directive), resource));
            blocked |= policy.Disposition == CspDisposition.Enforce;
        }

        return new CspVerdict(blocked, violations.ToImmutable());
    }

    /// <summary>Trusted Types §4.2.3 "Should Trusted Type policy creation be
    /// blocked by Content Security Policy?".</summary>
    /// <param name="policyName">The name passed to <c>createPolicy</c>.</param>
    /// <param name="createdPolicyNames">The names of the policies the global already created.</param>
    public CspVerdict CheckTrustedTypePolicy(string policyName, IReadOnlySet<string> createdPolicyNames)
    {
        ArgumentNullException.ThrowIfNull(policyName);
        ArgumentNullException.ThrowIfNull(createdPolicyNames);
        var policies = _policies;
        if (policies.IsEmpty)
        {
            return CspVerdict.Allowed;
        }

        var blocked = false;
        var violations = ImmutableArray.CreateBuilder<CspViolation>(0);
        foreach (var policy in policies)
        {
            if (policy.TrustedTypes is not { } directive)
            {
                continue;
            }

            var duplicate = createdPolicyNames.Contains(policyName) && !directive.AllowDuplicates;
            var unlisted = !directive.AnyName && !directive.PolicyNames.Contains(policyName);
            if (!duplicate && !unlisted)
            {
                continue;
            }

            violations.Add(new CspViolation(policy, "trusted-types", new CspResource.TrustedTypesPolicy())
            {
                Sample = Sample(policyName),
            });
            blocked |= policy.Disposition == CspDisposition.Enforce;
        }

        return new CspVerdict(blocked, violations.ToImmutable());
    }

    /// <summary>Trusted Types §4.2.4 "Does sink type require trusted types?" for
    /// the <c>'script'</c> sink group, the only group the directive defines.</summary>
    /// <param name="includeReportOnly">Whether a report-only policy counts.</param>
    public bool RequiresTrustedTypes(bool includeReportOnly)
    {
        foreach (var policy in _policies)
        {
            if (policy.RequiresTrustedTypesForScript && (includeReportOnly || policy.Disposition == CspDisposition.Enforce))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Trusted Types §4.2.5 "Should sink type mismatch violation be
    /// blocked by Content Security Policy?" for the <c>'script'</c> sink group.</summary>
    /// <param name="sink">The sink name, such as <c>Element innerHTML</c>.</param>
    /// <param name="source">The string the sink refused, for the sample.</param>
    public CspVerdict CheckTrustedTypesSink(string sink, string source)
    {
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(source);
        var policies = _policies;
        if (policies.IsEmpty)
        {
            return CspVerdict.Allowed;
        }

        var sample = sink == "Function" ? WithoutFunctionPrefix(source) : source.AsSpan();
        var blocked = false;
        var violations = ImmutableArray.CreateBuilder<CspViolation>(0);
        foreach (var policy in policies)
        {
            if (!policy.RequiresTrustedTypesForScript)
            {
                continue;
            }

            violations.Add(new CspViolation(policy, "require-trusted-types-for", new CspResource.TrustedTypesSink())
            {
                Sample = string.Concat(sink, "|", sample.Length <= 40 ? sample : sample[..40]),
            });
            blocked |= policy.Disposition == CspDisposition.Enforce;
        }

        return new CspVerdict(blocked, violations.ToImmutable());
    }

    // The code of a dynamic function starts with its own header, which the sample drops.
    private static ReadOnlySpan<char> WithoutFunctionPrefix(string source)
    {
        foreach (var prefix in (ReadOnlySpan<string>)["function anonymous", "async function anonymous", "function* anonymous", "async function* anonymous"])
        {
            if (source.StartsWith(prefix, StringComparison.Ordinal))
            {
                return source.AsSpan(prefix.Length);
            }
        }

        return source;
    }

    /// <summary>The first 40 UTF-16 code units of <paramref name="source"/>.</summary>
    public static string Sample(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.Length <= 40 ? source : source[..40];
    }

    /// <summary>CSP §6.7.2.7 "does url match source list in origin with redirect count?".</summary>
    public bool UrlMatches(StarlingUrl url, SourceList list, int redirectCount)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(list);
        if (list.IsNone)
        {
            return false;
        }

        foreach (var expression in list.Expressions)
        {
            if (ExpressionMatches(url, expression, redirectCount))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>CSP §6.7.2.8 "does url match expression in origin with redirect count?".</summary>
    private bool ExpressionMatches(StarlingUrl url, SourceExpression expression, int redirectCount)
    {
        var self = SelfOrigin.Url;
        switch (expression)
        {
            case SourceExpression.Wildcard:
                return IsHttpScheme(url.Scheme) || (self is not null && string.Equals(url.Scheme, self.Scheme, StringComparison.OrdinalIgnoreCase));
            case SourceExpression.SchemeSource scheme:
                return SchemePartMatches(scheme.Scheme, url.Scheme);
            case SourceExpression.HostSource host:
                if (host.Scheme is { } scheme2 && !SchemePartMatches(scheme2, url.Scheme))
                {
                    return false;
                }

                if (url.Host is null)
                {
                    return false;
                }

                if (host.Scheme is null && (self is null || !SchemePartMatches(self.Scheme, url.Scheme)))
                {
                    return false;
                }

                if (!HostPartMatches(host.Host, url) || !PortPartMatches(host.Port, url))
                {
                    return false;
                }

                return host.Path is not { Length: > 0 } path || redirectCount != 0 || PathPartMatches(path, PathOf(url));
            case SourceExpression.Keyword { Value: CspKeyword.Self }:
                if (url.IsBlob)
                {
                    return false;
                }

                if (Origin.Of(url) == SelfOrigin.Origin)
                {
                    return true;
                }

                return self is not null
                    && string.Equals(self.Host, url.Host, StringComparison.Ordinal)
                    && (self.Port == url.Port || ((self.Port ?? self.DefaultPort) == self.DefaultPort && (url.Port ?? url.DefaultPort) == url.DefaultPort))
                    && (url.Scheme is "https" or "wss" || (self.Scheme == "http" && url.Scheme is "http" or "ws"));
            default:
                return false;
        }
    }

    private static bool IsHttpScheme(string scheme) =>
        scheme.Equals("http", StringComparison.OrdinalIgnoreCase) || scheme.Equals("https", StringComparison.OrdinalIgnoreCase);

    /// <summary>CSP §6.7.2.9 "scheme-part matching".</summary>
    private static bool SchemePartMatches(string a, string b)
    {
        if (a.Equals(b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var bLower = b.ToLowerInvariant();
        return a.ToLowerInvariant() switch
        {
            "http" => bLower == "https",
            "ws" => bLower is "wss" or "http" or "https",
            "wss" => bLower == "https",
            _ => false,
        };
    }

    /// <summary>CSP §6.7.2.10 "host-part matching", which matches only
    /// domains. As browsers do, an IPv4 address also matches a host-part that
    /// names the same address, and no wildcard. An IPv6 address cannot be
    /// written in a host-part, so it matches none.</summary>
    private static bool HostPartMatches(HostPattern pattern, StarlingUrl url)
    {
        var host = url.Host!;
        if (!IsDomain(url))
        {
            return IsIPv4(url) && pattern is HostPattern.Exact exactAddress && host == exactAddress.Host;
        }

        return pattern switch
        {
            HostPattern.AnyHost => true,
            HostPattern.Subdomains subdomains => host.EndsWith(subdomains.Suffix, StringComparison.OrdinalIgnoreCase),
            HostPattern.Exact exact => host.Equals(exact.Host, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    // The URL parser serializes an IPv4 host in dotted-decimal form.
    private static bool IsIPv4(StarlingUrl url) =>
        url.IsSpecial && url.Host is { Length: > 0 } host && host[0] != '[' && !IsDomain(url);

    // A special URL's host is a domain unless it is an IP address. Other URLs have opaque hosts.
    private static bool IsDomain(StarlingUrl url)
    {
        var host = url.Host!;
        if (!url.IsSpecial || host.Length == 0 || host[0] == '[')
        {
            return false;
        }

        foreach (var c in host)
        {
            if (!char.IsAsciiDigit(c) && c != '.')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>CSP §6.7.2.11 "port-part matching".</summary>
    private static bool PortPartMatches(PortPattern pattern, StarlingUrl url) => pattern switch
    {
        PortPattern.AnyPort => true,
        PortPattern.Number number => number.Port == url.Port || (url.Port is null && number.Port == url.DefaultPort),
        _ => url.Port is null,
    };

    private static string PathOf(StarlingUrl url) => url.Path;

    /// <summary>CSP §6.7.2.12 "path-part matching".</summary>
    private static bool PathPartMatches(string a, string b)
    {
        if (a == "/" && b.Length == 0)
        {
            return true;
        }

        var exact = a[^1] != '/';
        var listA = a.Split('/');
        var listB = b.Split('/');
        if (listA.Length > listB.Length || (exact && listA.Length != listB.Length))
        {
            return false;
        }

        var count = exact ? listA.Length : listA.Length - 1;
        for (var i = 0; i < count; i++)
        {
            if (Uri.UnescapeDataString(listA[i]) != Uri.UnescapeDataString(listB[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>CSP §6.7.2.3 "does nonce match source list?".</summary>
    private static bool NonceMatches(string nonce, SourceList list)
    {
        if (nonce.Length == 0)
        {
            return false;
        }

        foreach (var expression in list.Expressions)
        {
            if (expression is SourceExpression.Nonce n && n.Value == nonce)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>CSP §6.7.2.4 "does integrity metadata match source list?".</summary>
    private static bool IntegrityMatches(string integrity, SourceList list)
    {
        if (!list.HasNonceOrHash || integrity.Length == 0)
        {
            return false;
        }

        var any = false;
        foreach (var token in integrity.Split([' ', '\t', '\n', '\f', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var dash = token.IndexOf('-', StringComparison.Ordinal);
            if (dash <= 0)
            {
                continue;
            }

            CspHashAlgorithm? algorithm = token[..dash].ToLowerInvariant() switch
            {
                "sha256" => CspHashAlgorithm.Sha256,
                "sha384" => CspHashAlgorithm.Sha384,
                "sha512" => CspHashAlgorithm.Sha512,
                _ => null,
            };
            if (algorithm is null)
            {
                continue;
            }

            var question = token.IndexOf('?', StringComparison.Ordinal);
            var value = (question < 0 ? token[(dash + 1)..] : token[(dash + 1)..question]).Replace('-', '+').Replace('_', '/');
            any = true;
            var found = false;
            foreach (var expression in list.Expressions)
            {
                if (expression is SourceExpression.Hash hash && hash.Algorithm == algorithm && hash.Base64 == value)
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return any;
    }

    /// <summary>CSP §6.7.3.3 "does element match source list for type and source?".</summary>
    private static bool ElementMatches(InlineElement element, SourceList list, InlineCheckType type, string source)
    {
        if (AllowsAllInline(list, type))
        {
            return true;
        }

        if (type is InlineCheckType.Script or InlineCheckType.Style && element.Nonce is { Length: > 0 } nonce)
        {
            foreach (var expression in list.Expressions)
            {
                if (expression is SourceExpression.Nonce n && n.Value == nonce)
                {
                    return true;
                }
            }
        }

        if (!(type is InlineCheckType.Script or InlineCheckType.Style || list.Has(CspKeyword.UnsafeHashes)))
        {
            return false;
        }

        if (!list.HasNonceOrHash)
        {
            return false;
        }

        byte[]? utf8 = null;
        foreach (var expression in list.Expressions)
        {
            if (expression is not SourceExpression.Hash hash)
            {
                continue;
            }

            utf8 ??= Encoding.UTF8.GetBytes(source);
            var digest = hash.Algorithm switch
            {
                CspHashAlgorithm.Sha256 => SHA256.HashData(utf8),
                CspHashAlgorithm.Sha384 => SHA384.HashData(utf8),
                _ => SHA512.HashData(utf8),
            };
            if (Convert.ToBase64String(digest) == hash.Base64)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>CSP §6.7.3.2 "does a source list allow all inline behavior for type?".</summary>
    private static bool AllowsAllInline(SourceList list, InlineCheckType type)
    {
        if (list.HasNonceOrHash)
        {
            return false;
        }

        if (type is InlineCheckType.Script or InlineCheckType.ScriptAttribute or InlineCheckType.Navigation
            && list.Has(CspKeyword.StrictDynamic))
        {
            return false;
        }

        return list.Has(CspKeyword.UnsafeInline);
    }
}
