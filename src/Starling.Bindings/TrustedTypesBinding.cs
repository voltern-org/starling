// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class TrustedTypesBindings
{
    // Trusted Types §2.3.2 createPolicy().
    private static partial JsValue TrustedTypePolicyFactoryCreatePolicy(JsRealm realm, TrustedTypePolicyFactory self, JsValue[] args)
    {
        var name = IdlMarshal.ToDomString(realm, args[0]);
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "TrustedTypePolicyOptions");
        var callbacks = new Dictionary<TrustedTypeKind, TrustedTypeCallback>();
        // Web IDL §3.2.17: members in lexicographical order.
        AddCallback(realm, options, "createHTML", TrustedTypeKind.Html, callbacks);
        var createParserOptions = IdlMarshal.DictionaryMember(realm, options, "createParserOptions");
        if (!createParserOptions.IsUndefined && !AbstractOperations.IsCallable(createParserOptions))
        {
            throw new JsThrow(realm.NewTypeError(
                "Failed to read the 'createParserOptions' property from 'TrustedTypePolicyOptions': The provided value is not a function."));
        }

        AddCallback(realm, options, "createScript", TrustedTypeKind.Script, callbacks);
        AddCallback(realm, options, "createScriptURL", TrustedTypeKind.ScriptUrl, callbacks);
        return self.CreatePolicy(name, callbacks) switch
        {
            TrustedTypePolicyCreation.Created created => IdlInterfaces.Wrap(realm, WithParserOptions(created.Policy, createParserOptions)),
            TrustedTypePolicyCreation.BlockedByCsp => throw new JsThrow(realm.NewTypeError(
                $"Failed to execute 'createPolicy' on 'TrustedTypePolicyFactory': Policy \"{name}\" disallowed.")),
            TrustedTypePolicyCreation.DuplicateDefault => throw new JsThrow(realm.NewTypeError(
                "Failed to execute 'createPolicy' on 'TrustedTypePolicyFactory': Policy \"default\" already exists.")),
            _ => throw new System.Diagnostics.UnreachableException(),
        };
    }

    private static TrustedTypePolicy WithParserOptions(TrustedTypePolicy policy, JsValue createParserOptions)
    {
        if (createParserOptions.IsObject)
        {
            TrustedParserOptions.SetCallback(policy, createParserOptions.AsObject);
        }

        return policy;
    }

    private static void AddCallback(JsRealm realm, JsObject? options, string member, TrustedTypeKind kind,
        Dictionary<TrustedTypeKind, TrustedTypeCallback> callbacks)
    {
        var callback = IdlMarshal.DictionaryMember(realm, options, member);
        if (callback.IsUndefined)
        {
            return;
        }

        if (!AbstractOperations.IsCallable(callback))
        {
            throw new JsThrow(realm.NewTypeError($"Failed to read the '{member}' property from 'TrustedTypePolicyOptions': The provided value is not a function."));
        }

        callbacks[kind] = (input, arguments) =>
        {
            var callArgs = new JsValue[arguments.Count + 1];
            callArgs[0] = JsValue.String(input);
            for (var i = 0; i < arguments.Count; i++)
            {
                callArgs[i + 1] = arguments[i] switch
                {
                    string text => JsValue.String(text),
                    var value => (JsValue)value,
                };
            }

            var result = AbstractOperations.Call(realm.ActiveVm, callback, JsValue.Undefined, callArgs);
            return result.IsNullish ? null
                : kind == TrustedTypeKind.ScriptUrl ? IdlMarshal.ToUsvString(realm, result)
                : IdlMarshal.ToDomString(realm, result);
        };
    }

    private static partial JsValue TrustedTypePolicyCreateHTML(JsRealm realm, TrustedTypePolicy self, JsValue[] args) =>
        Create(realm, self, TrustedTypeKind.Html, "createHTML", args);

    private static partial JsValue TrustedTypePolicyCreateScript(JsRealm realm, TrustedTypePolicy self, JsValue[] args) =>
        Create(realm, self, TrustedTypeKind.Script, "createScript", args);

    private static partial JsValue TrustedTypePolicyCreateScriptURL(JsRealm realm, TrustedTypePolicy self, JsValue[] args) =>
        Create(realm, self, TrustedTypeKind.ScriptUrl, "createScriptURL", args);

    // Trusted Types §3.2 "create a Trusted Type", with throwIfMissing true.
    private static JsValue Create(JsRealm realm, TrustedTypePolicy self, TrustedTypeKind kind, string member, JsValue[] args)
    {
        var input = IdlMarshal.ToDomString(realm, args[0]);
        if (!self.CanCreate(kind))
        {
            throw new JsThrow(realm.NewTypeError($"Policy '{self.Name}' has no {member} callback."));
        }

        var extra = new object[args.Length - 1];
        for (var i = 1; i < args.Length; i++)
        {
            extra[i - 1] = args[i];
        }

        return IdlInterfaces.Wrap(realm, self.Create(kind, input, extra));
    }

    private static partial JsValue TrustedTypePolicyFactoryIsHTML(JsRealm realm, TrustedTypePolicyFactory self, JsObject wrapper, JsValue @value) =>
        JsValue.Boolean(IdlInterfaces.Unwrap<TrustedHtml>(@value) is not null);

    private static partial JsValue TrustedTypePolicyFactoryIsScript(JsRealm realm, TrustedTypePolicyFactory self, JsObject wrapper, JsValue @value) =>
        JsValue.Boolean(IdlInterfaces.Unwrap<TrustedScript>(@value) is not null);

    private static partial JsValue TrustedTypePolicyFactoryIsScriptURL(JsRealm realm, TrustedTypePolicyFactory self, JsObject wrapper, JsValue @value) =>
        JsValue.Boolean(IdlInterfaces.Unwrap<TrustedScriptUrl>(@value) is not null);

    private static partial JsValue TrustedTypePolicyFactoryGetAttributeType(JsRealm realm, TrustedTypePolicyFactory self, JsObject wrapper,
        string @tagName, string @attribute, string? @elementNs, string? @attrNs) =>
        TypeName(TrustedTypeSinkTable.AttributeType(@tagName, @attribute, @elementNs, @attrNs, TrustedTypeSinks.EventHandlerTest(realm)));

    private static partial JsValue TrustedTypePolicyFactoryGetPropertyType(JsRealm realm, TrustedTypePolicyFactory self, JsObject wrapper,
        string @tagName, string @property, string? @elementNs) =>
        TypeName(TrustedTypeSinkTable.PropertyType(@tagName, @property, @elementNs));

    private static JsValue TypeName(TrustedTypeKind? kind) =>
        kind is { } known ? JsValue.String(TrustedTypeSinkTable.TypeName(known)) : JsValue.Null;
}
