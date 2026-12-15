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
        public readonly Dictionary<Type, Func<JsObject, object, PlatformObject>> WrapperFactories = [];
        public readonly Dictionary<Type, Action<JsObject>> Unforgeables = [];
        public readonly ConditionalWeakTable<object, JsObject> Wrappers = [];
        public readonly HashSet<string> Groups = new(StringComparer.Ordinal);
        public readonly Dictionary<JsObject, Action> DeferredMembers = new(ReferenceEqualityComparer.Instance);
    }

    internal class PlatformObject(JsRealm realm, JsObject prototype, object implementation) : JsObject(prototype)
    {
        public JsRealm Realm { get; } = realm;
        public object Implementation { get; } = implementation;
    }

    private static readonly ConditionalWeakTable<JsRealm, RealmState> States = [];

    /// <summary>Drops the wrappers of an ended realm. An implementation that outlives
    /// the realm, such as a shared storage area, would otherwise keep its wrapper,
    /// and through it the realm, alive.</summary>
    public static void Release(JsRealm realm)
    {
        if (States.TryGetValue(realm, out var state))
        {
            state.Wrappers.Clear();
        }
    }

    private static RealmState State(JsRealm realm) => States.GetValue(realm, _ => new RealmState());

    /// <summary>Records that the generated installer of a group runs for this
    /// realm. Returns false when it ran before, so the installer does nothing.</summary>
    public static bool TryBeginGroup(JsRealm realm, string group) => State(realm).Groups.Add(group);

    /// <summary>Defers <paramref name="install"/>, which defines members on the prototype of the defined interface
    /// <paramref name="name"/>, until script can first reach that prototype: through the interface's global, or
    /// through a wrapper of the interface. A realm whose global object cannot defer a name installs now.</summary>
    public static void DeferMembers(JsRealm realm, string name, Action install)
    {
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(install);
        var state = State(realm);
        var (interfaceObject, prototype) = state.ByName[name];
        if (realm.GlobalObject is not JsGlobalObject global)
        {
            install();
            return;
        }

        state.DeferredMembers.Add(prototype, install);
        global.ReserveLazyGlobal(name, () =>
        {
            RunDeferredMembers(state, prototype);
            global.DefineOwnProperty(name,
                PropertyDescriptor.Data(JsValue.Object(interfaceObject), writable: true, enumerable: false, configurable: true));
        });
    }

    /// <summary>Runs the deferred members of interface <paramref name="name"/> if they have not run.</summary>
    public static void RunDeferredMembers(JsRealm realm, string name)
    {
        var state = State(realm);
        if (state.ByName.TryGetValue(name, out var installed))
        {
            RunDeferredMembers(state, installed.Prototype);
        }
    }

    private static void RunDeferredMembers(RealmState state, JsObject prototype)
    {
        if (state.DeferredMembers.Count > 0 && state.DeferredMembers.Remove(prototype, out var install))
        {
            install();
        }
    }

    /// <summary>Web IDL §3.7.3: an interface prototype object's <c>@@toStringTag</c>
    /// is the interface's identifier, which Object.prototype.toString reports as the
    /// class string of every object that implements it.</summary>
    public static void DefineClassString(JsObject prototype, string name)
    {
        ArgumentNullException.ThrowIfNull(prototype);
        prototype.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String(name), writable: false, enumerable: false, configurable: true));
    }

    /// <summary>Defines an interface that script cannot construct, and returns
    /// its prototype. <paramref name="parent"/> is null for an interface that
    /// inherits from no other; otherwise that interface is already defined.</summary>
    public static JsObject Define<T>(JsRealm realm, string name, string? parent)
        where T : class =>
        DefineCore<T>(realm, name, parent, 0, (_, _) => throw new JsThrow(realm.NewTypeError("Illegal constructor")));

    /// <summary>Defines an interface with <c>[LegacyNoInterfaceObject]</c>, and
    /// returns its prototype. Script reaches the prototype only through a
    /// wrapper: the global object has no property for the interface, and the
    /// prototype has no <c>constructor</c> (Web IDL, 2016 §3.6.3 and §4.3).</summary>
    public static JsObject DefineWithoutInterfaceObject<T>(JsRealm realm, string name, string? parent)
        where T : class
    {
        var state = State(realm);
        var prototype = new JsObject(parent is null ? realm.ObjectPrototype : ExistingPrototype(realm, parent));
        DefineClassString(prototype, name);
        // The registry needs an interface object; this one stays unreachable.
        var interfaceObject = new JsNativeFunction(realm, name, 0, (_, _) => throw new JsThrow(realm.NewTypeError("Illegal constructor")));
        interfaceObject.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(prototype), writable: false, enumerable: false, configurable: false));
        state.ByName.Add(name, (interfaceObject, prototype));
        state.PrototypeByImplementation.Add(typeof(T), prototype);
        return prototype;
    }

    /// <summary>The interface object and prototype of an interface that the
    /// generated installers defined, including one without an interface object.</summary>
    public static bool TryGetDefined(JsRealm realm, string name, out JsObject interfaceObject, out JsObject prototype)
    {
        if (State(realm).ByName.TryGetValue(name, out var installed))
        {
            (interfaceObject, prototype) = installed;
            return true;
        }

        (interfaceObject, prototype) = (null!, null!);
        return false;
    }

    /// <summary>Defines an interface with a constructor operation, and returns
    /// its prototype. <paramref name="length"/> is the number of required
    /// constructor arguments. Preparation converts arguments; the returned
    /// factory runs after new.target's prototype has been resolved.</summary>
    public static JsObject DefineConstructible<T>(JsRealm realm, string name, string? parent, int length, Func<JsValue[], Func<T>> prepare)
        where T : class
    {
        JsObject? interfacePrototype = null;
        interfacePrototype = DefineCore<T>(realm, name, parent, length, (newTarget, args) =>
        {
            RequireNew(realm, newTarget, name);

            // Web IDL converts arguments before observing new.target.prototype,
            // but runs the API's constructor steps after that property access.
            var construct = prepare(args);
            var prototype = NewTargetPrototype(realm, newTarget, name, interfacePrototype!);
            var value = Wrap(realm, construct());
            value.AsObject.SetPrototypeOf(prototype);
            return value;
        });
        return interfacePrototype;
    }

    /// <summary>Web IDL §3.7.1: throws a TypeError unless the running constructor
    /// body of interface <paramref name="name"/> was entered through [[Construct]].
    /// <paramref name="newTarget"/> is the first argument of that body.</summary>
    public static void RequireNew(JsRealm realm, JsValue newTarget, string name)
    {
        if (!AbstractOperations.IsNativeConstruct(newTarget))
        {
            throw new JsThrow(realm.NewTypeError($"Failed to construct '{name}': use 'new'."));
        }
    }

    /// <summary>The prototype of the object that a constructor of interface
    /// <paramref name="name"/> creates (Web IDL "internally create a new object
    /// implementing the interface"): the <c>prototype</c> of new.target, or the
    /// interface prototype of new.target's function realm when that is not an
    /// object. <paramref name="interfacePrototype"/> is the interface prototype
    /// of <paramref name="realm"/>. Throws a TypeError for a call without new.</summary>
    public static JsObject NewTargetPrototype(JsRealm realm, JsValue newTarget, string name, JsObject interfacePrototype)
    {
        RequireNew(realm, newTarget, name);
        var prototype = AbstractOperations.Get(realm.ActiveVm, newTarget.AsObject, "prototype");
        if (prototype.IsObject)
        {
            return prototype.AsObject;
        }

        var functionRealm = AbstractOperations.GetFunctionRealm(realm, newTarget.AsObject);
        return ReferenceEquals(functionRealm, realm)
            ? interfacePrototype
            : FindPrototype(functionRealm, name) ?? interfacePrototype;
    }

    private static JsObject DefineCore<T>(JsRealm realm, string name, string? parent, int length, Func<JsValue, JsValue[], JsValue> construct)
        where T : class
    {
        var state = State(realm);
        var prototype = new JsObject(parent is null ? realm.ObjectPrototype : ExistingPrototype(realm, parent));
        var interfaceObject = new JsNativeFunction(realm, name, length, Translating(realm, construct), isConstructor: true);
        if (parent is not null)
        {
            interfaceObject.SetPrototypeOf(InterfaceObject(realm, parent));
        }

        interfaceObject.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(prototype), writable: false, enumerable: false, configurable: false));
        prototype.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(interfaceObject), writable: true, enumerable: false, configurable: true));
        DefineClassString(prototype, name);
        realm.GlobalObject.DefineOwnProperty(name,
            PropertyDescriptor.Data(JsValue.Object(interfaceObject), writable: true, enumerable: false, configurable: true));
        state.ByName.Add(name, (interfaceObject, prototype));
        state.PrototypeByImplementation.Add(typeof(T), prototype);
        return prototype;
    }

    public static JsObject InterfaceObject(JsRealm realm, string name)
    {
        if (State(realm).ByName.TryGetValue(name, out var installed))
        {
            return installed.InterfaceObject;
        }

        return realm.GlobalObject.GetOwnPropertyDescriptor(name)?.Value is { IsObject: true } value
            ? value.AsObject
            : throw new InvalidOperationException($"The installer of {name} must run before the generated interface bindings.");
    }

    public static string? OptionalParent(JsRealm realm, string name) =>
        realm.GlobalObject.GetOwnPropertyDescriptor(name)?.Value is { IsObject: true } value
        && value.AsObject.GetOwnPropertyDescriptor("prototype")?.Value is { IsObject: true }
            ? name
            : null;

    /// <summary>The prototype of an interface that a hand-written installer
    /// defined, for generated members that extend it.</summary>
    public static JsObject ExistingPrototype(JsRealm realm, string name) =>
        FindPrototype(realm, name)
        ?? throw new InvalidOperationException($"The installer of {name} must run before the generated interface bindings.");

    private static JsObject? FindPrototype(JsRealm realm, string name)
    {
        if (State(realm).ByName.TryGetValue(name, out var installed))
        {
            return installed.Prototype;
        }

        return realm.GlobalObject.GetOwnPropertyDescriptor(name)?.Value is { IsObject: true } interfaceObject
            && interfaceObject.AsObject.GetOwnPropertyDescriptor("prototype")?.Value is { IsObject: true } prototype
            ? prototype.AsObject
            : null;
    }

    /// <summary>Web IDL <c>[SameObject]</c>: the returned getter gives each object
    /// receiver the value <paramref name="getter"/> first returned for it.</summary>
    public static Func<JsValue, JsValue> SameObject(Func<JsValue, JsValue> getter)
    {
        var values = new ConditionalWeakTable<JsObject, StrongBox<JsValue>>();
        return thisValue =>
        {
            if (!thisValue.IsObject)
            {
                return getter(thisValue);
            }

            if (values.TryGetValue(thisValue.AsObject, out var cached))
            {
                return cached.Value;
            }

            var value = getter(thisValue);
            values.AddOrUpdate(thisValue.AsObject, new StrongBox<JsValue>(value));
            return value;
        };
    }

    public static void Getter(JsRealm realm, JsObject target, string name, Func<JsValue, JsValue> getter) =>
        EventTargetBinding.DefineAccessor(realm, target, name, Translating(realm, (thisValue, _) => getter(thisValue)));

    /// <summary>Web IDL §3.7.6: a read-only <c>[Replaceable]</c> attribute. Assigning to
    /// it gives the receiver an own data property of that name, so a page can declare
    /// its own global named like the attribute.</summary>
    public static void ReplaceableGetter(JsRealm realm, JsObject target, string name, Func<JsValue, JsValue> getter) =>
        Accessor(realm, target, name, getter, (thisValue, value) =>
            (thisValue.IsObject ? thisValue.AsObject : realm.GlobalObject).DefineOwnProperty(name,
                PropertyDescriptor.Data(value, writable: true, enumerable: true, configurable: true)));

    public static void Accessor(JsRealm realm, JsObject target, string name, Func<JsValue, JsValue> get, Action<JsValue, JsValue> set) =>
        EventTargetBinding.DefineAccessor(realm, target, name, Translating(realm, (self, _) => get(self)), Translating(realm, (self, args) =>
        {
            set(self, IdlMarshal.Argument(args, 0));
            return JsValue.Undefined;
        }));

    /// <summary>Web IDL §3.7.6 <c>[PutForwards]</c> setter: assigns
    /// <paramref name="value"/> to the <paramref name="forward"/> property of
    /// the attribute's current value <paramref name="target"/>.</summary>
    public static void PutForwards(JsRealm realm, JsValue target, string forward, JsValue value)
    {
        if (!target.IsObject)
        {
            throw new JsThrow(realm.NewTypeError($"Cannot set '{forward}' on a value that is not an object."));
        }

        AbstractOperations.Set(realm.ActiveVm, target.AsObject, forward, value);
    }

    /// <summary>Web IDL §3.7.9: the iterator of an interface with an indexed property
    /// getter is <c>%Array.prototype.values%</c>.</summary>
    public static void ArrayValuesIterator(JsRealm realm, JsObject prototype) =>
        prototype.DefineOwnProperty(SymbolCtor.Iterator,
            PropertyDescriptor.Data(realm.ArrayPrototype.Get("values"), writable: true, enumerable: false, configurable: true));

    /// <summary>Web IDL §3.7.9 for a value iterator over an indexed getter: entries, keys,
    /// values, forEach and @@iterator are the <c>%Array.prototype%</c> functions.</summary>
    public static void ArrayValueIterable(JsRealm realm, JsObject prototype)
    {
        foreach (string name in new[] { "entries", "keys", "values", "forEach" })
        {
            prototype.DefineOwnProperty(name, PropertyDescriptor.Data(realm.ArrayPrototype.Get(name), writable: true, enumerable: true, configurable: true));
        }

        ArrayValuesIterator(realm, prototype);
    }

    /// <summary>True for the realm of a worker global scope.</summary>
    public static bool IsWorker(JsRealm realm) => PerformanceBinding.IsWorker(realm);

    /// <summary>True when the realm's environment is a secure context, so its
    /// <c>[SecureContext]</c> interfaces and members are installed.</summary>
    public static bool IsSecureContext(JsRealm realm) => EnvironmentOrigins.IsSecureContext(realm);

    /// <summary><paramref name="length"/> is the number of required arguments.</summary>
    public static void Operation(JsRealm realm, JsObject target, string name, int length, Func<JsValue, JsValue[], JsValue> body) =>
        EventTargetBinding.DefineMethod(realm, target, name, Translating(realm, body), length);

    /// <summary>Web IDL §3.7.6 for an operation that returns a promise it
    /// already holds: the body's value is returned as is, and an exception
    /// becomes a promise rejected with it.</summary>
    public static void RejectingOperation(JsRealm realm, JsObject target, string name, int length, Func<JsValue, JsValue[], JsValue> body)
    {
        var invoke = Translating(realm, body);
        EventTargetBinding.DefineMethod(realm, target, name, (receiver, args) =>
        {
            try
            {
                return invoke(receiver, args);
            }
            catch (JsThrow ex)
            {
                var promise = new JsPromise(realm.PromisePrototype);
                PromiseCtor.Reject(realm, promise, ex.Value);
                return JsValue.Object(promise);
            }
        }, length);
    }

    public static void PromiseOperation(JsRealm realm, JsObject target, string name, int length, Func<JsValue, JsValue[], JsValue> body)
    {
        var invoke = Translating(realm, body);
        EventTargetBinding.DefineMethod(realm, target, name, (receiver, args) =>
        {
            var promise = new JsPromise(realm.PromisePrototype);
            try
            {
                PromiseCtor.Resolve(realm, promise, invoke(receiver, args));
            }
            catch (JsThrow ex)
            {
                PromiseCtor.Reject(realm, promise, ex.Value);
            }

            return JsValue.Object(promise);
        }, length);
    }

    // Register before the first Wrap so every access gets the same exotic object.
    public static void RegisterWrapper<T>(JsRealm realm, Func<JsObject, T, PlatformObject> create) where T : class =>
        State(realm).WrapperFactories.TryAdd(typeof(T), (prototype, implementation) => create(prototype, (T)implementation));

    /// <summary>Web IDL §3.7.6: <paramref name="install"/> defines the [LegacyUnforgeable]
    /// members on each new wrapper, which then become non-configurable.</summary>
    public static void RegisterUnforgeable<T>(JsRealm realm, Action<JsObject> install) where T : class =>
        State(realm).Unforgeables.TryAdd(typeof(T), install);

    /// <summary>Defines the [LegacyUnforgeable] members of <paramref name="implementation"/>'s
    /// interface on a new wrapper made outside <see cref="Wrap(JsRealm, object?)"/>.</summary>
    internal static void ApplyUnforgeable(JsRealm realm, object implementation, JsObject wrapper)
    {
        if (Nearest(State(realm).Unforgeables, implementation.GetType()) is { } unforgeable)
        {
            DefineUnforgeable(wrapper, unforgeable);
        }
    }

    private static void DefineUnforgeable(JsObject wrapper, Action<JsObject> install)
    {
        // The members go on a holder first: a wrapper with named properties, such as a
        // document, would otherwise resolve every named property it lists.
        var holder = new JsObject(null);
        install(holder);
        foreach (var key in holder.OwnPropertyKeys.ToList())
        {
            if (holder.GetOwnPropertyDescriptor(key) is not { } descriptor)
            {
                continue;
            }

            wrapper.DefineOwnProperty(key, descriptor.IsAccessor
                ? PropertyDescriptor.Accessor(descriptor.Getter, descriptor.Setter, enumerable: true, configurable: false)
                : PropertyDescriptor.Data(descriptor.Value, writable: false, enumerable: true, configurable: false));
        }
    }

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

        // A subclass of an implementation type takes the prototype and the
        // wrapper factory of its nearest bound base type.
        var prototype = Nearest(state.PrototypeByImplementation, implementation.GetType())
            ?? throw new KeyNotFoundException($"No interface is bound to {implementation.GetType()}.");
        RunDeferredMembers(state, prototype);
        var wrapper = Nearest(state.WrapperFactories, implementation.GetType()) is { } create
            ? create(prototype, implementation)
            : new PlatformObject(realm, prototype, implementation);
        ApplyUnforgeable(realm, implementation, wrapper);
        state.Wrappers.Add(implementation, wrapper);
        return JsValue.Object(wrapper);
    }

    /// <summary>The prototype of the interface bound to <paramref name="type"/>
    /// or its nearest base type that derives from <paramref name="root"/>; null
    /// when none is bound in this realm.</summary>
    public static JsObject? PrototypeBelow(JsRealm realm, Type type, Type root)
    {
        var byType = State(realm).PrototypeByImplementation;
        for (Type? current = type; current is not null && current != root; current = current.BaseType)
        {
            if (byType.TryGetValue(current, out var prototype))
            {
                return prototype;
            }
        }

        return null;
    }

    /// <summary>Whether a generated interface of this realm binds the runtime type of
    /// <paramref name="implementation"/> or one of its base types.</summary>
    public static bool IsBound(JsRealm realm, object implementation) =>
        Nearest(State(realm).PrototypeByImplementation, implementation.GetType()) is not null;

    private static TValue? Nearest<TValue>(Dictionary<Type, TValue> byType, Type? type)
        where TValue : class
    {
        for (; type is not null; type = type.BaseType)
        {
            if (byType.TryGetValue(type, out var value))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>The implementation object behind a wrapper, or null when
    /// <paramref name="value"/> is not a wrapper of a <typeparamref name="T"/>.</summary>
    public static T? Unwrap<T>(JsValue value)
        where T : class =>
        value.IsObject && value.AsObject is PlatformObject wrapper ? wrapper.Implementation as T : null;

    // An implementation reports a DOM error as a .NET exception. Web IDL creates
    // the DOMException in the relevant realm of the receiver, so a method called
    // on an iframe's node throws the iframe's DOMException.
    /// <summary>Runs an implementation step outside an operation, such as an
    /// indexed setter, with the same exception translation as an operation.</summary>
    public static void Run(JsRealm realm, Action action) =>
        Translating(realm, (_, _) =>
        {
            action();
            return JsValue.Undefined;
        })(JsValue.Undefined, []);

    private static Func<JsValue, JsValue[], JsValue> Translating(JsRealm realm, Func<JsValue, JsValue[], JsValue> body) =>
        (thisValue, args) =>
        {
            try
            {
                return body(thisValue, args);
            }
            catch (DomException ex)
            {
                throw DomExceptionBinding.Throw(RelevantRealm(realm, thisValue), ex.Name, ex.Message);
            }
            catch (DomRangeException ex)
            {
                throw DomExceptionBinding.Throw(RelevantRealm(realm, thisValue), ex.DomName, ex.Message);
            }
            catch (WebIdlTypeError ex)
            {
                throw new JsThrow(realm.NewTypeError(ex.Message));
            }
            catch (Net.Http.InvalidHeaderException ex)
            {
                throw new JsThrow(realm.NewTypeError(ex.Message));
            }
            catch (Net.Http.FetchBodyException ex)
            {
                throw new JsThrow(realm.NewTypeError(ex.Message));
            }
            catch (System.Text.DecoderFallbackException ex)
            {
                throw new JsThrow(realm.NewTypeError(ex.Message));
            }
            catch (Url.InvalidWebUrlException ex)
            {
                throw new JsThrow(realm.NewTypeError(ex.Message));
            }
            catch (Css.TypedOm.CssTypeError ex)
            {
                throw new JsThrow(realm.NewTypeError(ex.Message));
            }
            catch (Css.TypedOm.CssRangeError ex)
            {
                throw new JsThrow(realm.NewRangeError(ex.Message));
            }
        };

    // Node wrappers live in the calling realm, so the receiver's document names
    // the realm instead: an iframe's content document maps to the iframe's realm.
    private static JsRealm RelevantRealm(JsRealm realm, JsValue thisValue)
    {
        if (DomWrappers.UnwrapNode(thisValue) is not { } node || (node as Document ?? node.OwnerDocument) is not { } document)
        {
            return realm;
        }

        return WindowBinding.IsAssociatedDocument(realm, document)
            ? realm
            : IFrameBinding.RealmForDocument(realm, document) ?? realm;
    }
}
