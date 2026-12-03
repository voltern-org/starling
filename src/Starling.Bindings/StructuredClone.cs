// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Runtime;
using Value = Starling.Js.Hosting.SerializedValue;

namespace Starling.Bindings;

internal static class StructuredClone
{
    public static Value Serialize(JsRealm realm, JsValue source)
    {
        var seen = new Dictionary<JsObject, Value>(ReferenceEqualityComparer.Instance);
        return Visit(source);

        Value Visit(JsValue value)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (!value.IsObject)
            {
                return value.Kind switch
                {
                    JsValueKind.Undefined => new Value.Undefined(),
                    JsValueKind.Null => new Value.Null(),
                    JsValueKind.Boolean => new Value.Boolean(value.AsBool),
                    JsValueKind.String => new Value.Text(value.AsString),
                    JsValueKind.Number => new Value.Number(value.AsNumber),
                    JsValueKind.BigInt => new Value.Integer(value.AsBigInt),
                    _ => throw DomExceptionBinding.Throw(realm, "DataCloneError", "Cannot clone a symbol."),
                };
            }
            var obj = value.AsObject;
            if (seen.TryGetValue(obj, out var existing))
            {
                return existing;
            }
            Value copy = obj switch
            {
                JsDate d => new Value.Date(d.TimeValueMs),
                JsMap => new Value.Map(),
                JsSet => new Value.Set(),
                JsArray a => new Value.Array((uint)a.LengthLong),
                JsArrayBuffer { IsDetached: false, IsShared: false } b => new Value.Buffer(b.GetSpan().ToArray()),
                JsTypedArray { IsOutOfBounds: false } a => new Value.TypedArray(Enum.Parse<Value.ElementType>(a.Kind.ToString()),
                    (Value.Buffer)Visit(JsValue.Object(a.Buffer)), a.ByteOffset, a.Length),
                JsDataView { IsOutOfBounds: false } d => new Value.DataView((Value.Buffer)Visit(JsValue.Object(d.Buffer)), d.ByteOffset, d.ViewByteLength),
                FileObject f => new Value.File(f.Bytes.ToArray(), f.Type, f.Name, f.LastModified),
                BlobObject b => new Value.Blob(b.Bytes.ToArray(), b.Type),
                _ when obj.GetType() == typeof(JsObject) && !obj.IsErrorExotic && !obj.IsArgumentsExotic
                    && obj.Prototype != realm.DomExceptionPrototype
                    && EventTargetBinding.ResolveHost(value) is null && !EventTargetBinding.TryGetHostEvent(value, out _) => new Value.Object(),
                _ => throw DomExceptionBinding.Throw(realm, "DataCloneError", "Unsupported structured clone type."),
            };
            seen.Add(obj, copy);
            switch (copy)
            {
                case Value.Map m:
                    foreach (var (key, item) in ((JsMap)obj).LiveEntries())
                    {
                        m.Entries.Add((Visit(key), Visit(item)));
                    }
                    break;
                case Value.Set s:
                    foreach (var item in ((JsSet)obj).LiveValues())
                    {
                        s.Values.Add(Visit(item));
                    }
                    break;
                case Value.Object or Value.Array:
                    var props = copy is Value.Object o ? o.Properties : ((Value.Array)copy).Properties;
                    foreach (var key in obj.EnumerableKeys().ToArray())
                    {
                        props.Add(key, Visit(obj.Get(key)));
                    }
                    break;
            }
            return copy;
        }
    }

    public static JsValue Deserialize(JsRealm realm, Value source)
    {
        var seen = new Dictionary<Value, JsObject>(ReferenceEqualityComparer.Instance);
        return Visit(source);

        JsObject Prototype(string name) => realm.GlobalObject.Get(name).AsObject.Get("prototype").AsObject;

        JsValue Visit(Value value)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            switch (value)
            {
                case Value.Null: return JsValue.Null;
                case Value.Undefined: return JsValue.Undefined;
                case Value.Boolean b: return JsValue.Boolean(b.Value);
                case Value.Number n: return JsValue.Number(n.Value);
                case Value.Text t: return JsValue.String(t.Value);
                case Value.Integer i: return JsValue.BigInt(i.Value);
            }
            if (seen.TryGetValue(value, out var existing))
            {
                return JsValue.Object(existing);
            }
            JsObject obj = value switch
            {
                Value.Date d => new JsDate(realm, d.Milliseconds),
                Value.Map => new JsMap(realm),
                Value.Set => new JsSet(realm),
                Value.Array => new JsArray(realm),
                Value.Object => realm.NewOrdinaryObject(),
                Value.Buffer b => CoreWebApiBinding.NewArrayBuffer(realm, b.Bytes),
                Value.TypedArray a => new JsTypedArray(Prototype(a.Type + "Array"), Enum.Parse<JsTypedArrayKind>(a.Type.ToString()),
                    (JsArrayBuffer)Visit(a.Backing).AsObject, a.ByteOffset, a.Length),
                Value.DataView d => new JsDataView(realm.DataViewPrototype, (JsArrayBuffer)Visit(d.Backing).AsObject, d.ByteOffset, d.ByteLength, false),
                Value.Blob b => new BlobObject(Prototype("Blob"), b.Bytes.ToArray(), b.Type),
                Value.File f => new FileObject(Prototype("File"), f.Bytes.ToArray(), f.Type, f.Name, f.LastModified),
                _ => throw new InvalidOperationException(),
            };
            seen.Add(value, obj);
            switch (value)
            {
                case Value.Map m:
                    foreach (var (key, item) in m.Entries)
                    {
                        ((JsMap)obj).Set(Visit(key), Visit(item));
                    }
                    break;
                case Value.Set s:
                    foreach (var item in s.Values)
                    {
                        ((JsSet)obj).Add(Visit(item));
                    }
                    break;
                case Value.Array or Value.Object:
                    if (value is Value.Array array)
                    {
                        obj.Set("length", JsValue.Number(array.Length));
                    }
                    foreach (var (key, item) in value is Value.Object o ? o.Properties : ((Value.Array)value).Properties)
                    {
                        obj.DefineOwnProperty(key, PropertyDescriptor.Data(Visit(item), true, true, true));
                    }
                    break;
            }
            return JsValue.Object(obj);
        }
    }
}
