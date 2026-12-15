// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Js.Runtime;

namespace Starling.Bindings;

public static partial class IFrameBinding
{
    /// <summary>A window as script reaches it through another window: a frame's
    /// navigable, which keeps its identity when the frame loads a new document, or
    /// a top-level window.</summary>
    internal abstract class WindowRef
    {
        /// <summary>Stable key for the cross-origin view of this window.</summary>
        public abstract object Identity { get; }

        /// <summary>The document the window shows now.</summary>
        public abstract Document Document { get; }

        public abstract bool IsClosed { get; }

        /// <summary>The window's realm. A frame without one gets its window now.</summary>
        public abstract JsRealm Realm();

        /// <summary>The window that contains this one, or itself at the top.</summary>
        public abstract WindowRef Parent();

        public WindowRef Top()
        {
            // A frame inserted into its own document makes a cycle; the depth cap bounds the walk.
            var current = this;
            for (var steps = 0; steps < MaxFrameDepth + 1; steps++)
            {
                var parent = current.Parent();
                if (ReferenceEquals(parent.Identity, current.Identity))
                {
                    break;
                }

                current = parent;
            }

            return current;
        }

        public int ChildCount() => ChildFrames(Document).Count;

        public WindowRef? Child(int index)
        {
            var frames = ChildFrames(Document);
            return index >= 0 && index < frames.Count ? new FrameRef(EnsureContext(frames[index])) : null;
        }
    }

    private sealed class FrameRef(BrowsingContext context) : WindowRef
    {
        public override object Identity => context;

        public override Document Document => context.Document;

        public override bool IsClosed => !context.Frame.IsConnected;

        public override JsRealm Realm()
        {
            var container = ContainerRealm(context) ?? throw new InvalidOperationException("The frame's container has no window.");
            EnsureContentWindow(container, context);
            return context.Runtime!.Realm;
        }

        public override WindowRef Parent()
        {
            var container = context.Frame.OwnerDocument;
            if (container is null)
            {
                return this;
            }

            if (ContainerOf(container) is { } outer)
            {
                return new FrameRef(EnsureContext(outer));
            }

            return WindowBinding.ActiveRealm(container) is { } realm ? new RealmRef(realm) : this;
        }
    }

    private sealed class RealmRef(JsRealm realm) : WindowRef
    {
        public override object Identity => realm;

        public override Document Document => WindowBinding.AssociatedDocument(realm);

        public override bool IsClosed => false;

        public override JsRealm Realm() => realm;

        public override WindowRef Parent() => this;
    }

    /// <summary>The window whose realm is <paramref name="realm"/>.</summary>
    internal static WindowRef WindowOf(JsRealm realm)
    {
        foreach (var (_, context) in Contexts)
        {
            if (context.Runtime is { } runtime && ReferenceEquals(runtime.Realm, realm))
            {
                return new FrameRef(context);
            }
        }

        return new RealmRef(realm);
    }

    /// <summary>HTML "document-tree child navigables": the connected frames of
    /// <paramref name="document"/> in tree order.</summary>
    internal static List<Element> ChildFrames(Document document)
    {
        var frames = new List<Element>();
        if (document.DocumentElement is { } root)
        {
            foreach (var element in root.DescendantElements())
            {
                if (element.Namespace == Element.HtmlNamespace && IsFrameElement(element))
                {
                    frames.Add(element);
                }
            }
        }

        return frames;
    }

    /// <summary>HTML "same origin" between the document of <paramref name="accessor"/>
    /// and <paramref name="target"/>. <c>document.domain</c> never relaxes it: the
    /// engine keeps windows origin-keyed.</summary>
    internal static bool IsSameOrigin(JsRealm accessor, Document target) =>
        EnvironmentOrigins.Of(accessor, WindowBinding.AssociatedDocument(accessor)) == EnvironmentOrigins.Of(accessor, target);

    /// <summary>What script in <paramref name="accessor"/> gets for <paramref name="target"/>:
    /// the window itself when its document is same origin, else its cross-origin view.</summary>
    internal static JsValue WindowValue(JsRealm accessor, WindowRef? target) =>
        target is null ? JsValue.Null : JsValue.Object(WindowProxies.For(accessor, target.Realm()));

    /// <summary>The realm of the window whose document contains <paramref name="context"/>'s frame.</summary>
    private static JsRealm? ContainerRealm(BrowsingContext context) =>
        context.Frame.OwnerDocument is { } container ? WindowBinding.ActiveRealm(container) : null;

    /// <summary>HTML "find a navigable by target name" within the inclusive descendant navigables of the
    /// window <paramref name="root"/>, in tree order: the window of the first whose target name is
    /// <paramref name="name"/>, created if the frame has none yet, or null when none has it.</summary>
    internal static JsRealm? FindNavigable(JsRealm root, string name)
    {
        if ((WindowBinding.TopLevelName(root) ?? TargetName(root.GlobalObject)) == name)
        {
            return root;
        }

        foreach (var element in WindowBinding.AssociatedDocument(root).DescendantElements())
        {
            if (!IsFrameElement(element))
            {
                continue;
            }

            // Every frame in a document has a navigable, whether or not it has loaded.
            var ctx = EnsureContext(element);
            if (ctx.Runtime is { } runtime)
            {
                if (FindNavigable(runtime.Realm, name) is { } found)
                {
                    return found;
                }
            }
            else if (ctx.Context.TargetName == name)
            {
                EnsureContentWindow(root, ctx);
                return ctx.Runtime?.Realm;
            }
        }

        return null;
    }

