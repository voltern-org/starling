// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Net.Permissions;
using Starling.Url;

namespace Starling.Js.Hosting;

/// <summary>
/// Permissions Policy §7.2 <c>PermissionsPolicy</c>: the policy object of a
/// document or of an <c>iframe</c>. A document's object reads the document's
/// permissions policy. A frame's object reads the frame's observable policy as
/// the element's attributes are at each call.
/// </summary>
public sealed class PermissionsPolicyObject
{
    private static readonly ConditionalWeakTable<Node, PermissionsPolicyObject> Objects = [];
    private readonly Node _node;

    private PermissionsPolicyObject(Node node) => _node = node;

    /// <summary>The policy object of <paramref name="node"/>, the same each time.</summary>
    internal static PermissionsPolicyObject For(Node node) => Objects.GetValue(node, static node => new PermissionsPolicyObject(node));

    /// <summary>Whether the observable policy allows <paramref name="feature"/> for
    /// <paramref name="origin"/>, or for the default origin when it is null. False for an
    /// unsupported feature or an origin that does not parse as a URL.</summary>
    public bool AllowsFeature(string feature, string? origin)
    {
        ArgumentNullException.ThrowIfNull(feature);
        var supported = PolicyControlledFeatures.FromToken(feature);
        if (supported == PolicyControlledFeature.Unknown)
        {
            return false;
        }

        var policy = Observable();
        if (origin is null)
        {
            return policy.Allows(supported, policy.Origin);
        }

        return UrlParser.Parse(origin) is { IsOk: true } url && policy.Allows(supported, Origin.Of(url.Value));
    }

    /// <summary>Every supported feature.</summary>
    public IReadOnlyList<string> Features()
    {
        var tokens = new List<string>(PolicyControlledFeatures.Supported.Length);
        foreach (var feature in PolicyControlledFeatures.Supported)
        {
            tokens.Add(PolicyControlledFeatures.TokenOf(feature));
        }

        return tokens;
    }

    /// <summary>The supported features the observable policy allows for the default origin.</summary>
    public IReadOnlyList<string> AllowedFeatures()
    {
        var policy = Observable();
        var tokens = new List<string>();
        foreach (var feature in PolicyControlledFeatures.Supported)
        {
            if (policy.Allows(feature, policy.Origin))
            {
                tokens.Add(PolicyControlledFeatures.TokenOf(feature));
            }
        }

        return tokens;
    }

    /// <summary>The allowlist of <paramref name="feature"/> for the default origin. Empty for
    /// an unsupported feature.</summary>
    public IReadOnlyList<string> GetAllowlistForFeature(string feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        var supported = PolicyControlledFeatures.FromToken(feature);
        return supported == PolicyControlledFeature.Unknown ? [] : Observable().AllowlistFor(supported);
    }

    // The default origin is the policy's origin: the document's origin, or the frame's declared origin.
    private PermissionsPolicy Observable() => _node is Document document
        ? DocumentPermissionsPolicies.PolicyOf(document)
        : DocumentPermissionsPolicies.ObservablePolicyOf((Element)_node);
}

/// <summary>The <c>permissionsPolicy</c> attributes of <c>Document</c> and <c>HTMLIFrameElement</c>.</summary>
public static class PermissionsPolicyMembers
{
    extension(Document document)
    {
        public PermissionsPolicyObject PermissionsPolicy => PermissionsPolicyObject.For(document);
    }

    extension(Element element)
    {
        public PermissionsPolicyObject PermissionsPolicy => PermissionsPolicyObject.For(element);
    }
}
