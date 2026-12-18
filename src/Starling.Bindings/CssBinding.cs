using Starling.Css.Cascade;
using Starling.Css.PropertiesValues;
using Starling.Css.Selectors;
using Starling.Css.TypedOm;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// The <c>window.CSS</c> namespace: the CSS Typed OM 1 unit factories,
/// <c>CSS.escape</c>, <c>CSS.supports</c> and <c>CSS.registerProperty</c>.
/// <c>registerProperty</c> applies the same descriptor rules as the
/// <c>@property</c> at-rule parser.
/// </summary>
internal static class CssBinding
{
    public static void Install(JsRealm realm, Dom.Document document)
    {
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(document);
        var global = realm.GlobalObject;

        var css = new JsObject(realm.ObjectPrototype);

        // CSS Typed OM 1 § 4.3.2: each factory returns a new CSSUnitValue in its unit.
        TypedOmBindings.Install(realm);
        foreach (var unit in CssUnitValue.FactoryUnits)
        {
            EventTargetBinding.DefineMethod(realm, css, unit, (_, args) =>
            {
                IdlMarshal.RequireArguments(realm, args, 1, "CSS", unit);
                return IdlInterfaces.Wrap(realm, new CssUnitValue(IdlMarshal.ToDouble(realm, args[0]), unit));
            }, length: 1);
        }

        // CSSOM §2.1 — CSS.escape(ident).
        EventTargetBinding.DefineMethod(realm, css, "escape", (_, args) =>
        {
            IdlMarshal.RequireArguments(realm, args, 1, "CSS", "escape");
            return JsValue.String(SelectorSerializer.SerializeIdent(IdlMarshal.ToDomString(realm, args[0])));
        }, length: 1);

        // CSS Properties and Values API 1 §3.1 — CSS.registerProperty(definition)
        // registers into the document's registry, which its style engines read.
        var registry = CustomPropertyRegistry.For(document);
        EventTargetBinding.DefineMethod(realm, css, "registerProperty", (_, args) =>
        {
            // WebIDL §3.2.17: a PropertyDefinition dictionary with the required
            // members name and inherits.
            var def = args.Length > 0 && args[0].IsObject ? args[0].AsObject : null;
            if (args.Length > 0 && !args[0].IsNullish && def is null)
            {
                throw new JsThrow(realm.NewTypeError("CSS.registerProperty: the definition is not an object."));
            }

            var nameValue = def?.Get("name") ?? JsValue.Undefined;
            var inheritsValue = def?.Get("inherits") ?? JsValue.Undefined;
            if (nameValue.IsUndefined || inheritsValue.IsUndefined)
            {
                throw new JsThrow(realm.NewTypeError("CSS.registerProperty: name and inherits are required."));
            }

            var name = IdlMarshal.ToDomString(realm, nameValue);
            var syntaxValue = def!.Get("syntax");
            var syntax = syntaxValue.IsUndefined ? "*" : IdlMarshal.ToDomString(realm, syntaxValue);
            var inherits = JsValue.ToBoolean(inheritsValue);
            var initialValue = def.Get("initialValue");
            var initial = initialValue.IsUndefined ? null : IdlMarshal.ToDomString(realm, initialValue);

            return registry.Register(name, syntax, inherits, initial) switch
            {
                RegistrationOutcome.Registered => JsValue.Undefined,
                RegistrationOutcome.AlreadyRegistered => throw DomExceptionBinding.Throw(
                    realm, "InvalidModificationError", $"CSS.registerProperty: {name} is already registered."),
                _ => throw DomExceptionBinding.Throw(
                    realm, "SyntaxError", $"CSS.registerProperty: the definition of {name} is invalid."),
            };
        }, length: 1);

        // CSSOM §6.5.1 — CSS.supports(property, value) and CSS.supports(conditionText).
        EventTargetBinding.DefineMethod(realm, css, "supports", (_, args) =>
        {
            if (args.Length == 0)
            {
                throw new JsThrow(realm.NewTypeError("CSS.supports requires an argument"));
            }

            var first = IdlMarshal.ToDomString(realm, args[0]);
            return JsValue.Boolean(args.Length >= 2 && !args[1].IsUndefined
                ? SupportsEvaluator.Supports(first, IdlMarshal.ToDomString(realm, args[1])) : SupportsEvaluator.Supports(first));
        }, length: 1);

        // WebIDL §3.7.3 — a namespace object has an @@toStringTag of its name,
        // making Object.prototype.toString.call(CSS) yield "[object CSS]".
        css.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("CSS"), writable: false, enumerable: false, configurable: true));

        global.DefineOwnProperty("CSS",
            PropertyDescriptor.Data(JsValue.Object(css), writable: true, enumerable: false, configurable: true));
    }
}
