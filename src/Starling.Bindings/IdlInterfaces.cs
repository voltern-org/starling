// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// Runtime for the generated <c>*Bindings.g.cs</c> classes: the interface objects
/// and prototypes of a realm, and the one wrapper of each implementation
/// object that is not an event target. Event targets keep their wrappers in
/// <see cref="DomWrappers"/>.
/// </summary>
internal static class IdlInterfaces
{
    private sealed class RealmState
    {
        public readonly Dictionary<string, (JsObject InterfaceObject, JsObject Prototype)> ByName = new(StringComparer.Ordinal);
        public readonly Dictionary<Type, JsObject> PrototypeByImplementation = [];
        public readonly ConditionalWeakTable<object, JsObject> Wrappers = [];
        public readonly HashSet<string> Groups = new(StringComparer.Ordinal);
    }

    private sealed class PlatformObject(JsObject prototype, object implementation) : JsObject(prototype)
    {
        public object Implementation { get; } = implementation;
    }

    private static readonly ConditionalWeakTable<JsRealm, RealmState> States = [];

    private static RealmState State(JsRealm realm) => States.GetValue(realm, _ => new RealmState());

    /// <summary>Records that the generated installer of a group runs for this
    /// realm. Returns false when it ran before, so the installer does nothing.</summary>
    public static bool TryBeginGroup(JsRealm realm, string group) => State(realm).Groups.Add(group);

    /// <summary>Defines an interface that script cannot construct, and returns
    /// its prototype. <paramref name="parent"/> is null for an interface that
    /// inherits from no other; otherwise that interface is already defined.</summary>
    public static JsObject Define<T>(JsRealm realm, string name, string? parent)
        where T : class =>
        DefineCore<T>(realm, name, parent, 0, _ => throw new JsThrow(realm.NewTypeError("Illegal constructor")));

    /// <summary>Defines an interface with a constructor operation, and returns
    /// its prototype. <paramref name="length"/> is the number of required
    /// constructor arguments.</summary>
    public static JsObject DefineConstructible<T>(JsRealm realm, string name, string? parent, int length, Func<JsValue[], T> construct)
        where T : class =>
        DefineCore<T>(realm, name, parent, length, args => Wrap(realm, construct(args)));

    private static JsObject DefineCore<T>(JsRealm realm, string name, string? parent, int length, Func<JsValue[], JsValue> construct)
        where T : class
    {
        var state = State(realm);
        var prototype = new JsObject(parent is null ? realm.ObjectPrototype : state.ByName[parent].Prototype);
        var interfaceObject = new JsNativeFunction(realm, name, length, Translating(realm, (_, args) => construct(args)), isConstructor: true);
        if (parent is not null)
        {
            interfaceObject.SetPrototypeOf(state.ByName[parent].InterfaceObject);
        }

        interfaceObject.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(prototype), writable: false, enumerable: false, configurable: false));
        prototype.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(interfaceObject), writable: true, enumerable: false, configurable: true));
        prototype.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String(name), writable: false, enumerable: false, configurable: true));
        realm.GlobalObject.DefineOwnProperty(name,
            PropertyDescriptor.Data(JsValue.Object(interfaceObject), writable: true, enumerable: false, configurable: true));
        state.ByName.Add(name, (interfaceObject, prototype));
        state.PrototypeByImplementation.Add(typeof(T), prototype);
        return prototype;
    }

    /// <summary>The prototype of an interface that a hand-written installer
    /// defined, for generated members that extend it.</summary>
    public static JsObject ExistingPrototype(JsRealm realm, string name)
    {
        if (realm.GlobalObject.GetOwnPropertyDescriptor(name)?.Value is { IsObject: true } interfaceObject
            && interfaceObject.AsObject.GetOwnPropertyDescriptor("prototype")?.Value is { IsObject: true } prototype)
        {
            return prototype.AsObject;
        }

        throw new InvalidOperationException($"The installer of {name} must run before the generated interface bindings.");
    }

    public static void Getter(JsRealm realm, JsObject target, string name, Func<JsValue, JsValue> getter) =>
        EventTargetBinding.DefineAccessor(realm, target, name, Translating(realm, (thisValue, _) => getter(thisValue)));

    public static void Accessor(JsRealm realm, JsObject target, string name, Func<JsValue, JsValue> get, Action<JsValue, JsValue> set) =>
        EventTargetBinding.DefineAccessor(realm, target, name, Translating(realm, (self, _) => get(self)), Translating(realm, (self, args) =>
        {
            set(self, IdlMarshal.Argument(args, 0));
            return JsValue.Undefined;
        }));

    /// <summary><paramref name="length"/> is the number of required arguments.</summary>
    public static void Operation(JsRealm realm, JsObject target, string name, int length, Func<JsValue, JsValue[], JsValue> body) =>
        EventTargetBinding.DefineMethod(realm, target, name, Translating(realm, body), length);

    /// <summary>The wrapper of <paramref name="implementation"/> in this realm,
    /// or JS null. The runtime type of the object is the implementation type of
    /// a defined interface.</summary>
    public static JsValue Wrap(JsRealm realm, object? implementation)
    {
        if (implementation is null)
        {
            return JsValue.Null;
        }

        var state = State(realm);
        if (state.Wrappers.TryGetValue(implementation, out var existing))
        {
            return JsValue.Object(existing);
        }

        var wrapper = new PlatformObject(state.PrototypeByImplementation[implementation.GetType()], implementation);
        state.Wrappers.Add(implementation, wrapper);
        return JsValue.Object(wrapper);
    }

    /// <summary>The implementation object behind a wrapper, or null when
    /// <paramref name="value"/> is not a wrapper of a <typeparamref name="T"/>.</summary>
    public static T? Unwrap<T>(JsValue value)
        where T : class =>
        value.IsObject && value.AsObject is PlatformObject wrapper ? wrapper.Implementation as T : null;

    // An implementation reports a DOM error as a .NET exception. Script must
    // get a DOMException of its own realm.
    private static Func<JsValue, JsValue[], JsValue> Translating(JsRealm realm, Func<JsValue, JsValue[], JsValue> body) =>
        (thisValue, args) =>
        {
            try
            {
                return body(thisValue, args);
            }
            catch (DomException ex)
            {
                throw DomExceptionBinding.Throw(realm, ex.Name, ex.Message);
            }
            catch (DomRangeException ex)
            {
                throw DomExceptionBinding.Throw(realm, ex.DomName, ex.Message);
            }
        };
}
