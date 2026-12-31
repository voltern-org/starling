// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using Starling.Net.Csp;
using Starling.Net.Http;
using Starling.Url;

namespace Starling.Net.Permissions;

/// <summary>Permissions Policy §4.7 allowlist. The keywords <c>'self'</c> and
/// <c>'src'</c> are already resolved to origins.</summary>
internal abstract record PermissionsAllowlist
{
    private PermissionsAllowlist()
    {
    }

    /// <summary>The special value <c>*</c>.</summary>
    public sealed record All : PermissionsAllowlist
    {
        public static All Instance { get; } = new();
    }

    /// <summary>Origins and source expressions. <paramref name="Expressions"/> holds valid
    /// permissions-source-expressions: CSP scheme-sources and host-sources.</summary>
    public sealed record Listed(Origin? SelfOrigin, Origin? SrcOrigin, ImmutableArray<string> Expressions) : PermissionsAllowlist;

    /// <summary>§4.7 "matches", with same origin in place of same origin-domain.</summary>
    public bool Matches(Origin origin)
    {
        if (this is not Listed listed)
        {
            return true;
        }

        if (origin == listed.SelfOrigin || origin == listed.SrcOrigin)
        {
            return true;
        }

        if (origin.IsOpaque || listed.Expressions.IsEmpty || UrlParser.Parse(origin.Serialize()) is not { IsOk: true } parsed)
        {
            return false;
        }

        var expressions = new List<SourceExpression>(listed.Expressions.Length);
        foreach (var text in listed.Expressions)
        {
            if (SourceExpression.Parse(text) is { } expression)
            {
                expressions.Add(expression);
            }
        }

        // CSP matching with the origin itself as the self-origin, as §4.7 passes origin.
        var url = parsed.Value;
        return new CspList(CspSelfOrigin.Of(origin, url), []).UrlMatches(url, new SourceList(expressions, expressions.Count), redirectCount: 0);
    }

    public static bool IsSourceExpression(string text) =>
        SourceExpression.Parse(text) is SourceExpression.SchemeSource or SourceExpression.HostSource;
}

/// <summary>Permissions Policy §4.6 policy directive: an allowlist for some supported features.
/// A container policy and a declared policy's declarations have this shape.</summary>
public sealed class PolicyDirective
{
    private readonly ImmutableArray<KeyValuePair<PolicyControlledFeature, PermissionsAllowlist>> _declarations;

    private PolicyDirective(ImmutableArray<KeyValuePair<PolicyControlledFeature, PermissionsAllowlist>> declarations) =>
        _declarations = declarations;

    public static PolicyDirective Empty { get; } = new([]);

    /// <summary>§9.3 "parse policy directive", as for an <c>iframe</c> <c>allow</c> attribute.</summary>
    /// <param name="value">The attribute value.</param>
    /// <param name="containerOrigin">The origin <c>'self'</c> names: the origin of the frame's node document.</param>
    /// <param name="targetOrigin">The origin <c>'src'</c> and an empty allowlist name: the frame's declared origin.</param>
    public static PolicyDirective Parse(string value, Origin containerOrigin, Origin targetOrigin)
        => Parse(value, containerOrigin, targetOrigin, allowFullscreen: false);

    /// <summary>Permissions Policy §9.4. The legacy allowfullscreen attribute delegates
    /// to all origins only in the absence of an explicit fullscreen directive.</summary>
    public static PolicyDirective Parse(string value, Origin containerOrigin, Origin targetOrigin, bool allowFullscreen)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(containerOrigin);
        ArgumentNullException.ThrowIfNull(targetOrigin);
        var declarations = ImmutableArray.CreateBuilder<KeyValuePair<PolicyControlledFeature, PermissionsAllowlist>>();
        foreach (var serialized in value.Split(';'))
        {
            var tokens = serialized.Split(AsciiWhitespace, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
            {
                continue;
            }

            var feature = PolicyControlledFeatures.FromToken(tokens[0]);
            if (feature == PolicyControlledFeature.Unknown || Find(declarations, feature) is not null)
            {
                continue;
            }

            declarations.Add(new(feature, ParseTargets(tokens.AsSpan(1), containerOrigin, targetOrigin)));
        }

        if (allowFullscreen && Find(declarations, PolicyControlledFeature.Fullscreen) is null)
        {
            declarations.Add(new(PolicyControlledFeature.Fullscreen, PermissionsAllowlist.All.Instance));
        }
        return new(declarations.ToImmutable());
    }