    /// <summary>The windows of the frames within the window <paramref name="root"/>'s document, at every
    /// depth, in tree order. A frame that has no window yet has no entry.</summary>
    internal static IEnumerable<JsRealm> DescendantWindows(JsRealm root)
    {
        foreach (var element in WindowBinding.AssociatedDocument(root).DescendantElements())
        {
            if (IsFrameElement(element) && TryGetContext(element)?.Runtime is { } runtime)
            {
                yield return runtime.Realm;
                foreach (var nested in DescendantWindows(runtime.Realm))
                {
                    yield return nested;
                }
            }
        }
    }

    // The navigable's target name is the window's name, which script may change.
    private static string TargetName(JsObject window) =>
        window.GetOwnPropertyDescriptor("name")?.Value is { IsString: true } name ? name.AsString : "";
}

public static partial class IFrameBinding
{
    /// <summary>HTML "shared attribute processing steps for iframe and frame elements":
    /// a frame does not load a URL that it or an ancestor document already shows, and
    /// frames nest at most <see cref="MaxFrameDepth"/> deep.</summary>
    private static bool MayLoad(Element frame, string url)
    {
        if (WithoutFragment(url) is not { } target)
        {
            return true;
        }

        var document = frame.OwnerDocument;
        for (var depth = 1; document is not null; depth++)
        {
            if (depth > MaxFrameDepth)
            {
                return false;
            }

            var container = ContainerOf(document);
            var shown = container is not null && TryGetContext(container) is { } context
                ? context.DocumentUrl
                : Js.Hosting.DocumentAddress.For(document)?.InitialUrl;
            if (shown is not null && WithoutFragment(shown) == target)
            {
                return false;
            }

            document = container?.OwnerDocument;
        }

        return true;
    }

    private static Url.Url? WithoutFragment(string url) =>
        Url.UrlParser.Parse(url) is { IsOk: true } parsed ? parsed.Value with { Fragment = null } : null;

    /// <summary>Whether the document at <paramref name="url"/> may load into
    /// <paramref name="frame"/>: CSP <c>frame-ancestors</c> (§6.4.2.1) when an
    /// enforced policy of the response has it, else <c>X-Frame-Options</c>.</summary>
    private static bool AllowsEmbedding(JsRealm realm, Element frame, string url, Net.DocumentBody body)
    {
        if (body.Policies is { IsEmpty: false } policies && Url.UrlParser.Parse(url) is { IsOk: true } response)
        {
            var list = new Net.Csp.CspList(Net.Csp.CspSelfOrigin.Of(Url.Origin.Of(response.Value), response.Value), policies);
            if (!AncestorsAllowed(realm, frame, list, response.Value))
            {
                return false;
            }

            // HTML "check a navigation response's adherence to X-Frame-Options" step 2.
            foreach (var policy in policies)
            {
                if (policy.Disposition == Net.Csp.CspDisposition.Enforce && policy.SourceListOf(Net.Csp.CspDirective.FrameAncestors) is not null)
                {
                    return true;
                }
            }
        }

        return AllowsXFrameOptions(realm, frame, url, body.XFrameOptions);
    }

    // CSP §6.4.2.1: every ancestor's origin must match. A loop bounded by the frame depth.
    private static bool AncestorsAllowed(JsRealm realm, Element frame, Net.Csp.CspList list, Url.Url response)
    {
        var resource = new Net.Csp.CspResource.Url(response);
        var document = frame.OwnerDocument;
        for (var steps = 0; document is not null && steps <= MaxFrameDepth; steps++)
        {
            var origin = EnvironmentOrigins.Of(realm, document);
            var ancestor = origin.IsOpaque ? null : Url.UrlParser.Parse(origin.Serialize()) is { IsOk: true } parsed ? parsed.Value : null;
            if (ancestor is null
                ? HasEnforcedFrameAncestors(list)
                : list.CheckDocumentDirective(Net.Csp.CspDirective.FrameAncestors, ancestor, resource).Blocked)
            {
                return false;
            }

            document = ContainerOf(document)?.OwnerDocument;
        }

        return true;
    }

    // An opaque origin has no URL, so no source expression matches it.
    private static bool HasEnforcedFrameAncestors(Net.Csp.CspList list)
    {
        foreach (var policy in list.Policies)
        {
            if (policy.Disposition == Net.Csp.CspDisposition.Enforce && policy.SourceListOf(Net.Csp.CspDirective.FrameAncestors) is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>HTML "check a navigation response's adherence to <c>X-Frame-Options</c>"
    /// for a document at <paramref name="url"/> loading into <paramref name="frame"/>.</summary>
    private static bool AllowsXFrameOptions(JsRealm realm, Element frame, string url, IReadOnlyList<string> headerValues)
    {
        var options = new List<string>();
        foreach (var value in headerValues)
        {
            foreach (var part in value.Split(','))
            {
                var option = part.Trim(' ', '\t').ToLowerInvariant();
                if (option.Length > 0 && !options.Contains(option))
                {
                    options.Add(option);
                }
            }
        }

        if (options.Count == 0)
        {
            return true;
        }

        if (options.Count > 1)
        {
            return !options.Exists(static option => option is "deny" or "allowall" or "sameorigin");
        }

        if (options[0] == "deny")
        {
            return false;
        }

        if (options[0] != "sameorigin")
        {
            return true;
        }

        if (Url.UrlParser.Parse(url) is not { IsOk: true } parsed)
        {
            return false;
        }

        var destination = Url.Origin.Of(parsed.Value);
        var document = frame.OwnerDocument;
        for (var steps = 0; document is not null && steps <= MaxFrameDepth; steps++)
        {
            if (EnvironmentOrigins.Of(realm, document) != destination)
            {
                return false;
            }

            document = ContainerOf(document)?.OwnerDocument;
        }

        return true;
    }
}
