// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Hosting;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Loop;
using Starling.Net.Permissions;

namespace Starling.Bindings;

/// <summary>Fullscreen requests use the viewport supplied by the host. The
/// document owns the top layer and the window queues the change events.</summary>
internal static partial class FullscreenBindings
{
    private static readonly ConditionalWeakTable<JsRealm, Host> Hosts = new();
    private static readonly ConditionalWeakTable<Document, List<(string Type, Element Element)>> PendingEvents = new();

    internal static void Install(JsRuntime runtime, WebEventLoop loop)
        => Hosts.AddOrUpdate(runtime.Realm, new Host(runtime, loop));

    internal static void Attach(JsRealm realm)
    {
        if (!IdlInterfaces.TryBeginGroup(realm, "FullscreenEvents"))
        {
            return;
        }
        Install(realm);
        AttachEvents<Element>("Element");
        AttachEvents<Document>("Document");

        void AttachEvents<T>(string name) where T : EventTarget
        {
            var prototype = IdlInterfaces.ExistingPrototype(realm, name);
            EventTargetBinding.DefineEventHandlerAccessor<T>(realm, prototype, name, "fullscreenchange");
            EventTargetBinding.DefineEventHandlerAccessor<T>(realm, prototype, name, "fullscreenerror");
        }
    }

    private static bool Allowed(Document document)
        => DocumentPermissionsPolicies.IsAllowedToUse(document, PolicyControlledFeature.Fullscreen);

    private static partial JsValue DocumentFullscreenEnabled(JsRealm realm, Document self, JsObject wrapper)
        => JsValue.Boolean(Allowed(self));

    private static partial JsValue DocumentFullscreen(JsRealm realm, Document self, JsObject wrapper)
        => JsValue.Boolean(HtmlFullscreen.Current(self) is not null);

    private static partial JsValue DocumentFullscreenElement(JsRealm realm, Document self, JsObject wrapper)
        => FullscreenElement(realm, self);

    private static partial JsValue ShadowRootFullscreenElement(JsRealm realm, ShadowRoot self, JsObject wrapper)
        => FullscreenElement(realm, self);

    private static JsValue FullscreenElement(JsRealm realm, Node root)
        => HtmlFullscreen.Retarget(root) is { } element ? JsValue.Object(DomWrappers.Wrap(realm, element)) : JsValue.Null;

    private static bool Ready(Document document, Element element)
        => element.OwnerDocument == document && element.IsConnected && Allowed(document) && !HtmlPopover.IsOpen(element);

    private static bool Eligible(Element element) => element.Namespace switch
    {
        Element.HtmlNamespace => element.LocalName != "dialog",
        Dom.Svg.SvgElement.SvgNamespace => element.LocalName == "svg",
        "http://www.w3.org/1998/Math/MathML" => element.LocalName == "math",
        _ => false,
    };

    private static partial JsValue ElementRequestFullscreen(JsRealm realm, Element self, JsValue[] args)
    {
        var lockKeys = ToFullscreenOptions(realm, IdlMarshal.Argument(args, 0));
        if (self.OwnerDocument is not { } document || WindowBinding.ActiveRealm(document) is not { } window
            || !DocumentPermissionsPolicies.IsFullyActive(document))
        {
            throw new JsThrow(realm.NewTypeError("The document is not fully active."));
        }

        if (!Eligible(self) || !Ready(document, self) || !WindowBinding.HasTransientActivation(window))
        {
            Queue(document, "fullscreenerror", self);
            throw new JsThrow(realm.NewTypeError("The element cannot enter fullscreen."));
        }

        WindowBinding.ConsumeActivation(window);
        var promise = new JsPromise(realm.PromisePrototype);
        Post(window, () =>
        {
            if (!Ready(document, self) || !WindowBinding.IsActiveDocument(window, document))
            {
                Queue(document, "fullscreenerror", self);
                PromiseCtor.Reject(realm, promise, realm.NewTypeError("The element is no longer ready for fullscreen."));
                return;
            }

            // The document with the request also causes its embedding frames
            // to enter fullscreen, without setting the direct iframe flag.
            var current = self;
            for (var owner = document; ; )
            {
                var direct = current == self && current is { Namespace: Element.HtmlNamespace, LocalName: "iframe" };
                if (HtmlFullscreen.Enter(owner, current, direct, current == self && lockKeys, Exit, Time))
                {
                    Queue(owner, "fullscreenchange", current);
                }
                if (!current.IsConnected || current.OwnerDocument != owner
                    || FrameContext.FrameOf(owner) is not { OwnerDocument: { } parent } frame)
                {
                    break;
                }
                owner = parent;
                current = frame;
            }
            PromiseCtor.Resolve(realm, promise, JsValue.Undefined);
        });
        return JsValue.Object(promise);
    }

    private static partial JsValue DocumentExitFullscreen(JsRealm realm, Document self, JsObject wrapper)
    {
        if (WindowBinding.ActiveRealm(self) is not { } window || !DocumentPermissionsPolicies.IsFullyActive(self)
            || HtmlFullscreen.Current(self) is null)
        {
            throw new JsThrow(realm.NewTypeError("The document is not in fullscreen."));
        }

        // Overlapping requests can both start while the same layer is still active.
        var promise = new JsPromise(realm.PromisePrototype);
        Post(window, () =>
        {
            Exit(self, false);
            PromiseCtor.Resolve(realm, promise, JsValue.Undefined);
        });
        return JsValue.Object(promise);
    }

