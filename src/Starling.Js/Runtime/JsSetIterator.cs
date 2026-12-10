using Starling.Js.Intrinsics;

namespace Starling.Js.Runtime;

/// <summary>§24.2.5 Set Iterator kind tag.</summary>
public enum SetIteratorKind { Value, KeyAndValue }

/// <summary>§24.2.5 Set Iterator instances. Spec's <c>keys</c> and
/// <c>values</c> both produce a <see cref="SetIteratorKind.Value"/> iterator;
/// <c>entries</c> produces <see cref="SetIteratorKind.KeyAndValue"/> which
/// yields <c>[v, v]</c> pairs per §24.2.3.6.</summary>
public sealed class JsSetIterator : JsObject
{
    private readonly JsSet _set;
    private readonly SetIteratorKind _kind;
    private int _nextIndex;
    private bool _done;

    public JsSetIterator(JsRealm realm, JsSet set, SetIteratorKind kind)
        : base(realm.SetIteratorPrototype)
    {
        _set = set;
        _kind = kind;
        _nextIndex = 0;
    }

    public JsValue Next(JsRealm realm)
        => TryNext(realm, out var value)
            ? IteratorIntrinsics.MakeResult(realm, value, done: false)
            : IteratorIntrinsics.MakeResult(realm, JsValue.Undefined, done: true);

    /// <summary>The steps of %SetIteratorPrototype%.next without its result
    /// object: false when the iterator is done.</summary>
    internal bool TryNext(JsRealm realm, out JsValue value)
    {
        if (!_done)
        {
            while (_nextIndex < _set.SlotCount)
            {
                var index = _nextIndex++;
                if (!_set.TryGetSlot(index, out var element))
                {
                    continue;
                }

                value = _kind switch
                {
                    SetIteratorKind.Value => element,
                    SetIteratorKind.KeyAndValue => MakePair(realm, element),
                    _ => throw new InvalidOperationException($"unknown set iterator kind {_kind}"),
                };
                return true;
            }

            _done = true;
        }

        value = JsValue.Undefined;
        return false;
    }

    private static JsValue MakePair(JsRealm realm, JsValue value)
    {
        var arr = new JsArray(realm);
        arr.Push(value);
        arr.Push(value);
        return JsValue.Object(arr);
    }
}
