// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>The nonstandard <c>window.find()</c>, which no Web IDL defines, so tools/Starling.IdlGen does not
/// bind it. The arguments follow Chrome and Firefox:
/// <c>find(string, caseSensitive, backwards, wrapAround, wholeWord, searchInFrames, showDialog)</c>. The last
/// three are accepted and have no effect.</summary>
internal static class WindowFindBinding
{
    public static void Install(JsRealm realm, JsObject global)
    {
        var find = new JsNativeFunction(realm, "find", 0, (_, args) =>
        {
            var text = args.Length > 0 ? IdlMarshal.ToDomString(realm, args[0]) : string.Empty;
            var options = new WindowFindOptions(
                CaseSensitive: JsValue.ToBoolean(IdlMarshal.Argument(args, 1)),
                Backwards: JsValue.ToBoolean(IdlMarshal.Argument(args, 2)),
                WrapAround: JsValue.ToBoolean(IdlMarshal.Argument(args, 3)));

            // Script listeners run inside this call, so events dispatch directly.
            return JsValue.Boolean(WindowFind.Find(WindowBinding.AssociatedDocument(realm), text, options,
                static (target, @event) => target.DispatchEvent(@event)));
        }, isConstructor: false);
        global.DefineOwnProperty("find", EventTargetBinding.IdlOperationProperty(JsValue.Object(find)));
    }
}
