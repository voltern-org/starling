// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;
using Starling.Net.Http;

namespace Starling.Bindings;

internal static partial class HeadersBindings
{
    private static partial HttpHeaders ConstructHeaders(JsRealm realm, JsValue[] args) => FromInit(realm, IdlMarshal.Argument(args, 0));

    internal static HttpHeaders FromInit(JsRealm realm, JsValue init)
    {
        var headers = new HttpHeaders();
        if (!init.IsUndefined)
        {
            try
            {
                foreach (var (name, value) in IdlStringPairs.Convert(realm, init, IdlMarshal.ToByteString))
                {
                    headers.Append(name, value);
                }
            }
            catch (InvalidHeaderException ex)
            {
                throw new JsThrow(realm.NewTypeError(ex.Message));
            }
        }

        return headers;
    }
}
