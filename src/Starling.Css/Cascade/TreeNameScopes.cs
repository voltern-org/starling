// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cascade;

// CSS Shadow 1 §4.2. A reference retains the tree of its declaration
// through inheritance. A null root denotes the document.
internal sealed record TreeNameScopes(ShadowRoot? Animation, ShadowRoot? ListStyle, ShadowRoot? Content, AnchorNameScopes? Anchors = null)
{
    private static readonly TreeNameScopes Empty = new(null, null, null);

    internal static TreeNameScopes? With(TreeNameScopes? scopes, PropertyId property, ShadowRoot? tree)
    {
        if (ReferenceEquals(scopes?.For(property), tree))
        {
            return scopes;
        }
        var prior = scopes ?? Empty;
        var next = property switch
        {
            PropertyId.AnimationName => prior with { Animation = tree },
            PropertyId.ListStyleType => prior with { ListStyle = tree },
            PropertyId.Content => prior with { Content = tree },
            _ when AnchorNameScopes.AppliesTo(property) => prior with { Anchors = AnchorNameScopes.With(prior.Anchors, property, tree) },
            _ => prior,
        };
        return next == Empty ? null : next;
    }

    internal static TreeNameScopes? Follow(TreeNameScopes? scopes, TreeNameScopes? parent,
        IReadOnlyDictionary<PropertyId, CssValue> inherited)
    {
        if (scopes != parent)
        {
            foreach (var property in inherited.Keys)
            {
                scopes = With(scopes, property, parent?.For(property));
            }
        }
        return scopes;
    }

    internal ShadowRoot? For(PropertyId property) => property switch
    {
        PropertyId.AnimationName => Animation,
        PropertyId.ListStyleType => ListStyle,
        PropertyId.Content => Content,
        _ => Anchors?.For(property),
    };
}

// A shadow declaration can assign a reference separately to each inset,
// margin or dimension. Keep only the entries that need a shadow root.
internal sealed record AnchorNameScopes(PropertyId Property, ShadowRoot Tree, AnchorNameScopes? Next)
{
    internal static bool AppliesTo(PropertyId property) => property is
        PropertyId.AnchorName or PropertyId.PositionAnchor or PropertyId.AnchorScope or PropertyId.PositionTryFallbacks
        or PropertyId.Left or PropertyId.Right or PropertyId.Top or PropertyId.Bottom
        or PropertyId.Width or PropertyId.MinWidth or PropertyId.MaxWidth
        or PropertyId.Height or PropertyId.MinHeight or PropertyId.MaxHeight
        or PropertyId.MarginTop or PropertyId.MarginRight or PropertyId.MarginBottom or PropertyId.MarginLeft;

    internal ShadowRoot? For(PropertyId property)
    {
        for (var node = this; node is not null; node = node.Next)
        {
            if (node.Property == property)
            {
                return node.Tree;
            }
        }
        return null;
    }

    internal static AnchorNameScopes? With(AnchorNameScopes? first, PropertyId property, ShadowRoot? tree)
    {
        if (first is null || first.Property == property)
        {
            var next = first?.Next;
            return tree is null ? next : new(property, tree, next);
        }
        return first with { Next = With(first.Next, property, tree) };
    }
}

public sealed partial class StyleEngine
{
    private static ShadowRoot? ReferenceScope(Element element, ShadowRoot? tree, CascadedValue source)
    {
        if (source.Origin != StyleOrigin.Author)
        {
            return null;
        }

        return ReferenceScope(element, tree, source.ContextRank);
    }

    internal static ShadowRoot? ReferenceScope(Element element, ShadowRoot? tree, int rank)
    {
        if (rank == OwnTreeContextRank)
        {
            return tree;
        }
        if (rank == HostedTreeContextRank)
        {
            return element.ShadowRoot;
        }

        // A projected reference belongs to the host's outer tree for
        // ::part(), or to the assigning slot's tree for ::slotted().
        for (; rank < OwnTreeContextRank && tree is not null; rank++)
        {
            tree = tree.Host.GetRootNode(default) as ShadowRoot;
        }
        for (; rank > OwnTreeContextRank; rank--)
        {
            if (FlattenedAssignment(element) is not { } slot)
            {
                return null;
            }
            element = slot;
            tree = slot.GetRootNode(default) as ShadowRoot;
        }
        return tree;
    }
}