    private static PermissionsAllowlist ParseTargets(ReadOnlySpan<string> targets, Origin containerOrigin, Origin targetOrigin)
    {
        foreach (var target in targets)
        {
            if (target == "*")
            {
                return PermissionsAllowlist.All.Instance;
            }
        }

        var selfOrigin = default(Origin);
        var srcOrigin = targets.IsEmpty ? targetOrigin : null;
        var expressions = ImmutableArray.CreateBuilder<string>();
        foreach (var target in targets)
        {
            if (target.Equals("'self'", StringComparison.OrdinalIgnoreCase))
            {
                selfOrigin = containerOrigin;
            }
            else if (target.Equals("'src'", StringComparison.OrdinalIgnoreCase))
            {
                srcOrigin = targetOrigin;
            }
            else if (UrlParser.Parse(target) is { IsOk: true, Value: var url }
                && !url.IsBlob && string.IsNullOrEmpty(url.Username) && string.IsNullOrEmpty(url.Password)
                && Origin.Of(url) is { IsOpaque: false } origin)
            {
                expressions.Add(origin.Serialize());
            }
        }

        return new PermissionsAllowlist.Listed(selfOrigin, srcOrigin, expressions.ToImmutable());
    }

    // Infra ASCII whitespace.
    private static readonly char[] AsciiWhitespace = [' ', '\t', '\n', '\f', '\r'];

    internal static PolicyDirective Of(ImmutableArray<KeyValuePair<PolicyControlledFeature, PermissionsAllowlist>> declarations) => new(declarations);

    internal PermissionsAllowlist? AllowlistFor(PolicyControlledFeature feature) => Find(_declarations, feature);

    private static PermissionsAllowlist? Find(IEnumerable<KeyValuePair<PolicyControlledFeature, PermissionsAllowlist>> declarations, PolicyControlledFeature feature)
    {
        foreach (var (declared, allowlist) in declarations)
        {
            if (declared == feature)
            {
                return allowlist;
            }
        }

        return null;
    }
}

/// <summary>The <c>Permissions-Policy</c> header of a response, before §9.2 resolves
/// <c>self</c> to the origin of the document it creates.</summary>
public sealed class PermissionsPolicyHeader
{
    private readonly ImmutableArray<Declaration> _declarations;

    private PermissionsPolicyHeader(ImmutableArray<Declaration> declarations) => _declarations = declarations;

    /// <summary>No header, or one that failed to parse.</summary>
    public static PermissionsPolicyHeader None { get; } = new([]);

    /// <summary>§9.1 "process response policy" up to the origin. A header that is not a
    /// valid structured field dictionary declares nothing.</summary>
    public static PermissionsPolicyHeader FromResponse(HttpHeaders headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        if (StructuredFields.GetDictionary(headers, "Permissions-Policy") is not { } dictionary)
        {
            return None;
        }

        var declarations = ImmutableArray.CreateBuilder<Declaration>();
        foreach (var (name, value) in dictionary)
        {
            var feature = PolicyControlledFeatures.FromToken(name);
            if (feature != PolicyControlledFeature.Unknown)
            {
                declarations.Add(Declare(feature, value));
            }
        }

        return new(declarations.ToImmutable());
    }

    // §9.2 step 3. A value that is neither self nor a list, such as a bare string, gives an empty allowlist.
    private static Declaration Declare(PolicyControlledFeature feature, StructuredMember value)
    {
        var items = value switch
        {
            StructuredMember.Item item => [item.Value],
            StructuredMember.InnerList list => list.Items,
            _ => ImmutableArray<StructuredItem>.Empty,
        };
        foreach (var item in items)
        {
            if (item is StructuredItem.Token { Value: "*" })
            {
                return new Declaration(feature, All: true, Self: false, []);
            }
        }

        var self = false;
        var expressions = ImmutableArray.CreateBuilder<string>();
        if (value is StructuredMember.Item { Value: StructuredItem.Token { Value: "self" } })
        {
            self = true;
        }
        else if (value is StructuredMember.InnerList list)
        {
            foreach (var item in list.Items)
            {
                if (item is StructuredItem.Token { Value: "self" })
                {
                    self = true;
                }
                else if (item is StructuredItem.String { Value: var text } && PermissionsAllowlist.IsSourceExpression(text))
                {
                    expressions.Add(text);
                }
            }
        }

        return new Declaration(feature, All: false, self, expressions.ToImmutable());
    }

    /// <summary>§9.2 "construct policy from dictionary and origin" for the document at <paramref name="origin"/>.</summary>
    internal PolicyDirective Declare(Origin origin, Func<PolicyControlledFeature, bool> include)
    {
        var declarations = ImmutableArray.CreateBuilder<KeyValuePair<PolicyControlledFeature, PermissionsAllowlist>>();
        foreach (var declaration in _declarations)
        {
            if (!include(declaration.Feature))
            {
                continue;
            }

            PermissionsAllowlist allowlist = declaration.All
                ? PermissionsAllowlist.All.Instance
                : new PermissionsAllowlist.Listed(declaration.Self ? origin : null, SrcOrigin: null, declaration.Expressions);
            declarations.Add(new(declaration.Feature, allowlist));
        }

        return PolicyDirective.Of(declarations.ToImmutable());
    }

