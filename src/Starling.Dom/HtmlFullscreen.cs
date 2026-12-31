// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom.Events;

namespace Starling.Dom;

/// <summary>Fullscreen §2. The top layer orders elements. A fullscreen flag
/// distinguishes fullscreen entries from dialogs and popovers in that layer.</summary>
internal static class HtmlFullscreen
{
    private static readonly ConditionalWeakTable<Element, Flags> Elements = [];

    private sealed class Flags(bool frame, bool lockKeys, Action<Document, bool> exit, Func<Document, long> time)
    {
        public bool DirectFrame { get; } = frame;
        public bool LockKeys { get; set; } = lockKeys;
        public Action<Document, bool> Exit { get; } = exit;
        public Func<Document, long> Time { get; } = time;
        public long? EscapeStarted { get; set; }
    }

    public static Element? Current(Document document)
    {
        var layer = document.TopLayer;
        for (var i = layer.Count - 1; i >= 0; --i)
        {
            if (Elements.TryGetValue(layer[i], out _))
            {
                return layer[i];
            }
        }
        return null;
    }

    public static Element? Retarget(Node root)
    {
        if (root is ShadowRoot { Host.IsConnected: false } || (root as Document ?? root.OwnerDocument) is not { } document)
        {
            return null;
        }

        var candidate = ShadowIncluding.Retarget(Current(document), root) as Element;
        return candidate?.GetRootNode(default) == root ? candidate : null;
    }

    public static bool IsFlagged(Element element)
        => element.OwnerDocument is { TopLayer.Count: > 0 } && Elements.TryGetValue(element, out _);

    public static bool Matches(Element element)
        => IsFlagged(element) || (element.ShadowRoot is not null && element.OwnerDocument is { } doc
            && ReferenceEquals(ShadowIncluding.Retarget(Current(doc), element), element));

    public static bool IsDirectFrame(Element frame) => Elements.TryGetValue(frame, out var flags) && flags.DirectFrame;

    public static bool Enter(Document document, Element element, bool directFrame, bool lockKeys,
        Action<Document, bool> exit, Func<Document, long> time)
    {
        var previous = Current(document);
        if (previous == element)
        {
            if (Elements.TryGetValue(element, out var flags))
            {
                flags.LockKeys = lockKeys;
                flags.EscapeStarted = null;
            }
            return false;
        }

        HtmlPopover.HidePopoversOutside(element);
        // A beforetoggle listener can detach the target after the request
        // succeeded. The change event still belongs to the original document.
        if (!element.IsConnected || element.OwnerDocument != document)
        {
            return true;
        }
        Elements.AddOrUpdate(element, new Flags(directFrame || IsDirectFrame(element), lockKeys, exit, time));
        document.AddToTopLayer(element);
        Changed(element);
        if (previous is not null)
        {
            InvalidateHosts(previous);
        }
        else
        {
            document.NotifyStyleSheetsChanged();
        }
        return true;
    }

    public static void Leave(Document document, Element element)
    {
        Elements.Remove(element);
        document.RemoveFromTopLayer(element);
        Changed(element);
        if (Current(document) is { } current)
        {
            InvalidateHosts(current);
        }
        else
        {
            document.NotifyStyleSheetsChanged();
        }
    }

    public static void LeaveAll(Document document)
    {
        var layer = document.TopLayer;
        for (var i = layer.Count - 1; i >= 0; --i)
        {
            if (Elements.TryGetValue(layer[i], out _))
            {
                Leave(document, layer[i]);
            }
        }
    }

    private static void Changed(Element element)
    {
        element.NoteStatePseudoClassChange(ElementStatePseudoClass.Fullscreen);
        element.NoteStatePseudoClassChange(ElementStatePseudoClass.Modal);
        InvalidateHosts(element);
    }

    private static void InvalidateHosts(Element element)
    {
        for (var node = element; node.GetRootNode(default) is ShadowRoot root; node = root.Host)
        {
            root.Host.NoteStatePseudoClassChange(ElementStatePseudoClass.Fullscreen);
        }
    }

    public static void Removed(Node removed, Document document)
    {
        if (document.TopLayer.Count == 0 || Current(document) is null)
        {
            return;
        }
        Remove(removed);
        foreach (var descendant in removed.ShadowIncludingDescendants())
        {
            Remove(descendant);
        }

        void Remove(Node node)
        {
            if (node is not Element element || !Elements.TryGetValue(element, out var flags))
            {
                return;
            }

            if (Current(document) == element)
            {
                flags.Exit(document, false);
            }
            else
            {
                Leave(document, element);
            }
        }
    }

    // A close request exits fullscreen ahead of any close watchers. During
    // a keyboard lock, reserve a held Escape for the user even if a script
    // cancels the event. No platform-level key grab is involved.
    public static bool HandleEscape(Document document, KeyboardEvent key)
    {
        if (Current(document) is not { } element || !Elements.TryGetValue(element, out var flags))
        {
            return false;
        }
        if (flags.LockKeys)
        {
            var now = flags.Time(document);
            if (key.Type == "keydown")
            {
                flags.EscapeStarted ??= now;
            }
            var held = flags.EscapeStarted is { } start && now - start >= 1500;
            if (key.Type == "keyup")
            {
                flags.EscapeStarted = null;
            }
            if (!held)
            {
                return true;
            }
        }
        else if (key.Type == "keyup")
        {
            return false;
        }

        flags.Exit(document, true);
        return true;
    }

    public static int Depth(Document document)
    {
        var count = 0;
        foreach (var element in document.TopLayer)
        {
            if (Elements.TryGetValue(element, out _) && ++count == 2)
            {
                break;
            }
        }
        return count;
    }

    // Fullscreen §2, collect documents to unfullscreen. A simple document
    // can exit through its embedding frame unless that frame entered
    // fullscreen directly. At the top, a simple document clears the tree.
    public static void PlanExit(Span<int> chain, bool full)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.FullscreenExit(chain, full ? 1 : 0) is true)
        {
            return;
        }
#endif
        var ascend = true;
        for (var i = 0; i < chain.Length; ++i)
        {
            var entry = chain[i];
            var depth = entry & 3;
            if (!ascend || depth == 0)
            {
                chain[i..].Clear();
                break;
            }

            var force = full && i == 0;
            chain[i] = force ? 2 : 1;
            if (i == chain.Length - 1 && (force || depth == 1))
            {
                chain.Fill(2);
                break;
            }
            ascend = (force || depth == 1) && (entry & 4) == 0;
        }
    }
}
