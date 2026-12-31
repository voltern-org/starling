// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using Starling.Css.Geometry;
using Starling.Js.Runtime;
using Value = Starling.Js.Hosting.SerializedValue;

namespace Starling.Bindings;

internal static class StructuredClone
{
    private static readonly FrozenDictionary<Value.ElementType, (JsTypedArrayKind Kind, string Constructor)> ArrayKinds =
        new Dictionary<Value.ElementType, (JsTypedArrayKind, string)>
        {
            [Value.ElementType.Int8] = (JsTypedArrayKind.Int8, "Int8Array"),
            [Value.ElementType.Uint8] = (JsTypedArrayKind.Uint8, "Uint8Array"),
            [Value.ElementType.Uint8Clamped] = (JsTypedArrayKind.Uint8Clamped, "Uint8ClampedArray"),
            [Value.ElementType.Int16] = (JsTypedArrayKind.Int16, "Int16Array"),
            [Value.ElementType.Uint16] = (JsTypedArrayKind.Uint16, "Uint16Array"),
            [Value.ElementType.Int32] = (JsTypedArrayKind.Int32, "Int32Array"),
            [Value.ElementType.Uint32] = (JsTypedArrayKind.Uint32, "Uint32Array"),
            [Value.ElementType.Float16] = (JsTypedArrayKind.Float16, "Float16Array"),
            [Value.ElementType.Float32] = (JsTypedArrayKind.Float32, "Float32Array"),
            [Value.ElementType.Float64] = (JsTypedArrayKind.Float64, "Float64Array"),
            [Value.ElementType.BigInt64] = (JsTypedArrayKind.BigInt64, "BigInt64Array"),
            [Value.ElementType.BigUint64] = (JsTypedArrayKind.BigUint64, "BigUint64Array"),
        }.ToFrozenDictionary();

    private static readonly FrozenDictionary<JsTypedArrayKind, Value.ElementType> ElementTypes =
        ArrayKinds.ToFrozenDictionary(pair => pair.Value.Kind, pair => pair.Key);

    // A value nested deeper than the native stack allows fails like script
    // recursion does, with a RangeError, instead of ending the process. When
    // the outermost visit is already out of stack, the caller failed and not
    // the value, so the exception propagates unchanged, as stack exhaustion
    // elsewhere does.
    private static void EnsureStack(JsRealm realm, int depth)
    {
        if (RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            return;
        }

        throw depth == 0
            ? new InsufficientExecutionStackException()
            : new JsThrow(realm.NewRangeError("Maximum call stack size exceeded"));
    }

    public static Value Serialize(JsRealm realm, JsValue source) => Serialize(realm, source, transferred: null);

