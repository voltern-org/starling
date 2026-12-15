// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom.Events;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// Installs <c>AbortController</c> and <c>AbortSignal</c> (DOM Standard §3.1)
/// in every realm that has <c>EventTarget</c>.
/// </summary>
internal static class AbortBinding
{
    private static readonly ConditionalWeakTable<JsRealm, StrongBox<Func<Action, int, int>>> Timers = [];

    /// <summary>Lets <c>AbortSignal.timeout</c> schedule on the realm's event
    /// loop. The function queues the action after the delay in milliseconds.</summary>
    internal static void UseTimers(JsRealm realm, Func<Action, int, int> setTimeout) =>
        Timers.AddOrUpdate(realm, new StrongBox<Func<Action, int, int>>(setTimeout));

    /// <summary>Queues <paramref name="steps"/> on the timer task source of the
    /// realm's event loop after <paramref name="delay"/> milliseconds. A realm
    /// without an event loop never runs them.</summary>
    internal static void RunAfter(JsRealm realm, Action steps, int delay)
    {
        if (Timers.TryGetValue(realm, out var timers) && timers.Value is { } setTimeout)
        {
            setTimeout(steps, delay);
        }
    }

    public static void Install(JsRealm realm)
    {
        if (realm.AbortSignalPrototype is not null || !IdlInterfaces.TryBeginGroup(realm, "Abort"))
        {
            return;
        }

        var signalPrototype = IdlInterfaces.Define<AbortSignalObject>(realm, "AbortSignal", "EventTarget");
        var signalInterface = IdlInterfaces.InterfaceObject(realm, "AbortSignal");
        realm.AbortSignalPrototype = signalPrototype;
        realm.AbortSignalConstructor = signalInterface;

        IdlInterfaces.Operation(realm, signalInterface, "abort", 0, (_, args) =>
        {
            var signal = AbortSignalObject.Create(realm);
            signal.SignalAbort(realm, IdlMarshal.Argument(args, 0));
            return JsValue.Object(signal);
        });
        IdlInterfaces.Operation(realm, signalInterface, "timeout", 1, (_, args) =>
        {
            IdlMarshal.RequireArguments(realm, args, 1, "AbortSignal", "timeout");
            var milliseconds = IdlMarshal.ToUnsignedLongLongEnforceRange(realm, args[0]);
            var signal = AbortSignalObject.Create(realm);
            if (Timers.TryGetValue(realm, out var timers) && timers.Value is { } setTimeout)
            {
                var delay = milliseconds > int.MaxValue ? int.MaxValue : (int)milliseconds;
                setTimeout(() => signal.SignalAbort(realm, DomExceptionBinding.Make(realm, "TimeoutError", "The operation timed out.")), delay);
            }

            return JsValue.Object(signal);
        });
        IdlInterfaces.Operation(realm, signalInterface, "any", 1, (_, args) =>
        {
            IdlMarshal.RequireArguments(realm, args, 1, "AbortSignal", "any");
            return JsValue.Object(AbortSignalObject.CreateDependent(realm, ToSignalSequence(realm, args[0])));
        });

        IdlInterfaces.Getter(realm, signalPrototype, "aborted", thisValue =>
            JsValue.Boolean(AbortSignalObject.Require(realm, thisValue).Aborted));
        IdlInterfaces.Getter(realm, signalPrototype, "reason", thisValue =>
            AbortSignalObject.Require(realm, thisValue).Reason);
        IdlInterfaces.Operation(realm, signalPrototype, "throwIfAborted", 0, (thisValue, _) =>
        {
            var signal = AbortSignalObject.Require(realm, thisValue);
            return signal.Aborted ? throw new JsThrow(signal.Reason) : JsValue.Undefined;
        });

        InstallController(realm);
    }

