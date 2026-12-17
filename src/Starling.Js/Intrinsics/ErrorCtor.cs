using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>
/// §20.5 The Error intrinsic family — installs the eight Error constructors
/// (<c>Error</c>, <c>TypeError</c>, <c>RangeError</c>, <c>ReferenceError</c>,
/// <c>SyntaxError</c>, <c>URIError</c>, <c>EvalError</c>,
/// <c>AggregateError</c>) on the realm's global object and populates the
/// corresponding prototype slots with <c>name</c>, <c>message</c>, and
/// <c>toString</c>. The realm pre-wires the prototype chain
/// (TypeError.prototype → Error.prototype → Object.prototype, etc.); this
/// install only fills in own properties + the constructor back-references.
/// </summary>
/// <remarks>
/// <para>
/// Error instances carry a <c>message</c> own property when the constructor is
/// invoked with a defined first argument. The §20.5.1.1 options-bag
/// <c>cause</c> is honored: <c>new Error("m", { cause: x }).cause === x</c>.
/// </para>
/// <para>
/// <c>AggregateError</c> consumes its <c>errors</c> argument as an iterable
/// and stores the values in a fresh array.
/// </para>
/// </remarks>
public static class ErrorCtor
{
    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);

        // Install Error itself first so subclass constructors can use it as
        // their [[Prototype]] (matches `class TypeError extends Error`).
        var errorCtor = InstallError(realm);

        InstallSubclass(realm, "TypeError", realm.TypeErrorPrototype, errorCtor, r => r.TypeErrorPrototype);
        InstallSubclass(realm, "RangeError", realm.RangeErrorPrototype, errorCtor, r => r.RangeErrorPrototype);
        InstallSubclass(realm, "ReferenceError", realm.ReferenceErrorPrototype, errorCtor, r => r.ReferenceErrorPrototype);
        InstallSubclass(realm, "SyntaxError", realm.SyntaxErrorPrototype, errorCtor, r => r.SyntaxErrorPrototype);
        InstallSubclass(realm, "URIError", realm.UriErrorPrototype, errorCtor, r => r.UriErrorPrototype);
        InstallSubclass(realm, "EvalError", realm.EvalErrorPrototype, errorCtor, r => r.EvalErrorPrototype);
        InstallAggregateError(realm, errorCtor);
    }

    // ====================================================================
    //                          Per-constructor install
    // ====================================================================

    /// <summary>§20.5.1 The Error constructor — root of the family. Returns a
    /// fresh ordinary object whose [[Prototype]] is <c>Error.prototype</c>.</summary>
    private static JsNativeFunction InstallError(JsRealm realm)
    {
        var proto = realm.ErrorPrototype;
        var ctor = new JsNativeFunction(realm, "Error", 1, (newTarget, args) =>
        {
            // §20.5.1.1 / OrdinaryCreateFromConstructor: when constructed via a
            // derived class (`class E extends Error {}`), super() threads E as
            // new.target so the instance's [[Prototype]] is E.prototype.
            var instProto = IntrinsicHelpers.NewTargetPrototype(realm, newTarget, proto, r => r.ErrorPrototype);
            var instance = new JsObject(instProto) { IsErrorExotic = true };
            ApplyMessageAndCause(realm, instance, args.Length > 0 ? args[0] : JsValue.Undefined, args.Length > 1 ? args[1] : JsValue.Undefined);
            return JsValue.Object(instance);
        }, isConstructor: true);

        WireConstructor(realm, ctor, proto, "Error", parentCtor: null);
        IntrinsicHelpers.DefineMethod(realm, ctor, "isError", 1, (_, args) =>
            JsValue.Boolean(args.Length > 0 && args[0].IsObject && args[0].AsObject.IsErrorExotic));

        // V8 extensions that Node libraries call: Error.stackTraceLimit and
        // Error.captureStackTrace(target, constructorOpt).
        ctor.DefineOwnProperty("stackTraceLimit",
            PropertyDescriptor.Data(JsValue.Number(10), writable: true, enumerable: true, configurable: true));
        IntrinsicHelpers.DefineMethod(realm, ctor, "captureStackTrace", 2, (_, args) =>
        {
            if (args.Length == 0 || !args[0].IsObject)
            {
                throw new JsThrow(realm.NewTypeError("Error.captureStackTrace: target must be an object"));
            }

            var target = args[0].AsObject;
            var limitV = ctor.Get("stackTraceLimit");
            var limit = limitV.IsNumber && limitV.AsNumber > 0
                ? (int)Math.Min(limitV.AsNumber, int.MaxValue)
                : 0;
            var stack = FormatCapturedStack(realm, target, args.Length > 1 ? args[1] : JsValue.Undefined, limit);
            if (!target.DefineOwnProperty("stack",
                PropertyDescriptor.Data(JsValue.String(stack), writable: true, enumerable: false, configurable: true)))
            {
                throw new JsThrow(realm.NewTypeError("Error.captureStackTrace: cannot define property 'stack'"));
            }

            return JsValue.Undefined;
        });
        PopulatePrototype(realm, proto, "Error");

        realm.GlobalObject.DefineOwnProperty("Error",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));

        return ctor;
    }

    /// <summary>Installs a homogeneous Error subclass (TypeError, RangeError,
    /// …). Same shape as <see cref="InstallError"/> but the subclass
    /// constructor's [[Prototype]] is the Error constructor object, mirroring
    /// `class Foo extends Error` semantics.</summary>
    private static void InstallSubclass(JsRealm realm, string name, JsObject proto, JsNativeFunction parentCtor,
        Func<JsRealm, JsObject> protoSelector)
    {
        var ctor = new JsNativeFunction(realm, name, 1, (newTarget, args) =>
        {
            var instProto = IntrinsicHelpers.NewTargetPrototype(realm, newTarget, proto, protoSelector);
            var instance = new JsObject(instProto) { IsErrorExotic = true };
            ApplyMessageAndCause(realm, instance, args.Length > 0 ? args[0] : JsValue.Undefined, args.Length > 1 ? args[1] : JsValue.Undefined);
            return JsValue.Object(instance);
        }, isConstructor: true);

        WireConstructor(realm, ctor, proto, name, parentCtor);
        PopulatePrototype(realm, proto, name);

        realm.GlobalObject.DefineOwnProperty(name,
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
    }

    /// <summary>§20.5.7 AggregateError — adds an own <c>errors</c> array
    /// built from its iterable first argument.</summary>
    private static void InstallAggregateError(JsRealm realm, JsNativeFunction parentCtor)
    {
        var proto = realm.AggregateErrorPrototype;
        var ctor = new JsNativeFunction(realm, "AggregateError", 2, (newTarget, args) =>
        {
            // §20.5.7.1: create the object, then message, then cause, and only
            // then iterate `errors`.
            var instProto = IntrinsicHelpers.NewTargetPrototype(realm, newTarget, proto, r => r.AggregateErrorPrototype);
            var instance = new JsObject(instProto) { IsErrorExotic = true };
            ApplyMessageAndCause(realm, instance, args.Length > 1 ? args[1] : JsValue.Undefined, args.Length > 2 ? args[2] : JsValue.Undefined);
            var errors = IterableToArray(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
            instance.DefineOwnProperty("errors",
                PropertyDescriptor.Data(JsValue.Object(errors), writable: true, enumerable: false, configurable: true));
            return JsValue.Object(instance);
        }, isConstructor: true);

        WireConstructor(realm, ctor, proto, "AggregateError", parentCtor);
        PopulatePrototype(realm, proto, "AggregateError");

        realm.GlobalObject.DefineOwnProperty("AggregateError",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
    }

    // ====================================================================
    //                                Helpers
    // ====================================================================

    /// <summary>Wire common constructor-object slots: <c>length</c>,
    /// <c>name</c>, <c>prototype</c>, and the prototype's back-reference
    /// <c>constructor</c>. For Error subclasses, also chain the constructor
    /// object's [[Prototype]] to the Error constructor.</summary>
    private static void WireConstructor(JsRealm realm, JsNativeFunction ctor, JsObject proto, string name, JsNativeFunction? parentCtor)
    {
        // §20.5.1.1 Error.length === 1; subclasses inherit length=1 too. We
        // set it explicitly per ECMA-262 default attributes.
        ctor.DefineOwnProperty("length",
            PropertyDescriptor.Data(JsValue.Number(name == "AggregateError" ? 2 : 1),
                writable: false, enumerable: false, configurable: true));
        ctor.DefineOwnProperty("name",
            PropertyDescriptor.Data(JsValue.String(name),
                writable: false, enumerable: false, configurable: true));
        // §20.5.2.1 Error.prototype is non-writable / non-enumerable / non-configurable.
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto),
                writable: false, enumerable: false, configurable: false));

        // Subclass.[[Prototype]] = Error (so `class TE extends Error` chaining
        // sees Error as the parent constructor). For Error itself fall back
        // to Function.prototype.
        ctor.SetPrototypeOf((JsObject?)parentCtor ?? realm.FunctionPrototype);

        // Prototype.constructor back-reference (writable, non-enumerable, configurable).
        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor),
                writable: true, enumerable: false, configurable: true));
    }

    /// <summary>Populate an Error-family prototype with <c>name</c>,
    /// <c>message</c>, and a shared-shape <c>toString</c>.</summary>
    private static void PopulatePrototype(JsRealm realm, JsObject proto, string name)
    {
        proto.DefineOwnProperty("name",
            PropertyDescriptor.Data(JsValue.String(name),
                writable: true, enumerable: false, configurable: true));
        proto.DefineOwnProperty("message",
            PropertyDescriptor.Data(JsValue.String(""),
                writable: true, enumerable: false, configurable: true));

        // Define toString only on Error.prototype itself — subclasses inherit
        // via the prototype chain. Skip re-installing for subclasses.
        if (name == "Error")
        {
            var toStringFn = new JsNativeFunction(realm, "toString", 0,
                (thisV, _) => ToStringImpl(realm, thisV), isConstructor: false);
            proto.DefineOwnProperty("toString", PropertyDescriptor.BuiltinMethod(JsValue.Object(toStringFn)));

            var stackGetter = new JsNativeFunction(realm, "get stack", 0, (thisV, _) =>
            {
                var receiver = RequireStackReceiver(realm, thisV);
                return receiver.IsErrorExotic ? ToStringImpl(realm, thisV) : JsValue.Undefined;
            }, isConstructor: false);
            var stackSetter = new JsNativeFunction(realm, "set stack", 1, (thisV, args) =>
            {
                var receiver = RequireStackReceiver(realm, thisV);
                if (args.Length == 0 || !args[0].IsString)
                {
                    throw new JsThrow(realm.NewTypeError("Error.prototype.stack requires a string"));
                }

                if (ReferenceEquals(receiver, proto))
                {
                    throw new JsThrow(realm.NewTypeError("Error.prototype.stack setter called on an incompatible receiver"));
                }

                var value = args[0];
                var stored = receiver.HasOwn("stack")
                    ? AbstractOperations.Set(realm.ActiveVm, receiver, "stack", value)
                    : receiver.DefineOwnProperty("stack",
                        PropertyDescriptor.Data(value, writable: true, enumerable: true, configurable: true));
                if (!stored)
                {
                    throw new JsThrow(realm.NewTypeError("Cannot assign to property 'stack'"));
                }

                return JsValue.Undefined;
            }, isConstructor: false);
            proto.DefineOwnProperty("stack",
                PropertyDescriptor.Accessor(stackGetter, stackSetter, enumerable: false, configurable: true));
        }
    }

    private static JsObject RequireStackReceiver(JsRealm realm, JsValue receiver)
    {
        if (!receiver.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Error.prototype.stack called on a non-object"));
        }

        return receiver.AsObject;
    }

    /// <summary>§20.5.3.4 Error.prototype.toString. Read <c>this.name</c>
    /// (default <c>"Error"</c>) and <c>this.message</c> (default <c>""</c>),
    /// then join with <c>": "</c> unless one side is empty.</summary>
    private static JsValue ToStringImpl(JsRealm realm, JsValue thisV)
    {
        if (!thisV.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Error.prototype.toString called on a non-object"));
        }

        var vm = realm.ActiveVm;
        var o = thisV.AsObject;

        var nameV = AbstractOperations.Get(vm, o, "name");
        var name = nameV.IsUndefined ? "Error" : AbstractOperations.ToStringJs(vm, nameV);

        var msgV = AbstractOperations.Get(vm, o, "message");
        var msg = msgV.IsUndefined ? "" : AbstractOperations.ToStringJs(vm, msgV);

        if (name.Length == 0)
        {
            return JsValue.String(msg);
        }

        if (msg.Length == 0)
        {
            return JsValue.String(name);
        }

        return JsValue.String(name + ": " + msg);
    }

    /// <summary>The V8 stack string: the header from
    /// <c>Error.prototype.toString</c> semantics, then one <c>at</c> line per
    /// frame. When <paramref name="constructorOpt"/> is callable, frames up to
    /// and including its innermost call are left out; when it is callable but
    /// not on the stack, no frame is listed, as in V8.</summary>
    private static string FormatCapturedStack(JsRealm realm, JsObject target, JsValue constructorOpt, int limit)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(ToStringImpl(realm, JsValue.Object(target)).AsString);

        var frames = JsVm.CaptureCurrentFrames();
        var start = 0;
        if (AbstractOperations.IsCallable(constructorOpt))
        {
            start = frames.Count;
            for (var i = 0; i < frames.Count; i++)
            {
                if (ReferenceEquals(frames[i].Function, constructorOpt.AsObject))
                {
                    start = i + 1;
                    break;
                }
            }
        }

        JsVm.AppendStackFrames(sb, frames.Skip(start).Take(limit).Select(f => f.Frame));
        return sb.ToString();
    }

    /// <summary>§20.5.1.1 steps 3-4: set <c>message</c> when it is not
    /// undefined, then §20.5.8.1 InstallErrorCause.</summary>
    private static void ApplyMessageAndCause(JsRealm realm, JsObject instance, JsValue message, JsValue options)
    {
        var vm = realm.ActiveVm;
        if (!message.IsUndefined)
        {
            var msg = AbstractOperations.ToStringJs(vm, message);
            instance.DefineOwnProperty("message",
                PropertyDescriptor.Data(JsValue.String(msg),
                    writable: true, enumerable: false, configurable: true));
        }
        if (options.IsObject && AbstractOperations.HasProperty(options.AsObject, "cause"))
        {
            instance.DefineOwnProperty("cause",
                PropertyDescriptor.Data(AbstractOperations.Get(vm, options.AsObject, "cause"),
                    writable: true, enumerable: false, configurable: true));
        }
    }

    /// <summary>§7.4.13 IteratorToList(GetIterator(value, sync)), returned as
    /// a fresh array.</summary>
    private static JsArray IterableToArray(JsRealm realm, JsValue value)
    {
        var vm = realm.ActiveVm;
        var record = AbstractOperations.GetIterator(realm, vm, value);
        var list = new JsArray(realm);
        while (AbstractOperations.IteratorStep(realm, vm, ref record) is { } result)
        {
            list.Push(AbstractOperations.IteratorValue(vm, result));
        }
        return list;
    }
}
