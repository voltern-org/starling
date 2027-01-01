// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>The HTML §4.11.4 members of <c>HTMLDialogElement</c>.</summary>
internal static partial class DialogBindings
{
    private static partial JsValue GetHTMLDialogElementReturnValue(JsRealm realm, Element self, JsObject wrapper) =>
        JsValue.String(HtmlDialog.ReturnValue(self));

    private static partial void SetHTMLDialogElementReturnValue(JsRealm realm, Element self, JsObject wrapper, JsValue value) =>
        HtmlDialog.SetReturnValue(self, IdlMarshal.ToDomString(realm, value));

    private static partial JsValue GetHTMLDialogElementClosedBy(JsRealm realm, Element self, JsObject wrapper) =>
        JsValue.String(HtmlDialog.ClosedBy(self));

    private static partial void SetHTMLDialogElementClosedBy(JsRealm realm, Element self, JsObject wrapper, JsValue value) =>
        self.SetAttribute("closedby", IdlMarshal.ToDomString(realm, value));

    private static partial JsValue HTMLDialogElementShow(JsRealm realm, Element self, JsObject wrapper) =>
        Run(realm, () => HtmlDialog.Show(self));

    private static partial JsValue HTMLDialogElementShowModal(JsRealm realm, Element self, JsObject wrapper)
    {
        var result = Run(realm, () => HtmlDialog.ShowModal(self));
        PopoverBindings.FlushTopLayerStyle(realm, self);
        return result;
    }

    private static partial JsValue HTMLDialogElementClose(JsRealm realm, Element self, JsObject wrapper, string? @returnValue)
    {
        var result = Run(realm, () => HtmlDialog.Close(self, @returnValue));
        PopoverBindings.FlushTopLayerStyle(realm, self);
        return result;
    }

    private static partial JsValue HTMLDialogElementRequestClose(JsRealm realm, Element self, JsObject wrapper, string? @returnValue) =>
        Run(realm, () => HtmlDialog.RequestClose(self, @returnValue));

    private static JsValue Run(JsRealm realm, Action action)
    {
        try
        {
            action();
        }
        catch (DomException ex)
        {
            throw IdlMarshal.Translate(realm, ex);
        }

        return JsValue.Undefined;
    }
}
