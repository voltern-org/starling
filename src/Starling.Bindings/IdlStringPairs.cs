// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static class IdlStringPairs
{
    // Read @@iterator once: a getter can return a different method on its next call.
    internal static IEnumerable<KeyValuePair<string, string>> Convert(JsRealm realm, JsValue init, Func<JsRealm, JsValue, string> convert)
    {
        if (!init.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Expected a sequence of pairs or a record."));
        }

        var vm = realm.ActiveVm;
        var method = AbstractOperations.GetMethod(vm, init, SymbolCtor.Iterator);
        if (method.IsUndefined)
        {
            var entries = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in init.AsObject.OwnPropertyKeys.ToArray())
            {
                if (init.AsObject.GetOwnPropertyDescriptor(key) is not { Enumerable: true })
                {
                    continue;
                }

                var name = convert(realm, key.IsSymbol ? JsValue.Symbol(key.AsSymbol) : JsValue.String(key.AsString));
                entries[name] = convert(realm, AbstractOperations.Get(vm, init.AsObject, key));
            }

            return entries;
        }

        var iterator = AbstractOperations.Call(vm, method, init, []);
        if (!iterator.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Iterator method did not return an object."));
        }

        var outer = new IteratorRecord(iterator, AbstractOperations.Get(vm, iterator.AsObject, "next"), Done: false);
        var pairs = new List<List<string>>();
        while (AbstractOperations.IteratorStep(realm, vm, ref outer) is { } step)
        {
            var item = AbstractOperations.IteratorValue(vm, step);
            if (!item.IsObject)
            {
                throw new JsThrow(realm.NewTypeError("Expected a pair of strings."));
            }

            var inner = AbstractOperations.GetIterator(realm, vm, item);
            var pair = new List<string>(2);
            while (AbstractOperations.IteratorStep(realm, vm, ref inner) is { } part)
            {
                pair.Add(convert(realm, AbstractOperations.IteratorValue(vm, part)));
            }

            pairs.Add(pair);
        }

        // Web IDL converts the complete sequence before the constructor checks pair lengths.
        return pairs.Select(pair => pair.Count == 2 ? new KeyValuePair<string, string>(pair[0], pair[1])
            : throw new JsThrow(realm.NewTypeError("Each pair must contain two strings.")));
    }

    private sealed class PairIterator<T, TEntry>(JsObject prototype, T owner, Func<T, IReadOnlyList<TEntry>> entries,
        Func<TEntry, JsValue> select) : JsObject(prototype)
    {
        private int _index;

        public JsValue Next(JsRealm realm)
        {
            var list = entries(owner);
            bool more = _index < list.Count;
            var result = new JsObject(realm.ObjectPrototype);
            result.DefineOwnProperty("value", PropertyDescriptor.Data(more ? select(list[_index++]) : JsValue.Undefined));
            result.DefineOwnProperty("done", PropertyDescriptor.Data(JsValue.Boolean(!more)));
            return JsValue.Object(result);
        }
    }

    internal static void InstallIterable<T>(JsRealm realm, JsObject prototype, string name, Func<T, IReadOnlyList<KeyValuePair<string, string>>> entries) where T : class
        => InstallIterable(realm, prototype, name, entries, static kv => kv.Key, static kv => JsValue.String(kv.Value));

    internal static void InstallIterable<T, TEntry>(JsRealm realm, JsObject prototype, string name,
        Func<T, IReadOnlyList<TEntry>> entries, Func<TEntry, string> keyOf, Func<TEntry, JsValue> valueOf) where T : class
    {
        void Method(JsObject target, string member, int length, Func<JsValue, JsValue[], JsValue> body) =>
            target.DefineOwnProperty(member, PropertyDescriptor.Data(JsValue.Object(new JsNativeFunction(realm, member, length, body, isConstructor: false))));

        var iteratorPrototype = new JsObject(realm.IteratorPrototype);
        iteratorPrototype.DefineOwnProperty(SymbolCtor.ToStringTag, PropertyDescriptor.Data(JsValue.String(name + " Iterator"), false, false, true));
        Method(iteratorPrototype, "next", 0, (self, _) =>
            self.IsObject && self.AsObject is PairIterator<T, TEntry> iterator
                ? iterator.Next(realm) : throw new JsThrow(realm.NewTypeError("Illegal iterator receiver")));

        void Install(string method, Func<TEntry, JsValue> select) =>
            Method(prototype, method, 0, (self, _) =>
            {
                var owner = IdlMarshal.Receiver<T>(realm, self, name, method);
                return JsValue.Object(new PairIterator<T, TEntry>(iteratorPrototype, owner, entries, select));
            });

        Install("entries", entry => JsValue.Object(new JsArray(realm, [JsValue.String(keyOf(entry)), valueOf(entry)])));
        Install("keys", entry => JsValue.String(keyOf(entry)));
        Install("values", valueOf);
        prototype.DefineOwnProperty(SymbolCtor.Iterator, PropertyDescriptor.BuiltinMethod(prototype.Get("entries")));
        Method(prototype, "forEach", 1, (self, args) =>
        {
            var owner = IdlMarshal.Receiver<T>(realm, self, name, "forEach");
            var callback = IdlMarshal.Argument(args, 0);
            if (!AbstractOperations.IsCallable(callback))
            {
                throw new JsThrow(realm.NewTypeError("forEach requires a callable"));
            }

            for (int index = 0; ; index++)
            {
                var list = entries(owner);
                if (index >= list.Count)
                {
                    break;
                }

                var entry = list[index];
                AbstractOperations.Call(realm.ActiveVm, callback, IdlMarshal.Argument(args, 1), [valueOf(entry), JsValue.String(keyOf(entry)), self]);
            }

            return JsValue.Undefined;
        });
    }
}