    private static void InstallController(JsRealm realm)
    {
        var prototype = new JsObject(realm.ObjectPrototype);
        realm.AbortControllerPrototype = prototype;
        IdlInterfaces.Getter(realm, prototype, "signal", thisValue =>
            JsValue.Object(AbortControllerObject.Require(realm, thisValue).Signal));
        IdlInterfaces.Operation(realm, prototype, "abort", 0, (thisValue, args) =>
        {
            AbortControllerObject.Require(realm, thisValue).Signal.SignalAbort(realm, IdlMarshal.Argument(args, 0));
            return JsValue.Undefined;
        });

        var constructor = new JsNativeFunction(realm, "AbortController", 0, (newTarget, _) =>
        {
            var instancePrototype = IdlInterfaces.NewTargetPrototype(realm, newTarget, "AbortController", prototype);
            return JsValue.Object(new AbortControllerObject(instancePrototype, AbortSignalObject.Create(realm)));
        }, isConstructor: true);
        constructor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(prototype), writable: false, enumerable: false, configurable: false));
        prototype.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(constructor), writable: true, enumerable: false, configurable: true));
        prototype.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("AbortController"), writable: false, enumerable: false, configurable: true));
        realm.AbortControllerConstructor = constructor;
        realm.GlobalObject.DefineOwnProperty("AbortController",
            PropertyDescriptor.Data(JsValue.Object(constructor), writable: true, enumerable: false, configurable: true));
    }

    /// <summary>Web IDL conversion to <c>sequence&lt;AbortSignal&gt;</c>.</summary>
    private static List<AbortSignalObject> ToSignalSequence(JsRealm realm, JsValue value)
    {
        if (!value.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Failed to execute 'any' on 'AbortSignal': The provided value cannot be converted to a sequence."));
        }

        var vm = realm.ActiveVm;
        var method = AbstractOperations.GetMethod(vm, value, SymbolCtor.Iterator);
        if (method.IsUndefined)
        {
            throw new JsThrow(realm.NewTypeError("Failed to execute 'any' on 'AbortSignal': The object must have a callable @@iterator property."));
        }

        var iterator = AbstractOperations.Call(vm, method, value, []);
        if (!iterator.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Iterator method did not return an object."));
        }

        var record = new IteratorRecord(iterator, AbstractOperations.Get(vm, iterator.AsObject, "next"), Done: false);
        var signals = new List<AbortSignalObject>();
        while (AbstractOperations.IteratorStep(realm, vm, ref record) is { } step)
        {
            var item = AbstractOperations.IteratorValue(vm, step);
            signals.Add(item.IsObject && item.AsObject is AbortSignalObject signal
                ? signal
                : throw new JsThrow(realm.NewTypeError("Failed to execute 'any' on 'AbortSignal': Failed to convert value to 'AbortSignal'.")));
        }

        return signals;
    }
}

/// <summary>A registered abort algorithm. <see cref="Remove"/> takes it off its
/// signal before the signal aborts.</summary>
internal sealed class AbortAlgorithm
{
    private readonly AbortSignalObject _signal;

    internal AbortAlgorithm(AbortSignalObject signal, Action<JsValue> run)
    {
        _signal = signal;
        Run = run;
    }

    internal Action<JsValue> Run { get; }

    public void Remove() => _signal.RemoveAlgorithm(this);
}

/// <summary>An <c>AbortSignal</c>. Its members run on the script thread.</summary>
internal sealed class AbortSignalObject : JsObject
{
    private readonly List<AbortAlgorithm> _algorithms = [];

    // A dependent signal's sources are never dependent themselves, so aborting
    // a source reaches every dependent in one step, however deeply AbortSignal.any
    // calls were nested.
    private readonly List<AbortSignalObject> _sourceSignals = [];

    // The DOM Standard holds dependents weakly. A source keeps a dependent alive
    // only while aborting it can be observed: it has abort algorithms or abort
    // listeners. A dropped dependent is then collected and pruned.
    private readonly List<WeakReference<AbortSignalObject>> _dependentSignals = [];
    private readonly HashSet<AbortSignalObject> _observedDependents = [];
    private int _pruneAt = 16;
    private bool _dependent;

    private AbortSignalObject(JsObject prototype) : base(prototype)
    {
        HostTarget = new AbortSignalTarget(this);
    }

    public bool Aborted => !Reason.IsUndefined;

    /// <summary>The abort reason; undefined while the signal is not aborted.</summary>
    public JsValue Reason { get; private set; } = JsValue.Undefined;

    public EventTarget HostTarget { get; }

    /// <summary>The dependents this source still tracks, after dropping collected ones.</summary>
    internal int TrackedDependentCount
    {
        get
        {
            Prune();
            return _dependentSignals.Count;
        }
    }

    /// <summary>A new signal of <paramref name="realm"/> that is not aborted.</summary>
    public static AbortSignalObject Create(JsRealm realm)
    {
        var prototype = realm.AbortSignalPrototype
            ?? throw new InvalidOperationException("AbortSignal is not installed in this realm.");
        var signal = new AbortSignalObject(prototype);
        EventTargetBinding.BindWrapper(signal, signal.HostTarget);
        return signal;
    }

