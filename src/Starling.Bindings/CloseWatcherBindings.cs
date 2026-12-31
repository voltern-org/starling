// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class CloseWatcherBindings
{
    internal static void Attach(JsRealm realm, Document document)
    {
        // Direct WindowBinding hosts can install a realm without opening a navigable.
        HtmlCloseWatcher.Configure(document, DocumentPermissionsPolicies.IsFullyActive(document)
            ? DocumentPermissionsPolicies.IsFullyActive
            : static owner => WindowBinding.ActiveRealm(owner) is not null, ConsumeHistoryActivation);
        if (!IdlInterfaces.TryBeginGroup(realm, "CloseWatcherEvents"))
        {
            return;
        }

        Install(realm);
        IdlInterfaces.RegisterWrapper<HtmlCloseWatcher>(realm, (prototype, watcher) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, watcher);
            EventTargetBinding.BindWrapper(wrapper, watcher);
            return wrapper;
        });
        var prototype = IdlInterfaces.ExistingPrototype(realm, "CloseWatcher");
        EventTargetBinding.DefineEventHandlerAccessor<HtmlCloseWatcher>(realm, prototype, "CloseWatcher", "cancel");
        EventTargetBinding.DefineEventHandlerAccessor<HtmlCloseWatcher>(realm, prototype, "CloseWatcher", "close");
    }

    private static partial Func<HtmlCloseWatcher> ConstructCloseWatcher(JsRealm realm, JsValue[] args)
    {
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "CloseWatcherOptions");
        var member = IdlMarshal.DictionaryMember(realm, options, "signal");
        var signal = member.IsUndefined ? null : AbortSignalObject.Require(realm, member);
        return () =>
        {
            var document = WindowBinding.AssociatedDocument(realm);
            if (!HtmlCloseWatcher.FullyActive(document))
            {
                throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The document is not fully active.");
            }

            var watcher = new HtmlCloseWatcher(document);
            if (signal is not null)
            {
                if (signal.Add(_ => watcher.Destroy()) is { } registration)
                {
                    watcher.OnDestroy = registration.Remove;
                }
                else
                {
                    watcher.Destroy();
                }
            }
            return watcher;
        };
    }

    // HTML §6.4. History activation is shared across the active traversable.
    // Cancelling a close request does not consume transient activation.
    private static void ConsumeHistoryActivation(Document document)
    {
        if (WindowBinding.ActiveRealm(document) is not { } realm)
        {
            return;
        }
        var top = WindowProxies.TopOf(realm);
        HtmlCloseWatcher.ConsumeHistoryActivation(WindowBinding.AssociatedDocument(top));
        foreach (var frame in IFrameBinding.DescendantWindows(top))
        {
            HtmlCloseWatcher.ConsumeHistoryActivation(WindowBinding.AssociatedDocument(frame));
        }
    }
}
