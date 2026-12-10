using Starling.Js.Intrinsics;

namespace Starling.Js.Runtime;

/// <summary>§24.1.5 Map Iterator kind tag.</summary>
public enum MapIteratorKind { Key, Value, KeyAndValue }

/// <summary>§24.1.5 Map Iterator instances. Mirrors
/// <see cref="JsArrayIterator"/>'s shape — inherits from
/// %MapIteratorPrototype% which in turn inherits from %IteratorPrototype%.
/// Walks the backing list of slots, skipping tombstones.</summary>
public sealed class JsMapIterator : JsObject
{
    private readonly JsMap _map;
    private readonly MapIteratorKind _kind;
    private int _nextIndex;
    private bool _done;

    public JsMapIterator(JsRealm realm, JsMap map, MapIteratorKind kind)
        : base(realm.MapIteratorPrototype)
    {
        _map = map;
        _kind = kind;
        _nextIndex = 0;
    }

    public JsValue Next(JsRealm realm)
        => TryNext(realm, out var value)
            ? IteratorIntrinsics.MakeResult(realm, value, done: false)
            : IteratorIntrinsics.MakeResult(realm, JsValue.Undefined, done: true);

    /// <summary>The steps of %MapIteratorPrototype%.next without its result
    /// object: false when the iterator is done.</summary>
    internal bool TryNext(JsRealm realm, out JsValue value)
    {
        if (!_done)
        {
            while (_nextIndex < _map.SlotCount)
            {
                var index = _nextIndex++;
                if (!_map.TryGetSlot(index, out var key, out var element))
                {
                    continue;
                }

                value = _kind switch
                {
                    MapIteratorKind.Key => key,
                    MapIteratorKind.Value => element,
                    MapIteratorKind.KeyAndValue => MakePair(realm, key, element),
                    _ => throw new InvalidOperationException($"unknown map iterator kind {_kind}"),
                };
                return true;
            }

            _done = true;
        }

        value = JsValue.Undefined;
        return false;
    }

    private static JsValue MakePair(JsRealm realm, JsValue key, JsValue value)
    {
        var arr = new JsArray(realm);
        arr.Push(key);
        arr.Push(value);
        return JsValue.Object(arr);
    }
}