    /// <summary>DOM "create a dependent abort signal".</summary>
    public static AbortSignalObject CreateDependent(JsRealm realm, IEnumerable<AbortSignalObject> signals)
    {
        var result = Create(realm);
        var list = signals as IReadOnlyCollection<AbortSignalObject> ?? [.. signals];
        foreach (var signal in list)
        {
            if (signal.Aborted)
            {
                result.Reason = signal.Reason;
                return result;
            }
        }

        result._dependent = true;
        foreach (var signal in list)
        {
            if (!signal._dependent)
            {
                result.AddSource(signal);
                continue;
            }

            foreach (var source in signal._sourceSignals)
            {
                result.AddSource(source);
            }
        }

        return result;
    }

    private void AddSource(AbortSignalObject source)
    {
        if (!_sourceSignals.Contains(source))
        {
            _sourceSignals.Add(source);
            source.AddDependent(this);
        }
    }

    private void AddDependent(AbortSignalObject dependent)
    {
        if (_dependentSignals.Count >= _pruneAt)
        {
            Prune();
            _pruneAt = Math.Max(16, _dependentSignals.Count * 2);
        }

        _dependentSignals.Add(new WeakReference<AbortSignalObject>(dependent));
    }

    private void Prune() => _dependentSignals.RemoveAll(static d => !d.TryGetTarget(out _));

    /// <summary>Keeps this dependent alive from its sources while aborting it
    /// can be observed.</summary>
    internal void UpdateObserved()
    {
        if (!_dependent)
        {
            return;
        }

        var observed = !Aborted && (_algorithms.Count > 0 || HostTarget.HasEventListener("abort"));
        foreach (var source in _sourceSignals)
        {
            if (observed)
            {
                source._observedDependents.Add(this);
            }
            else
            {
                source._observedDependents.Remove(this);
            }
        }
    }

    /// <summary>"Add" an abort algorithm. Does nothing and returns null when the
    /// signal is already aborted.</summary>
    public AbortAlgorithm? Add(Action<JsValue> algorithm)
    {
        if (Aborted)
        {
            return null;
        }

        var registration = new AbortAlgorithm(this, algorithm);
        _algorithms.Add(registration);
        UpdateObserved();
        return registration;
    }

    internal void RemoveAlgorithm(AbortAlgorithm algorithm)
    {
        _algorithms.Remove(algorithm);
        UpdateObserved();
    }

    /// <summary>DOM "signal abort". An undefined <paramref name="reason"/>
    /// becomes a new "AbortError" DOMException.</summary>
    public void SignalAbort(JsRealm realm, JsValue reason)
    {
        if (Aborted)
        {
            return;
        }

        Reason = reason.IsUndefined ? DomExceptionBinding.Make(realm, "AbortError", "The operation was aborted.") : reason;
        var dependentsToAbort = new List<AbortSignalObject>();
        foreach (var weak in _dependentSignals)
        {
            if (weak.TryGetTarget(out var dependent) && !dependent.Aborted)
            {
                dependent.Reason = Reason;
                dependentsToAbort.Add(dependent);
            }
        }

        _dependentSignals.Clear();
        _observedDependents.Clear();
        RunAbortSteps();
        foreach (var dependent in dependentsToAbort)
        {
            dependent.RunAbortSteps();
        }
    }

    private void RunAbortSteps()
    {
        var algorithms = _algorithms.ToArray();
        _algorithms.Clear();
        foreach (var algorithm in algorithms)
        {
            algorithm.Run(Reason);
        }

        HostTarget.DispatchEvent(new Event("abort") { IsTrusted = true });
        UpdateObserved();
    }

    public static AbortSignalObject Require(JsRealm realm, JsValue thisValue) =>
        thisValue.IsObject && thisValue.AsObject is AbortSignalObject signal
            ? signal
            : throw new JsThrow(realm.NewTypeError("'this' is not an AbortSignal"));
}

/// <summary>The event target of an <c>AbortSignal</c>. It tells the signal
/// when abort listeners come and go.</summary>
internal sealed class AbortSignalTarget(AbortSignalObject signal) : EventTarget
{
    protected override void ListenersChanged(string type)
    {
        if (type == "abort")
        {
            signal.UpdateObserved();
        }
    }
}

internal sealed class AbortControllerObject(JsObject prototype, AbortSignalObject signal) : JsObject(prototype)
{
    public AbortSignalObject Signal { get; } = signal;

    public static AbortControllerObject Require(JsRealm realm, JsValue thisValue) =>
        thisValue.IsObject && thisValue.AsObject is AbortControllerObject controller
            ? controller
            : throw new JsThrow(realm.NewTypeError("'this' is not an AbortController"));
}
