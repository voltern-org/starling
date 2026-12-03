using System.Runtime.CompilerServices;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>
/// §22.2.9 RegExp String Iterator — the iterator returned by
/// <c>String.prototype.matchAll(re)</c> / <c>RegExp.prototype[@@matchAll]</c>.
/// Holds the species-constructed matcher OBJECT and drives §22.2.7.1
/// RegExpExec per <c>.next()</c>, so a subclass or monkey-patched
/// <c>exec</c>/<c>lastIndex</c> is honored.
/// </summary>
internal sealed class JsRegExpStringIterator : JsObject
{
    // One %RegExpStringIteratorPrototype% per realm, made when the realm
    // first creates an iterator; only an iterator can reach it.
    private static readonly ConditionalWeakTable<JsRealm, JsObject> Prototypes = new();

    private readonly JsObject _matcher;
    private readonly string _input;
    private readonly bool _global;
    private readonly bool _unicode;
    private bool _done;

    public JsRegExpStringIterator(JsRealm realm, JsObject matcher, string input, bool global, bool unicode)
        : base(Prototypes.GetValue(realm, CreatePrototype))
    {
        _matcher = matcher;
        _input = input;
        _global = global;
        _unicode = unicode;
    }

    /// <summary>§22.2.9.2 %RegExpStringIteratorPrototype%: inherits
    /// %IteratorPrototype%, with <c>next</c> and a toStringTag.</summary>
    private static JsObject CreatePrototype(JsRealm realm)
    {
        var proto = new JsObject(realm.IteratorPrototype);
        var nextFn = new JsNativeFunction(realm, "next", 0,
            (thisV, _) => thisV.IsObject && thisV.AsObject is JsRegExpStringIterator it
                ? it.Next(realm)
                : throw new JsThrow(realm.NewTypeError("%RegExpStringIteratorPrototype%.next called on incompatible receiver")),
            isConstructor: false);
        proto.DefineOwnProperty("next", PropertyDescriptor.BuiltinMethod(JsValue.Object(nextFn)));
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("RegExp String Iterator"), writable: false, enumerable: false, configurable: true));
        return proto;
    }

    /// <summary>§22.2.9.2.1 %RegExpStringIteratorPrototype%.next.</summary>
    private JsValue Next(JsRealm realm)
    {
        if (_done)
        {
            return IteratorIntrinsics.MakeResult(realm, JsValue.Undefined, done: true);
        }

        var vm = realm.ActiveVm;
        var result = RegExpCtor.RegExpExec(realm, _matcher, _input);
        if (result.IsNull)
        {
            _done = true;
            return IteratorIntrinsics.MakeResult(realm, JsValue.Undefined, done: true);
        }

        if (!_global)
        {
            _done = true;
            return IteratorIntrinsics.MakeResult(realm, result, done: false);
        }

        // An empty match advances lastIndex so the loop terminates.
        var matchStr = AbstractOperations.ToStringJs(vm, AbstractOperations.Get(vm, result.AsObject, "0"));
        if (matchStr.Length == 0)
        {
            var thisIndex = RegExpCtor.ToLengthObservable(realm, AbstractOperations.Get(vm, _matcher, "lastIndex"));
            RegExpCtor.SetLastIndexOrThrow(realm, _matcher, RegExpCtor.AdvanceLastIndex(_input, thisIndex, _unicode));
        }

        return IteratorIntrinsics.MakeResult(realm, result, done: false);
    }
}
