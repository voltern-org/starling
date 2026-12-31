// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Starling.Css.Cssom;
using Starling.Dom;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class CssomBindings
{
    private const string FeatureMapInterface = "CSSFontFeatureValuesMap";

    // Web IDL maplike iterators must see edits made after iteration began.
    // The backing Map belongs to the wrapper's realm, not the style sheet.
    private static readonly ConditionalWeakTable<JsObject, JsMap> FeatureMaps = new();

    private static JsMap FeatureEntries(JsRealm realm, JsObject wrapper, CssomFontFeatureValuesMap self)
    {
        if (FeatureMaps.TryGetValue(wrapper, out var entries))
        {
            return entries;
        }

        ((JsGlobalObject)realm.GlobalObject).EnsureInstalled("Map");
        entries = new JsMap(realm);
        foreach (var (name, indexes) in self.Entries)
        {
            entries.Set(JsValue.String(name), FeatureSequence(realm, indexes));
        }
        FeatureMaps.Add(wrapper, entries);
        return entries;
    }

    private static JsValue FeatureSequence(JsRealm realm, ImmutableArray<uint> indexes)
    {
        var values = new JsArray(realm);
        foreach (var index in indexes)
        {
            values.Push(JsValue.Number(index));
        }
        return JsValue.Object(values);
    }

    private static partial void InstallCSSFontFeatureValuesMapMaplike(JsRealm realm, JsObject prototype)
    {
        CssomFontFeatureValuesMap Self(JsValue receiver, string name)
            => IdlMarshal.Receiver<CssomFontFeatureValuesMap>(realm, receiver, FeatureMapInterface, name);

        string Key(JsValue[] args, string operation)
        {
            IdlMarshal.RequireArguments(realm, args, 1, FeatureMapInterface, operation);
            return IdlMarshal.ToDomString(realm, args[0]);
        }

        JsValue Iterator(JsValue receiver, string name, MapIteratorKind kind)
        {
            var map = Self(receiver, name);
            return JsValue.Object(new JsMapIterator(realm, FeatureEntries(realm, receiver.AsObject, map), kind));
        }

        IdlInterfaces.Getter(realm, prototype, "size", receiver => JsValue.Number(Self(receiver, "size").Count));
        IdlInterfaces.Operation(realm, prototype, "get", 1, (receiver, args) =>
            Self(receiver, "get").TryGetValue(Key(args, "get"), out var indexes)
                ? FeatureSequence(realm, indexes) : JsValue.Undefined);
        IdlInterfaces.Operation(realm, prototype, "has", 1, (receiver, args) =>
            JsValue.Boolean(Self(receiver, "has").TryGetValue(Key(args, "has"), out _)));
        IdlInterfaces.Operation(realm, prototype, "delete", 1, (receiver, args) =>
        {
            var self = Self(receiver, "delete");
            var key = Key(args, "delete");
            var deleted = self.Delete(key);
            if (deleted && FeatureMaps.TryGetValue(receiver.AsObject, out var map))
            {
                map.Delete(JsValue.String(key));
            }
            return JsValue.Boolean(deleted);
        });
        IdlInterfaces.Operation(realm, prototype, "clear", 0, (receiver, _) =>
        {
            Self(receiver, "clear").Clear();
            if (FeatureMaps.TryGetValue(receiver.AsObject, out var map))
            {
                map.Clear();
            }
            return JsValue.Undefined;
        });

        var entries = new JsNativeFunction(realm, "entries", 0, (receiver, _) => Iterator(receiver, "entries", MapIteratorKind.KeyAndValue));
        prototype.DefineOwnProperty("entries", PropertyDescriptor.Data(JsValue.Object(entries), writable: true, enumerable: true, configurable: true));
        prototype.DefineOwnProperty(SymbolCtor.Iterator, PropertyDescriptor.Data(JsValue.Object(entries), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.Operation(realm, prototype, "keys", 0, (receiver, _) => Iterator(receiver, "keys", MapIteratorKind.Key));
        IdlInterfaces.Operation(realm, prototype, "values", 0, (receiver, _) => Iterator(receiver, "values", MapIteratorKind.Value));
        IdlInterfaces.Operation(realm, prototype, "forEach", 1, (receiver, args) =>
        {
            var self = Self(receiver, "forEach");
            var callback = IdlMarshal.Argument(args, 0);
            if (!AbstractOperations.IsCallable(callback))
            {
                throw new JsThrow(realm.NewTypeError("CSSFontFeatureValuesMap.forEach requires a function."));
            }

            var thisArg = IdlMarshal.Argument(args, 1);
            foreach (var (key, value) in FeatureEntries(realm, receiver.AsObject, self).LiveEntries())
            {
                AbstractOperations.Call(realm.ActiveVm, callback, thisArg, [value, key, receiver]);
            }
            return JsValue.Undefined;
        });
    }

    private static partial JsValue CSSFontFeatureValuesMapSet(JsRealm realm, CssomFontFeatureValuesMap self, JsValue[] args)
    {
        var name = IdlMarshal.ToDomString(realm, args[0]);
        var indexes = FeatureIndexes(realm, args[1]);
        try
        {
            self.Set(name, indexes);
        }
        catch (DomException ex)
        {
            throw DomExceptionBinding.Throw(realm, ex.Name, ex.Message);
        }
        if (FeatureMaps.TryGetValue(IdlInterfaces.Wrap(realm, self).AsObject, out var entries))
        {
            entries.Set(JsValue.String(name), FeatureSequence(realm, indexes));
        }

        return JsValue.Undefined;
    }

    // The union accepts either one unsigned long or an iterable sequence.
    private static ImmutableArray<uint> FeatureIndexes(JsRealm realm, JsValue value)
    {
        var vm = realm.ActiveVm;
        if (!value.IsObject || AbstractOperations.GetMethod(vm, value, SymbolCtor.Iterator) is not { IsUndefined: false } method)
        {
            return [AbstractOperations.ToUint32(realm, value)];
        }

        var iterator = AbstractOperations.Call(vm, method, value, []);
        if (!iterator.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("The iterator method did not return an object."));
        }

        var record = new IteratorRecord(iterator, AbstractOperations.Get(vm, iterator.AsObject, "next"), Done: false);
        var result = ImmutableArray.CreateBuilder<uint>();
        while (AbstractOperations.IteratorStep(realm, vm, ref record) is { } step)
        {
            result.Add(AbstractOperations.ToUint32(realm, AbstractOperations.IteratorValue(vm, step)));
        }

        return result.DrainToImmutable();
    }
}
