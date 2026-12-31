// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cssom;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class CssomBindings
{
    // CSS Functions 1 §4. Each call returns fresh dictionaries. Omit
    // defaultValue entirely when the parameter has no default.
    private static partial JsValue CSSFunctionRuleGetParameters(JsRealm realm, CssomFunctionRule self, JsObject wrapper)
    {
        var parameters = new JsArray(realm);
        foreach (var (name, type, fallback) in self.GetParameters())
        {
            var result = new JsObject(realm.ObjectPrototype);
            result.Set("name", JsValue.String(name));
            result.Set("type", JsValue.String(type));
            if (fallback is not null)
            {
                result.Set("defaultValue", JsValue.String(fallback));
            }
            parameters.Push(JsValue.Object(result));
        }
        return JsValue.Object(parameters);
    }
}
