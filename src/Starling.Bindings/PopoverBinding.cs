// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>The HTML §6.12 popover members of <c>HTMLElement</c>.</summary>
internal static partial class PopoverBindings
{
    /// <summary>Queues a toggle event task on the session's loop. A realm with
    /// no loop runs it as a microtask, so it still runs after the caller.</summary>
    internal static void QueueTask(JsRealm realm, Action task)
    {
        if (!MessagingBinding.TryQueueTask(realm, task))
        {
            realm.Microtasks.Enqueue(task);
        }
    }

    private static partial JsValue HTMLElementShowPopover(JsRealm realm, Element self, JsValue[] args)
    {
        var options = Dictionary(realm, IdlMarshal.Argument(args, 0), "showPopover");
        var source = Source(realm, options, "showPopover");
        Run(realm, () => HtmlPopover.ShowPopover(self, source));
        FlushTopLayerStyle(realm, self);
        return JsValue.Undefined;
    }

    private static partial JsValue HTMLElementHidePopover(JsRealm realm, Element self, JsObject wrapper)
    {
        Run(realm, () => HtmlPopover.HidePopover(self));
        FlushTopLayerStyle(realm, self);
        return JsValue.Undefined;
    }

    private static partial JsValue HTMLElementTogglePopover(JsRealm realm, Element self, JsValue[] args)
    {
        var argument = IdlMarshal.Argument(args, 0);
        bool? force = null;
        Element? source = null;
        if (argument.IsNullish || argument.IsObject)
        {
            var options = Dictionary(realm, argument, "togglePopover");
            source = Source(realm, options, "togglePopover");
            if (options?.Get("force") is { IsUndefined: false } forceValue)
            {
                force = JsValue.ToBoolean(forceValue);
            }
        }
        else
        {
            force = JsValue.ToBoolean(argument);
        }

        var result = false;
        Run(realm, () => result = HtmlPopover.TogglePopover(self, force, source));
        FlushTopLayerStyle(realm, self);
        return JsValue.Boolean(result);
    }

    // CSS Position 4 §3.4 lets an overlay transition hold a popover in the top
    // layer. Resolve the style and top layer membership before the next script
    // statement, as its before-change style would otherwise be skipped.
    internal static void FlushTopLayerStyle(JsRealm realm, Element element)
    {
        if (WindowBinding.LayoutHostForRealm(realm) is not { } host)
        {
            return;
        }

        var document = element.OwnerDocument;
        for (var pass = 0; pass < 3; pass++)
        {
            host.FlushStyle();
            if (document is null || !document.ConsumeTopLayerRenderingChanged())
            {
                break;
            }

            document.InvalidateTopLayerRendering();
        }
    }

    private static partial JsValue GetHTMLElementPopover(JsRealm realm, Element self, JsObject wrapper) =>
        HtmlPopover.Keyword(self) is { } keyword ? JsValue.String(keyword) : JsValue.Null;

    private static partial void SetHTMLElementPopover(JsRealm realm, Element self, JsObject wrapper, JsValue value)
    {
        if (value.IsNull)
        {
            self.RemoveAttribute("popover");
        }
        else
        {
            self.SetAttribute("popover", IdlMarshal.ToDomString(realm, value));
        }
    }

    private static JsObject? Dictionary(JsRealm realm, JsValue value, string operation)
    {
        if (value.IsNullish)
        {
            return null;
        }

        return value.IsObject
            ? value.AsObject
            : throw new JsThrow(realm.NewTypeError($"Failed to execute '{operation}' on 'HTMLElement': The provided value is not of type 'ShowPopoverOptions'."));
    }

    private static Element? Source(JsRealm realm, JsObject? options, string operation)
    {
        if (options?.Get("source") is not { IsUndefined: false } value)
        {
            return null;
        }

        return DomWrappers.UnwrapElement(value) is { Namespace: Element.HtmlNamespace } element
            ? element
            : throw new JsThrow(realm.NewTypeError($"Failed to execute '{operation}' on 'HTMLElement': source is not of type 'HTMLElement'."));
    }

    private static void Run(JsRealm realm, Action action)
    {
        try
        {
            action();
        }
        catch (DomException ex)
        {
            throw IdlMarshal.Translate(realm, ex);
        }
    }
}