    private sealed record Declaration(PolicyControlledFeature Feature, bool All, bool Self, ImmutableArray<string> Expressions);
}

/// <summary>The navigable container that a new document's policy inherits through.</summary>
/// <param name="ParentPolicy">The permissions policy of the container's node document. Its
/// <see cref="PermissionsPolicy.Origin"/> is that document's origin.</param>
/// <param name="ContainerPolicy">The container policy from the element's attributes (§9.4).</param>
public sealed record NavigableContainer(PermissionsPolicy ParentPolicy, PolicyDirective ContainerPolicy);

/// <summary>Permissions Policy §4.2 permissions policy of one document, or the observable
/// policy of one frame element, with the origin it belongs to.</summary>
public sealed class PermissionsPolicy
{
    private readonly uint _inheritedDisabled;
    private readonly PolicyDirective _declared;

    private PermissionsPolicy(Origin origin, uint inheritedDisabled, PolicyDirective declared)
    {
        Origin = origin;
        _inheritedDisabled = inheritedDisabled;
        _declared = declared;
    }

    /// <summary>The document's origin, or the frame element's declared origin.</summary>
    public Origin Origin { get; }

    /// <summary>§9.5 and §9.6: the policy of a document at <paramref name="origin"/> that
    /// <paramref name="container"/> holds, or of a top-level document when it is null.</summary>
    public static PermissionsPolicy Create(NavigableContainer? container, Origin origin, PermissionsPolicyHeader header)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(header);
        var disabled = 0u;
        foreach (var feature in PolicyControlledFeatures.Supported)
        {
            if (!InheritedEnabled(feature, container, origin))
            {
                disabled |= Bit(feature);
            }
        }

        return new(origin, disabled, header.Declare(origin, feature => (disabled & Bit(feature)) == 0));
    }

    /// <summary>§9.9 "check permissions policy" for <paramref name="origin"/>, with
    /// <see cref="Origin"/> as the document origin.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="feature"/> is not supported.</exception>
    public bool Allows(PolicyControlledFeature feature, Origin origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if ((_inheritedDisabled & Bit(feature)) != 0)
        {
            return false;
        }

        return _declared.AllowlistFor(feature) is { } allowlist
            ? allowlist.Matches(origin)
            : PolicyControlledFeatures.DefaultsToAll(feature) || origin == Origin;
    }

    /// <summary>§7.2 <c>getAllowlistForFeature()</c> for <see cref="Origin"/>: empty when the
    /// feature is not allowed, <c>*</c>, or the origins and source expressions of the
    /// allowlist. Without a declaration, the feature's default allowlist applies.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="feature"/> is not supported.</exception>
    public ImmutableArray<string> AllowlistFor(PolicyControlledFeature feature)
    {
        if (!Allows(feature, Origin))
        {
            return [];
        }

        switch (_declared.AllowlistFor(feature))
        {
            case null:
                return [PolicyControlledFeatures.DefaultsToAll(feature) ? "*" : Origin.Serialize()];
            case PermissionsAllowlist.Listed listed:
                var result = ImmutableArray.CreateBuilder<string>();
                if (listed.SelfOrigin is { } self)
                {
                    result.Add(self.Serialize());
                }

                if (listed.SrcOrigin is { } src)
                {
                    result.Add(src.Serialize());
                }
                else
                {
                    result.AddRange(listed.Expressions);
                }

                return result.ToImmutable();
            default:
                return ["*"];
        }
    }

    // §9.8 "get feature value for origin".
    private bool FeatureValue(PolicyControlledFeature feature, Origin origin) =>
        (_inheritedDisabled & Bit(feature)) == 0 && (_declared.AllowlistFor(feature)?.Matches(origin) ?? true);

    // §9.7 "define an inherited policy for feature in container at origin".
    private static bool InheritedEnabled(PolicyControlledFeature feature, NavigableContainer? container, Origin origin)
    {
        if (container is null)
        {
            return true;
        }

        var parent = container.ParentPolicy;
        if (!parent.FeatureValue(feature, parent.Origin) || !parent.FeatureValue(feature, origin))
        {
            return false;
        }

        if (container.ContainerPolicy.AllowlistFor(feature) is { } allowlist)
        {
            return allowlist.Matches(origin);
        }

        return PolicyControlledFeatures.DefaultsToAll(feature) || origin == parent.Origin;
    }

    private static uint Bit(PolicyControlledFeature feature) =>
        feature is > PolicyControlledFeature.Unknown and <= PolicyControlledFeature.Fullscreen
            ? 1u << (int)feature
            : throw new ArgumentOutOfRangeException(nameof(feature), feature, "The feature is not supported.");
}
