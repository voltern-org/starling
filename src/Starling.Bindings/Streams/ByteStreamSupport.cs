// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings.Streams;

/// <summary>The ECMAScript buffer operations that readable byte streams use.</summary>
internal static class ByteStreamSupport
{
    private static readonly ConditionalWeakTable<JsRealm, JsObject[]> TypedArrayPrototypes = [];

    public static void Enqueue(TransformStreamDefaultController controller, byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return;
        }

        var buffer = ArrayBufferCtor.FromOwnedBytes(controller.Realm, bytes);
        controller.Enqueue(JsValue.Object(CreateUint8Array(controller.Realm, buffer, 0, bytes.Length)));
    }

    /// <summary>Records the intrinsic typed array prototypes before page script
    /// can replace the global constructors.</summary>
    public static void CaptureIntrinsics(JsRealm realm)
    {
        var kinds = Enum.GetValues<JsTypedArrayKind>();
        var prototypes = new JsObject[kinds.Length];
        foreach (var kind in kinds)
        {
            var name = kind + "Array";
            if (realm.GlobalObject.GetOwnPropertyDescriptor(name)?.Value is { IsObject: true } constructor
                && constructor.AsObject.GetOwnPropertyDescriptor("prototype")?.Value is { IsObject: true } prototype)
            {
                prototypes[(int)kind] = prototype.AsObject;
            }
        }

        TypedArrayPrototypes.AddOrUpdate(realm, prototypes);
    }

    /// <summary>The buffer, byte offset and byte length of an ArrayBufferView.</summary>
    public static (JsArrayBuffer Buffer, int ByteOffset, int ByteLength) ViewParts(JsObject view) => view switch
    {
        JsTypedArray typed => (typed.Buffer, typed.ByteOffset, typed.IsOutOfBounds ? 0 : typed.ByteLength),
        JsDataView data => (data.Buffer, data.ByteOffset, data.IsOutOfBounds ? 0 : data.ViewByteLength),
        _ => throw new ArgumentException("Not an ArrayBufferView.", nameof(view)),
    };

    /// <summary>Web IDL conversion to a non-shared <c>ArrayBufferView</c>.</summary>
    public static JsObject ToArrayBufferView(JsRealm realm, JsValue value)
    {
        if (value.IsObject && value.AsObject is JsTypedArray or JsDataView)
        {
            var (buffer, _, _) = ViewParts(value.AsObject);
            if (buffer.IsShared)
            {
                throw StreamSupport.TypeError(realm, "The view must not be backed by a SharedArrayBuffer.");
            }

            if (buffer.IsResizable)
            {
                throw StreamSupport.TypeError(realm, "The view must not be backed by a resizable buffer.");
            }

            return value.AsObject;
        }

        throw StreamSupport.TypeError(realm, "The provided value is not of type 'ArrayBufferView'.");
    }

    /// <summary>The element size of a view: 1 for a DataView.</summary>
    public static int ElementSize(JsObject view) => view is JsTypedArray typed ? typed.BytesPerElement : 1;

    /// <summary>The typed array kind of a view, or null for a DataView.</summary>
    public static JsTypedArrayKind? ViewKind(JsObject view) => view is JsTypedArray typed ? typed.Kind : null;

    /// <summary>TransferArrayBuffer: a new ArrayBuffer with the same bytes, after
    /// detaching <paramref name="buffer"/>. Throws a TypeError for a buffer that
    /// cannot be detached.</summary>
    public static JsArrayBuffer TransferArrayBuffer(JsRealm realm, JsArrayBuffer buffer) =>
        ArrayBufferCtor.TransferToFixedLength(realm, buffer);

    /// <summary>CopyDataBlockBytes.</summary>
    public static void CopyDataBlockBytes(JsArrayBuffer destination, int destinationOffset, JsArrayBuffer source, int sourceOffset, int count) =>
        source.GetSpan(sourceOffset, count).CopyTo(destination.GetSpan(destinationOffset, count));

    /// <summary>A new ArrayBuffer holding a copy of a byte range, as
    /// <c>ArrayBuffer.prototype.slice</c> does.</summary>
    public static JsArrayBuffer CloneArrayBuffer(JsRealm realm, JsArrayBuffer buffer, int byteOffset, int byteLength)
    {
        if (buffer.IsDetached)
        {
            throw StreamSupport.TypeError(realm, "The buffer is detached.");
        }

        return ArrayBufferCtor.FromBytes(realm, buffer.GetSpan(byteOffset, byteLength));
    }

    /// <summary>Constructs a view of the given kind (a DataView for null) over
    /// <paramref name="buffer"/>. <paramref name="length"/> counts elements.</summary>
    public static JsObject CreateView(JsRealm realm, JsTypedArrayKind? kind, JsArrayBuffer buffer, int byteOffset, int length)
    {
        if (kind is not { } typedKind)
        {
            return new JsDataView(realm.DataViewPrototype, buffer, byteOffset, length, lengthTracking: false);
        }

        var prototype = TypedArrayPrototypes.TryGetValue(realm, out var prototypes) && prototypes[(int)typedKind] is { } captured
            ? captured
            : realm.TypedArrayPrototype;
        return new JsTypedArray(prototype, typedKind, buffer, byteOffset, length, lengthTracking: false, realm);
    }

    public static JsObject CreateUint8Array(JsRealm realm, JsArrayBuffer buffer, int byteOffset, int length) =>
        CreateView(realm, JsTypedArrayKind.Uint8, buffer, byteOffset, length);

    /// <summary>CloneAsUint8Array.</summary>
    public static JsObject CloneAsUint8Array(JsRealm realm, JsObject view)
    {
        var (buffer, byteOffset, byteLength) = ViewParts(view);
        var copy = CloneArrayBuffer(realm, buffer, byteOffset, byteLength);
        return CreateUint8Array(realm, copy, 0, byteLength);
    }
}
