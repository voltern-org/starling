// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Net.Permissions;
using Starling.Url;

namespace Starling.Js.Hosting;

/// <summary>
/// The permissions policy of each document in a browsing context, and the
/// shared check that feature APIs run before they act.
/// </summary>
public static class DocumentPermissionsPolicies
{
    private static readonly ConditionalWeakTable<Document, Entry> Entries = [];

    // Policies read for documents that no navigable showed. Kept apart from Entries,
    // so a read never makes a document eligible for IsAllowedToUse.
    private static readonly ConditionalWeakTable<Document, PermissionsPolicy> Unopened = [];

    /// <summary>HTML "create a permissions policy from a response": gives
    /// <paramref name="document"/> its policy when the document is created for a navigable.
    /// Call it once, after the document's frame shows it.</summary>
    /// <param name="document">The new document.</param>
    /// <param name="container">The navigable container whose child navigable shows the
    /// document, or null for a top-level traversable. Its attributes count as they are now.</param>
    /// <param name="origin">The document's origin.</param>
    /// <param name="header">The response's <c>Permissions-Policy</c> header, or
    /// <see cref="PermissionsPolicyHeader.None"/> for a document without a response.</param>
    public static void Open(Document document, Element? container, Origin origin, PermissionsPolicyHeader header)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(header);
        var navigable = container is null
            ? null
            : new NavigableContainer(PolicyOf(container.OwnerDocument ?? throw new ArgumentException("The container has no document.", nameof(container))),
                ContainerPolicyOf(container, DeclaredOrigin(container)));
        Entries.AddOrUpdate(document, new Entry(PermissionsPolicy.Create(navigable, origin, header), InFrame: container is not null, Active: true));
    }

    /// <summary>Marks <paramref name="document"/> as no longer its navigable's active document, as when a
    /// navigation replaces a top-level document or its session ends. From then on
    /// <see cref="IsAllowedToUse"/> is false for it and for every document in its frames. Its policy stays readable.</summary>
    public static void Deactivate(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (Entries.TryGetValue(document, out var entry))
        {
            Entries.AddOrUpdate(document, entry with { Active = false });
        }
    }

    /// <summary>HTML "allowed to use": whether <paramref name="document"/> has a browsing
    /// context, is fully active, and its policy enables <paramref name="feature"/> for its
    /// own origin. False for a document that no navigable shows, such as one from
    /// <c>DOMParser</c>, a worker's stand-in document or a frame's replaced document.</summary>
    /// <remarks>Run it on the relevant global object's associated document before using the feature.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="feature"/> is not supported.</exception>
    public static bool IsAllowedToUse(Document document, PolicyControlledFeature feature)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!PolicyControlledFeatures.Supported.Contains(feature))
        {
            throw new ArgumentOutOfRangeException(nameof(feature), feature, "The feature is not supported.");
        }

        if (!Entries.TryGetValue(document, out var entry))
        {
            return false;
        }

        return entry.Policy.Allows(feature, entry.Policy.Origin) && IsFullyActive(document, entry);
    }

    /// <summary>HTML "fully active": whether a navigable shows <paramref name="document"/> as its active
    /// document, and each frame element above it is connected in a fully active document. False for a document
    /// that no navigable showed.</summary>
    public static bool IsFullyActive(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Entries.TryGetValue(document, out var entry) && IsFullyActive(document, entry);
    }

    /// <summary>The permissions policy of <paramref name="document"/>. A document that no
    /// navigable showed gets an empty policy for an opaque origin, the same on each read.</summary>
    public static PermissionsPolicy PolicyOf(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Entries.TryGetValue(document, out var entry)
            ? entry.Policy
            : Unopened.GetValue(document, static _ => PermissionsPolicy.Create(null, Origin.NewOpaque(), PermissionsPolicyHeader.None));
    }

    /// <summary>Permissions Policy §7.2 observable policy of a frame element: the policy a
    /// document at its declared origin would inherit now, with no declared policy.</summary>
    public static PermissionsPolicy ObservablePolicyOf(Element frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var origin = DeclaredOrigin(frame);
        var container = frame.OwnerDocument is { } document
            ? new NavigableContainer(PolicyOf(document), ContainerPolicyOf(frame, origin))
            : null;
        return PermissionsPolicy.Create(container, origin, PermissionsPolicyHeader.None);
    }

    /// <summary>Permissions Policy §7.2 declared origin: the origin of the document
    /// <paramref name="frame"/> means to load.</summary>
    public static Origin DeclaredOrigin(Element frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var document = frame.OwnerDocument;
        if (document is not null && document.ActiveSandboxingFlags.Has(SandboxingFlag.Origin))
        {
            return Origin.NewOpaque();
        }

        if (IsIFrame(frame) && frame.GetAttribute("sandbox") is { } sandbox && SandboxingFlagSet.Parse(sandbox).Has(SandboxingFlag.Origin))
        {
            return Origin.NewOpaque();
        }

        var documentOrigin = document is null ? Origin.NewOpaque() : PolicyOf(document).Origin;
        if (IsIFrame(frame) && frame.HasAttribute("srcdoc"))
        {
            return documentOrigin;
        }

        if (frame.GetAttribute("src") is { } src && UrlParser.Parse(src, document?.BaseUrl) is { IsOk: true } url)
        {
            return Origin.Of(url.Value);
        }

        return documentOrigin;
    }

    // Permissions Policy §9.4 "process permissions policy attributes". allowfullscreen
    // adds only the fullscreen feature, which Starling does not support.
    private static PolicyDirective ContainerPolicyOf(Element container, Origin declaredOrigin) =>
        IsIFrame(container) && container.OwnerDocument is { } document
            ? PolicyDirective.Parse(container.GetAttribute("allow") ?? "", PolicyOf(document).Origin, declaredOrigin)
            : PolicyDirective.Empty;

    private static bool IsIFrame(Element element) => element is { Namespace: Element.HtmlNamespace, LocalName: "iframe" };

    // HTML "fully active": the document is its navigable's active document, and each
    // container is connected in a fully active document.
    private static bool IsFullyActive(Document document, Entry entry)
    {
        if (!entry.Active)
        {
            return false;
        }

        for (var depth = 0; entry.InFrame; depth++)
        {
            // A frame inserted into its own document makes a cycle.
            if (depth > MaxDepth || FrameContext.FrameOf(document) is not { IsConnected: true, OwnerDocument: { } container }
                || !Entries.TryGetValue(container, out var containerEntry))
            {
                return false;
            }

            if (!containerEntry.Active)
            {
                return false;
            }

            document = container;
            entry = containerEntry;
        }

        return true;
    }

    private const int MaxDepth = 64;

    private sealed record Entry(PermissionsPolicy Policy, bool InFrame, bool Active);
}