    /// <summary>HTML StructuredSerializeInternal with a memory that already
    /// maps each transferred object to its serialization.</summary>
    public static Value Serialize(JsRealm realm, JsValue source, IReadOnlyDictionary<JsObject, Value>? transferred)
    {
        var seen = new Dictionary<JsObject, Value>(ReferenceEqualityComparer.Instance);
        if (transferred is not null)
        {
            foreach (var (obj, value) in transferred)
            {
                seen.Add(obj, value);
            }
        }

        var depth = 0;
        return Visit(source);

        Value Visit(JsValue value)
        {
            EnsureStack(realm, depth);
            depth++;
            try
            {
                return VisitValue(value);
            }
            finally
            {
                depth--;
            }
        }

        Value VisitValue(JsValue value)
        {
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
                // HTML §2.7.4 requires concrete isolation even within one agent cluster.
                JsArrayBuffer { IsShared: true } => throw DomExceptionBinding.Throw(realm, "DataCloneError",
                    "Cloning a SharedArrayBuffer requires cross-origin isolation."),
                JsArrayBuffer { IsDetached: false } b => new Value.Buffer(b.GetSpan().ToArray()),
                JsTypedArray { IsOutOfBounds: false } a when ElementTypes.TryGetValue(a.Kind, out var type) => new Value.TypedArray(type,
                    (Value.Buffer)Visit(JsValue.Object(a.Buffer)), a.ByteOffset, a.Length),
                JsDataView { IsOutOfBounds: false } d => new Value.DataView((Value.Buffer)Visit(JsValue.Object(d.Buffer)), d.ByteOffset, d.ViewByteLength),
                IdlInterfaces.PlatformObject { Implementation: Net.WebFile f } => new Value.File(f.Bytes.ToArray(), f.Type, f.Name, f.LastModified),
                IdlInterfaces.PlatformObject { Implementation: Net.WebBlob b } => new Value.Blob(b.Bytes.ToArray(), b.Type),
                IdlInterfaces.PlatformObject { Implementation: Html.Canvas.ImageData d } =>
                    new Value.ImageData(d.Width, d.Height, d.Format, (Value.TypedArray)Visit(CanvasBindings.DataArray(realm, d))),
                IdlInterfaces.PlatformObject { Implementation: Html.Canvas.ImageBitmap b } =>
                    new Value.ImageBitmap { Pixels = CanvasBindings.CopyBitmap(realm, b) },
                IdlInterfaces.PlatformObject { Implementation: DomPointReadOnly p } => new Value.Point(p is DomPoint, p.X, p.Y, p.Z, p.W),
                IdlInterfaces.PlatformObject { Implementation: DomRectReadOnly r } => new Value.Rect(r is DomRect, r.X, r.Y, r.Width, r.Height),
                IdlInterfaces.PlatformObject { Implementation: DomQuad q } => new Value.Quad(QuadPoint(q.P1), QuadPoint(q.P2), QuadPoint(q.P3), QuadPoint(q.P4)),
                IdlInterfaces.PlatformObject { Implementation: DomMatrixReadOnly m } => new Value.Matrix(m is DomMatrix, m.Is2D,
                    m.Is2D ? [m.M11, m.M12, m.M21, m.M22, m.M41, m.M42] : m.ToFloat64Array()),
                IdlInterfaces.PlatformObject { Implementation: Net.Crypto.WebCryptoKey k } => new Value.CryptoKey(k),
                _ when DomExceptionBinding.Serialize(obj) is { } exception =>
                    new Value.DomException(exception.Name, exception.Message, exception.Quota, exception.Requested),
                _ when obj.GetType() == typeof(JsObject) && !obj.IsErrorExotic && !obj.IsArgumentsExotic
                    && EventTargetBinding.ResolveHost(value) is null && !EventTargetBinding.TryGetHostEvent(value, out _) => new Value.Object(),
                _ => throw DomExceptionBinding.Throw(realm, "DataCloneError", "Unsupported structured clone type."),
            };
            seen.Add(obj, copy);
            switch (copy)
            {
                case Value.Map m:
                    foreach (var (key, item) in ((JsMap)obj).LiveEntries().ToArray())
                    {
                        m.Entries.Add((Visit(key), Visit(item)));
                    }
                    break;
                case Value.Set s:
                    foreach (var item in ((JsSet)obj).LiveValues().ToArray())
                    {
                        s.Values.Add(Visit(item));
                    }
                    break;
                case Value.Object or Value.Array:
                    var props = copy is Value.Object o ? o.Properties : ((Value.Array)copy).Properties;
                    foreach (var key in obj.EnumerableKeys().ToArray())
                    {
                        if (obj.HasOwn(key))
                        {
                            props.Add(key, Visit(AbstractOperations.Get(realm.ActiveVm, obj, key)));
                        }
                    }
                    break;
            }
            return copy;
        }

