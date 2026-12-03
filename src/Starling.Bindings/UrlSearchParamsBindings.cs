// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;
using Starling.Url;

namespace Starling.Bindings;

internal static partial class UrlSearchParamsBindings
{
    private static partial UrlSearchParams ConstructURLSearchParams(JsRealm realm, JsValue[] args)
    {
        var init = IdlMarshal.Argument(args, 0);
        if (!init.IsObject)
        {
            return new UrlSearchParams(init.IsUndefined ? "" : IdlMarshal.ToUsvString(realm, init));
        }

        var result = new UrlSearchParams("");
        foreach (var (name, value) in IdlStringPairs.Convert(realm, init, IdlMarshal.ToUsvString))
        {
            result.Append(name, value);
        }

        return result;
    }
}
