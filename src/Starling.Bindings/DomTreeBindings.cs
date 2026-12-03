// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class DomTreeBindings
{
    private static partial JsValue ElementSetAttribute(JsRealm realm, Element self, JsValue[] args)
    {
        string name = IdlMarshal.RequireString(realm, args, 0, "setAttribute", 2);
        string value = IdlMarshal.RequireString(realm, args, 1, "setAttribute", 2);
        self.SetAttribute(name, value);
        NodeBindings.AfterReflectedAttributeSet(realm, self, name);
        return JsValue.Undefined;
    }

    private static partial JsValue ElementAttributes(JsRealm realm, Element self, JsObject wrapper)
    {
        var value = wrapper.Get("__attributes__");
        if (value.IsUndefined)
        {
            value = JsValue.Object(new JsNamedNodeMapObject(realm, self));
            wrapper.Set("__attributes__", value);
        }

        return value;
    }

    private static partial JsValue ElementClassList(JsRealm realm, Element self, JsObject wrapper)
    {
        var value = wrapper.Get("__classList__");
        if (value.IsUndefined)
        {
            value = JsValue.Object(NodeBindings.BuildDomTokenList(realm, self));
            wrapper.Set("__classList__", value);
        }

        return value;
    }
}