        // Geometry § 7 sub-serialization: a point shared with another value stays shared.
        Value.Point QuadPoint(DomPoint point) => (Value.Point)Visit(IdlInterfaces.Wrap(realm, point));
    }

    public static JsValue Deserialize(JsRealm realm, Value source) => Deserialize(realm, source, ports: []);

    /// <summary>HTML StructuredDeserialize, where a transferred port stands
    /// for the entry of <paramref name="ports"/> at its index.</summary>
    public static JsValue Deserialize(JsRealm realm, Value source, IReadOnlyList<JsObject> ports)
    {
        var seen = new Dictionary<Value, JsObject>(ReferenceEqualityComparer.Instance);
        var depth = 0;
        return Visit(source);

        JsObject Prototype(string name) => realm.GlobalObject.Get(name).AsObject.Get("prototype").AsObject;

        JsValue Visit(Value value)
        {
            EnsureStack(realm, depth);
            depth++;
            try
            {
                return VisitSerialized(value);
            }
            finally
            {
                depth--;
            }
        }

        JsValue VisitSerialized(Value value)
        {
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
                Value.Buffer b => Js.Intrinsics.ArrayBufferCtor.FromBytes(realm, b.Bytes),
                Value.TypedArray a when ArrayKinds.TryGetValue(a.Type, out var kind) => new JsTypedArray(Prototype(kind.Constructor), kind.Kind,
                    (JsArrayBuffer)Visit(a.Backing).AsObject, a.ByteOffset, a.Length),
                Value.DataView d => new JsDataView(realm.DataViewPrototype, (JsArrayBuffer)Visit(d.Backing).AsObject, d.ByteOffset, d.ByteLength, false),
                Value.Blob b => IdlInterfaces.Wrap(realm, new Net.WebBlob(b.Bytes.ToArray(), b.Type)).AsObject,
                Value.File f => IdlInterfaces.Wrap(realm, new Net.WebFile(f.Bytes.ToArray(), f.Type, f.Name, f.LastModified)).AsObject,
                Value.ImageData d => CanvasBindings.RestoreImageData(realm, d, (JsTypedArray)Visit(d.Data).AsObject),
                Value.ImageBitmap b => CanvasBindings.RestoreBitmap(realm, b),
                Value.TransferredCanvas c => CanvasBindings.RestoreOffscreenCanvas(realm, c),
                Value.Point or Value.Rect or Value.Quad or Value.Matrix => Geometry(value),
                Value.TransferredPort p => ports[p.Index],
                // Media Source Extensions §4.1: a handle reaches only a window or a dedicated worker of its agent cluster.
                Value.TransferredMediaSourceHandle h => !realm.GlobalObject.Get("MediaSourceHandle").IsObject
                    ? throw DomExceptionBinding.Throw(realm, "DataCloneError", "MediaSourceHandle is not exposed here.")
                    : h.AgentCluster != AgentClusters.Of(realm)
                        ? throw DomExceptionBinding.Throw(realm, "DataCloneError", "A MediaSourceHandle cannot leave its agent cluster.")
                        : IdlInterfaces.Wrap(realm, h.Handle).AsObject,
                // HTML StructuredDeserialize: an interface the target realm does not expose cannot be deserialized.
                Value.CryptoKey k => IdlInterfaces.IsSecureContext(realm)
                    ? IdlInterfaces.Wrap(realm, k.Key.Copy()).AsObject
                    : throw DomExceptionBinding.Throw(realm, "DataCloneError", "CryptoKey is not exposed in a non-secure context."),
                Value.DomException e => DomExceptionBinding.Deserialize(realm, e.Name, e.Message, e.Quota, e.Requested),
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

        JsObject Geometry(Value value)
        {
            GeometryBindings.Install(realm);
            object implementation = value switch
            {
                Value.Point p => p.Mutable ? new DomPoint(p.X, p.Y, p.Z, p.W) : new DomPointReadOnly(p.X, p.Y, p.Z, p.W),
                Value.Rect r => r.Mutable ? new DomRect(r.X, r.Y, r.Width, r.Height) : new DomRectReadOnly(r.X, r.Y, r.Width, r.Height),
                Value.Quad q => DomQuad.FromPoints(QuadPoint(q.P1), QuadPoint(q.P2), QuadPoint(q.P3), QuadPoint(q.P4)),
                Value.Matrix m when AbstractMatrix.TryFromSequence(m.Elements.ToArray(), out var matrix) =>
                    m.Mutable ? new DomMatrix(matrix) : new DomMatrixReadOnly(matrix),
                _ => throw new InvalidOperationException(),
            };
            return IdlInterfaces.Wrap(realm, implementation).AsObject;
        }

        DomPoint QuadPoint(Value.Point point) =>
            IdlInterfaces.Unwrap<DomPoint>(Visit(point)) ?? throw new InvalidOperationException("A quad point is a DOMPoint.");
    }
}
