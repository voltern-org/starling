// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Js.Runtime;
using Starling.Net;

namespace Starling.Bindings;

public static partial class IFrameBinding
{
    // HTML §§4.8.6–7. A style flush can change what an object or embed represents.
    // Destroying its child navigable may run script, so it must wait for
    // the queued DOM manipulation task even if layout ran synchronously.
    private sealed class EmbeddedUpdate(Document owner)
    {
        public Document Owner { get; } = owner;
        public bool Replace { get; set; }
        public BlobUrlEntry? Blob { get; set; }
    }

    private static readonly ConditionalWeakTable<Element, EmbeddedUpdate> EmbeddedUpdates = new();

    private static void QueueEmbeddedUpdate(JsRealm parentRealm, Element frame, bool replace)
    {
        if (!frame.IsConnected || frame.OwnerDocument is not { } owner)
        {
            return;
        }

        if (EmbeddedUpdates.TryGetValue(frame, out var queued) && ReferenceEquals(queued.Owner, owner))
        {
            if (replace)
            {
                queued.Replace = true;
                queued.Blob = CaptureBlob();
            }
            return;
        }

        // Parsing a blob URL resolves its entry before a later revocation.
        BlobUrlEntry? CaptureBlob() => FrameSource(frame) is { } src && ParseUrl(src) is { IsBlob: true } url
            ? FileApiBinding.Resolve(parentRealm, url) : null;

        var update = new EmbeddedUpdate(owner) { Replace = replace, Blob = CaptureBlob() };
        EmbeddedUpdates.AddOrUpdate(frame, update);
        HtmlIFrameElements.WatchRendering(frame);
        owner.FrameElementRemoved -= FrameRemoved;
        owner.FrameElementRemoved += FrameRemoved;

        if (WindowEventLoop.For(parentRealm) is not { } loop)
        {
            ReconsiderEmbeddedResource(parentRealm, frame, update);
            return;
        }
        var delay = WindowBinding.RuntimeForRealm(parentRealm) is { } runtime ? FetchBinding.DelayLoad(runtime) : null;
        loop.Post(() =>
        {
            using (delay)
            {
                ReconsiderEmbeddedResource(parentRealm, frame, update);
            }
        });
    }

    private static void ReconsiderEmbeddedResource(JsRealm parentRealm, Element frame, EmbeddedUpdate update)
    {
        if (!EmbeddedUpdates.TryGetValue(frame, out var pending) || !ReferenceEquals(update, pending))
        {
            return;
        }

        EmbeddedUpdates.Remove(frame);
        if (!frame.IsConnected || !ReferenceEquals(frame.OwnerDocument, update.Owner)
            || !ReferenceEquals(WindowBinding.AssociatedDocument(parentRealm), update.Owner))
        {
            return;
        }

        var rendered = IsEmbeddedResourceRendered(parentRealm, frame);
        if (update.Replace || !rendered)
        {
            FrameRemoved(frame);
            foreach (var child in frame.DescendantElements().ToList())
            {
                if (child is { Namespace: Element.HtmlNamespace, LocalName: "object" or "embed" })
                {
                    FrameRemoved(child);
                }
            }
            if (!rendered || !frame.IsConnected || EmbeddedUpdates.TryGetValue(frame, out _))
            {
                return;
            }
        }

        if (!HtmlIFrameElements.CanLoadEmbeddedResource(frame))
        {
            if (update.Replace && frame.LocalName == "object")
            {
                StartObjectFallback(parentRealm, frame);
            }
            return;
        }
        LoadSubframe(parentRealm, frame, update.Blob);
    }

    private static bool IsEmbeddedResourceRendered(JsRealm parentRealm, Element frame)
    {
        var layout = WindowBinding.LayoutHostForRealm(parentRealm);
        for (Element? current = frame; current is not null; current = current.ParentElement)
        {
            if (layout?.GetComputedProperty(current, "display") == "none")
            {
                return false;
            }
        }
        return true;
    }
}