    // A fullscreen operation belongs to the top-level viewport. Removing
    // the requesting frame stops its own task queue, but the caller still
    // observes the operation's result from the original realm.
    private static void Post(JsRealm window, Action task)
    {
        var top = WindowProxies.TopOf(window);
        if (top != window && WindowBinding.RuntimeForRealm(window) is { } runtime)
        {
            WindowEventLoop.Post(top, () => runtime.WithActiveVm(task));
        }
        else
        {
            WindowEventLoop.Post(window, task);
        }
    }

    private static long Time(Document document)
        => WindowBinding.ActiveRealm(document) is { } window && Hosts.TryGetValue(window, out var host)
            ? host.Loop.NowMilliseconds : Environment.TickCount64;

    private static void Exit(Document document, bool full)
    {
        if (HtmlFullscreen.Current(document) is not { } active)
        {
            return;
        }

        // Fullscreen §3 steps 7 and 11–12. Removing the top entry immediately
        // reveals the one below it. A fresh exit then uses the remaining stack.
        if (!full && !active.IsConnected && HtmlFullscreen.Depth(document) > 1)
        {
            HtmlFullscreen.Leave(document, active);
            if (WindowBinding.ActiveRealm(document) is { } realm)
            {
                WindowEventLoop.Post(realm, () => Exit(document, false));
            }
            Queue(document, "fullscreenchange", active);
            return;
        }

        var documents = new List<Document> { document };
        while (FrameContext.FrameOf(documents[^1]) is { OwnerDocument: { } parent } && !documents.Contains(parent))
        {
            documents.Add(parent);
        }

        // A user close request fully exits the top-level traversable.
        if (full && documents.Count > 1 && HtmlFullscreen.Current(documents[^1]) is not null)
        {
            document = documents[^1];
            documents.Clear();
            documents.Add(document);
        }
        var chain = new int[documents.Count];
        for (var i = 0; i < documents.Count; ++i)
        {
            var owner = documents[i];
            chain[i] = HtmlFullscreen.Depth(owner)
                | (FrameContext.FrameOf(owner) is { } frame && HtmlFullscreen.IsDirectFrame(frame) ? 4 : 0);
        }
        HtmlFullscreen.PlanExit(chain, full);

        // A simple top-level document exits as a unit, including all active descendants.
        if (chain[^1] == 2)
        {
            document = documents[^1];
            Leave(document, true);
        }
        else
        {
            for (var i = 0; i < chain.Length && chain[i] != 0; ++i)
            {
                Leave(documents[i], chain[i] == 2);
            }
        }

        if (WindowBinding.ActiveRealm(document) is { } window)
        {
            foreach (var frame in IFrameBinding.DescendantWindows(window))
            {
                Leave(WindowBinding.AssociatedDocument(frame), true);
            }
        }

        static void Leave(Document owner, bool all)
        {
            if (HtmlFullscreen.Current(owner) is not { } element)
            {
                return;
            }
            Queue(owner, "fullscreenchange", element);
            if (all)
            {
                HtmlFullscreen.LeaveAll(owner);
            }
            else
            {
                HtmlFullscreen.Leave(owner, element);
            }
        }
    }

    internal static void Unload(Document document)
    {
        if (HtmlFullscreen.Current(document) is not null)
        {
            Exit(document, true);
        }
        PendingEvents.Remove(document);
    }

    private static void Queue(Document document, string type, Element element)
    {
        if (WindowBinding.ActiveRealm(document) is not { } window)
        {
            return;
        }
        var pending = PendingEvents.GetOrCreateValue(document);
        if (pending.Count == 0)
        {
            if (Hosts.TryGetValue(window, out var host))
            {
                host.Loop.QueueRenderingStep(() => RunFullscreenSteps(host.Runtime, document));
            }
            else if (WindowBinding.RuntimeForRealm(window) is { } runtime)
            {
                WindowEventLoop.Post(window, () => RunFullscreenSteps(runtime, document));
            }
        }
        if (!pending.Contains((type, element)))
        {
            pending.Add((type, element));
        }
    }

    // Web IDL §3.2.17: read the members in lexicographic order.
    private static bool ToFullscreenOptions(JsRealm realm, JsValue value)
    {
        var options = IdlMarshal.ToDictionary(realm, value, "FullscreenOptions");
        var keyboard = RequireEnum(realm, IdlMarshal.DictionaryMember(realm, options, "keyboardLock"), "FullscreenKeyboardLock", "none", "browser");
        RequireEnum(realm, IdlMarshal.DictionaryMember(realm, options, "navigationUI"), "FullscreenNavigationUI", "auto", "show", "hide");
        return keyboard == "browser";
    }

    private static string RequireEnum(JsRealm realm, JsValue value, string type, params string[] allowed)
    {
        if (value.IsUndefined)
        {
            return allowed[0];
        }

        var text = IdlMarshal.ToDomString(realm, value);
        if (Array.IndexOf(allowed, text) < 0)
        {
            throw new JsThrow(realm.NewTypeError($"The value '{text}' is not a valid enum value of type {type}."));
        }
        return text;
    }

    // Fullscreen §2 "run the fullscreen steps" for a document.
    private static void RunFullscreenSteps(JsRuntime runtime, Document document)
    {
        if (!PendingEvents.TryGetValue(document, out var pending))
        {
            return;
        }

        var events = pending.ToArray();
        pending.Clear();
        runtime.WithActiveVm(() =>
        {
            foreach (var (type, element) in events)
            {
                EventTarget target = element.IsConnected && ReferenceEquals(element.OwnerDocument, document) ? element : document;
                var fired = new Event(type, new EventInit(Bubbles: true, Composed: true))
                {
                    IsTrusted = true,
                };
                target.DispatchEvent(fired);
            }
        });
    }

    private sealed record Host(JsRuntime Runtime, WebEventLoop Loop);
}
