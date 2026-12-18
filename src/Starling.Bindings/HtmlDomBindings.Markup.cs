// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Html;
using Starling.Js.Runtime;

namespace Starling.Bindings;

// HTML §8.5.5 to §8.5.7, the legacy markup sinks. Each makes its own parser
// options with runScripts false, and a Trusted Types default policy can
// change them: add a sanitizer, or let the scripts run.
internal static partial class HtmlDomBindings
{
    private static partial JsValue GetElementInnerHTML(JsRealm realm, Element self, JsObject wrapper) => JsValue.String(self.InnerHTML);

    private static partial void SetElementInnerHTML(JsRealm realm, Element self, JsObject wrapper, JsValue value)
    {
        var markup = LegacyMarkupOf(realm, TrustedTypeSinks.ToHtmlInputNullAsEmpty(realm, value), self, "Element innerHTML");
        self.SetInnerHTML(markup.Html, markup.Sanitizer, markup.RunScripts);
    }

    private static partial JsValue GetElementOuterHTML(JsRealm realm, Element self, JsObject wrapper) => JsValue.String(self.OuterHTML);

    private static partial void SetElementOuterHTML(JsRealm realm, Element self, JsObject wrapper, JsValue value)
    {
        var markup = LegacyMarkupOf(realm, TrustedTypeSinks.ToHtmlInputNullAsEmpty(realm, value), self, "Element outerHTML");
        self.SetOuterHTML(markup.Html, markup.Sanitizer, markup.RunScripts);
    }

    private static partial JsValue ElementInsertAdjacentHTML(JsRealm realm, Element self, JsValue[] args)
    {
        var position = IdlMarshal.ToDomString(realm, args[0]);
        var markup = LegacyMarkupOf(realm, TrustedTypeSinks.ToHtmlInput(realm, args[1]), self, "Element insertAdjacentHTML");
        self.InsertAdjacentHTML(position, markup.Html, markup.Sanitizer, markup.RunScripts);
        return JsValue.Undefined;
    }

    private static partial JsValue GetShadowRootInnerHTML(JsRealm realm, ShadowRoot self, JsObject wrapper) => JsValue.String(self.InnerHTML);

    private static partial void SetShadowRootInnerHTML(JsRealm realm, ShadowRoot self, JsObject wrapper, JsValue value)
    {
        var markup = LegacyMarkupOf(realm, TrustedTypeSinks.ToHtmlInputNullAsEmpty(realm, value), self, "ShadowRoot innerHTML");
        self.SetInnerHTML(markup.Html, markup.Sanitizer, markup.RunScripts);
    }

    private static LegacyMarkup LegacyMarkupOf(JsRealm realm, SinkInput input, Node receiver, string sink) =>
        TrustedParserOptions.CompliantLegacyInput(realm, input, receiver.OwnerDocument, runScripts: false, sink);
}
