using System.Globalization;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>ECMA-262 §25.1 ArrayBuffer Objects.</summary>
public static class ArrayBufferCtor
{
    public static JsArrayBuffer FromBytes(JsRealm realm, ReadOnlySpan<byte> bytes) => FromOwnedBytes(realm, bytes.ToArray());

    public static JsArrayBuffer FromBytes(JsRealm realm, ReadOnlySpan<byte> bytes, int maxByteLength)
    {
        if (maxByteLength == -1)
        {
            return FromBytes(realm, bytes);
        }
        ((JsGlobalObject)realm.GlobalObject).EnsureInstalled("ArrayBuffer");
        var buffer = new JsArrayBuffer(realm.ArrayBufferPrototype, bytes.Length, maxByteLength);
        bytes.CopyTo(buffer.GetSpan());
        return buffer;
    }

    /// <summary>Transfers exclusive ownership of <paramref name="bytes"/> to the new buffer.</summary>
    public static JsArrayBuffer FromOwnedBytes(JsRealm realm, byte[] bytes)
    {
        ((JsGlobalObject)realm.GlobalObject).EnsureInstalled("ArrayBuffer");
        return JsArrayBuffer.FromOwnedBytes(realm.ArrayBufferPrototype, bytes);
    }

    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        var proto = realm.ArrayBufferPrototype;

        JsNativeFunction? ctor = null;
        ctor = new JsNativeFunction(realm, "ArrayBuffer", 1, (newTarget, args) =>
        {
            // §25.1.4.1 step 1: requires `new`. OrdinaryCreateFromConstructor
            // picks the prototype from new.target for `class B extends ArrayBuffer {}`.
            if (!IntrinsicHelpers.IsConstructInvocation(newTarget))
            {
                throw new JsThrow(realm.NewTypeError("ArrayBuffer constructor requires 'new'"));
            }

            var length = AbstractOperations.ToIndex(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
            var maxByteLength = GetMaxByteLengthOption(realm, args.Length > 1 ? args[1] : JsValue.Undefined);
            if (maxByteLength >= 0 && length > maxByteLength)
            {
                throw new JsThrow(realm.NewRangeError("ArrayBuffer length exceeds maxByteLength"));
            }

            // §25.1.3.1 AllocateArrayBuffer: the prototype is read before the
            // data block is created, so an oversized length fails after it.
            var instProto = IntrinsicHelpers.NewTargetPrototype(realm, newTarget, proto, static r =>
            {
                ((JsGlobalObject)r.GlobalObject).EnsureInstalled("ArrayBuffer");
                return r.ArrayBufferPrototype;
            });
            return JsValue.Object(AllocateBuffer(realm, instProto, length, maxByteLength));
        }, isConstructor: true);
        ctor.SetPrototypeOf(realm.FunctionPrototype);
        DefineData(ctor, "prototype", JsValue.Object(proto), false, false, false);
        DefineData(ctor, "name", JsValue.String("ArrayBuffer"), false, false, true);
        DefineData(ctor, "length", JsValue.Number(1), false, false, true);
        ctor.DefineOwnProperty(SymbolCtor.Species,
            PropertyDescriptor.Accessor(
                new JsNativeFunction(realm, "get [Symbol.species]", 0, (thisV, _) => thisV, isConstructor: false), null));
        DefineData(proto, "constructor", JsValue.Object(ctor), true, false, true);
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("ArrayBuffer"), writable: false, enumerable: false, configurable: true));

        DefineMethod(realm, proto, "slice", (thisV, args) => Slice(realm, ctor, thisV, args), 2);
        DefineMethod(realm, proto, "sliceToImmutable", (thisV, args) => SliceToImmutable(realm, thisV, args), 2);
        DefineMethod(realm, proto, "resize", (thisV, args) => Resize(realm, thisV, args), 1);
        DefineMethod(realm, proto, "transfer", (thisV, args) => Transfer(realm, thisV, args, TransferMode.PreserveResizability), 0);
        DefineMethod(realm, proto, "transferToFixedLength", (thisV, args) => Transfer(realm, thisV, args, TransferMode.FixedLength), 0);
        DefineMethod(realm, proto, "transferToImmutable", (thisV, args) => Transfer(realm, thisV, args, TransferMode.Immutable), 0);
        DefineMethod(realm, ctor, "isView", (_, args) => JsValue.Boolean(args.Length > 0 && IsView(args[0])), 1);
        if (!proto.HasOwn("byteLength"))
        {
            InstallByteLength(realm);
        }

        DefineGetter(realm, proto, "resizable", thisV => JsValue.Boolean(ThisBuffer(realm, thisV, "resizable").IsResizable));
        DefineGetter(realm, proto, "detached", thisV => JsValue.Boolean(ThisBuffer(realm, thisV, "detached").IsDetached));
        DefineGetter(realm, proto, "immutable", thisV => JsValue.Boolean(ThisBuffer(realm, thisV, "immutable").IsImmutable));
        DefineGetter(realm, proto, "maxByteLength", thisV =>
        {
            var buffer = ThisBuffer(realm, thisV, "maxByteLength");
            if (buffer.IsDetached)
            {
                return JsValue.Number(0);
            }

            return JsValue.Number(buffer.IsResizable ? buffer.MaxByteLength : buffer.ByteLength);
        });

        realm.GlobalObject.DefineOwnProperty("ArrayBuffer", PropertyDescriptor.Data(JsValue.Object(ctor), true, false, true));
    }

    /// <summary>§25.1.3.1 AllocateArrayBuffer after the prototype is known.
    /// <paramref name="maxByteLength"/> is -1 for a fixed-length buffer. A data
    /// block that cannot be allocated is a RangeError (§6.2.9.1).</summary>
    internal static JsArrayBuffer AllocateBuffer(JsRealm realm, JsObject proto, long byteLength, long maxByteLength)
    {
        if (byteLength > Array.MaxLength || maxByteLength > int.MaxValue)
        {
            throw new JsThrow(realm.NewRangeError("Array buffer allocation failed"));
        }

        try
        {
            return maxByteLength >= 0
                ? new JsArrayBuffer(proto, (int)byteLength, (int)maxByteLength)
                : new JsArrayBuffer(proto, (int)byteLength);
        }
        catch (OutOfMemoryException)
        {
            throw new JsThrow(realm.NewRangeError("Array buffer allocation failed"));
        }
    }

    /// <summary>§25.1.6.2 get ArrayBuffer.prototype.byteLength.</summary>
    internal static void InstallByteLength(JsRealm realm)
        => DefineGetter(realm, realm.ArrayBufferPrototype, "byteLength", thisV =>
        {
            var buffer = ThisBuffer(realm, thisV, "byteLength");
            return JsValue.Number(buffer.IsDetached ? 0 : buffer.ByteLength);
        });

    private static JsArrayBuffer ThisBuffer(JsRealm realm, JsValue thisV, string what)
        => thisV.IsObject && thisV.AsObject is JsArrayBuffer { IsShared: false } b
            ? b
            : throw new JsThrow(realm.NewTypeError("ArrayBuffer." + what + " called on incompatible receiver"));

    private static void DefineGetter(JsRealm realm, JsObject proto, string name, Func<JsValue, JsValue> getter)
    {
        var fn = new JsNativeFunction(realm, "get " + name, 0, (thisV, _) => getter(thisV), isConstructor: false);
        proto.DefineOwnProperty(name, PropertyDescriptor.Accessor(fn, setter: null, enumerable: false, configurable: true));
    }

    /// <summary>§25.1.3.7 GetArrayBufferMaxByteLengthOption; -1 = fixed length.</summary>
    private static long GetMaxByteLengthOption(JsRealm realm, JsValue options)
    {
        if (!options.IsObject)
        {
            return -1;
        }

        var maxV = AbstractOperations.Get(realm.ActiveVm, options.AsObject, "maxByteLength");
        if (maxV.IsUndefined)
        {
            return -1;
        }

        return AbstractOperations.ToIndex(realm, maxV);
    }

    private static JsValue Resize(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var buffer = ThisBuffer(realm, thisV, "prototype.resize");
        if (!buffer.IsResizable)
        {
            throw new JsThrow(realm.NewTypeError("ArrayBuffer.prototype.resize requires a resizable buffer"));
        }

        var newByteLength = AbstractOperations.ToIndex(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
        if (buffer.IsDetached)
        {
            throw new JsThrow(realm.NewTypeError("ArrayBuffer is detached"));
        }

        if (newByteLength > buffer.MaxByteLength)
        {
            throw new JsThrow(realm.NewRangeError("ArrayBuffer.prototype.resize beyond maxByteLength"));
        }

        if (newByteLength > Array.MaxLength)
        {
            throw new JsThrow(realm.NewRangeError("Array buffer allocation failed"));
        }

        try
        {
            buffer.Resize((int)newByteLength);
        }
        catch (OutOfMemoryException)
        {
            throw new JsThrow(realm.NewRangeError("Array buffer allocation failed"));
        }
        return JsValue.Undefined;
    }

    private enum TransferMode
    {
        Unset = 0,
        PreserveResizability,
        FixedLength,
        Immutable,
    }

    /// <summary>§25.1.3.3 ArrayBufferCopyAndDetach — backs <c>transfer</c>,
    /// <c>transferToFixedLength</c> and <c>transferToImmutable</c>.</summary>
    private static JsValue Transfer(JsRealm realm, JsValue thisV, JsValue[] args, TransferMode mode)
    {
        var name = mode switch
        {
            TransferMode.PreserveResizability => "prototype.transfer",
            TransferMode.FixedLength => "prototype.transferToFixedLength",
            TransferMode.Immutable => "prototype.transferToImmutable",
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };
        var buffer = ThisBuffer(realm, thisV, name);
        var lengthArg = args.Length > 0 ? args[0] : JsValue.Undefined;
        var newByteLength = lengthArg.IsUndefined ? buffer.ByteLength : AbstractOperations.ToIndex(realm, lengthArg);
        if (buffer.IsDetached)
        {
            throw new JsThrow(realm.NewTypeError("ArrayBuffer is detached"));
        }

        // Immutable ArrayBuffer proposal: the length is read before mutability is checked.
        if (buffer.IsImmutable)
        {
            throw new JsThrow(realm.NewTypeError("Cannot transfer an immutable ArrayBuffer"));
        }

        var preserveResizable = mode == TransferMode.PreserveResizability && buffer.IsResizable;
        if (preserveResizable && newByteLength > buffer.MaxByteLength)
        {
            throw new JsThrow(realm.NewRangeError("ArrayBuffer.prototype.transfer beyond maxByteLength"));
        }

        var result = CopyAndDetach(realm, buffer, newByteLength, preserveResizable ? buffer.MaxByteLength : -1);
        if (mode == TransferMode.Immutable)
        {
            result.MarkImmutable();
        }

        return JsValue.Object(result);
    }

    /// <summary>Transfers a byte stream buffer at its current length.</summary>
    public static JsArrayBuffer TransferToFixedLength(JsRealm realm, JsArrayBuffer buffer)
    {
        if (buffer.IsDetached || buffer.IsShared || buffer.IsImmutable)
        {
            throw new JsThrow(realm.NewTypeError("The buffer cannot be transferred."));
        }

        return CopyAndDetach(realm, buffer, buffer.ByteLength, -1);
    }

    private static JsArrayBuffer CopyAndDetach(JsRealm realm, JsArrayBuffer buffer, long byteLength, int maxByteLength)
    {
        if (byteLength == buffer.ByteLength && buffer.MoveOwnedStorage(realm.ArrayBufferPrototype, maxByteLength) is { } moved)
        {
            return moved;
        }

        var result = AllocateBuffer(realm, realm.ArrayBufferPrototype, byteLength, maxByteLength);
        var src = buffer.GetSpan();
        src[..Math.Min(src.Length, result.ByteLength)].CopyTo(result.GetSpan());
        buffer.Detach();
        return result;
    }

    /// <summary>§25.1.6.7 ArrayBuffer.prototype.slice.</summary>
    private static JsValue Slice(JsRealm realm, JsObject arrayBufferCtor, JsValue thisV, JsValue[] args)
    {
        var buffer = ThisBuffer(realm, thisV, "prototype.slice");
        if (buffer.IsDetached)
        {
            throw new JsThrow(realm.NewTypeError("ArrayBuffer is detached"));
        }

        var (first, final) = ResolveBounds(realm, buffer.ByteLength, args);
        var newLen = Math.Max(final - first, 0);
        var ctor = AbstractOperations.SpeciesConstructor(realm, buffer, arrayBufferCtor);
        var created = AbstractOperations.ConstructInRealm(realm, ctor, new[] { JsValue.Number(newLen) }, newTarget: null);
        if (!created.IsObject || created.AsObject is not JsArrayBuffer { IsShared: false } result)
        {
            throw new JsThrow(realm.NewTypeError("ArrayBuffer species constructor did not return an ArrayBuffer"));
        }

        if (result.IsDetached)
        {
            throw new JsThrow(realm.NewTypeError("ArrayBuffer species constructor returned a detached buffer"));
        }

        if (result.IsImmutable)
        {
            throw new JsThrow(realm.NewTypeError("ArrayBuffer species constructor returned an immutable buffer"));
        }

        if (ReferenceEquals(result, buffer))
        {
            throw new JsThrow(realm.NewTypeError("ArrayBuffer species constructor returned the same buffer"));
        }

        if (result.ByteLength < newLen)
        {
            throw new JsThrow(realm.NewTypeError("ArrayBuffer species constructor returned a buffer that is too small"));
        }

        if (buffer.IsDetached)
        {
            throw new JsThrow(realm.NewTypeError("ArrayBuffer is detached"));
        }

        var currentLen = buffer.ByteLength;
        if (first < currentLen)
        {
            var count = Math.Min(newLen, currentLen - first);
            buffer.GetSpan(first, count).CopyTo(result.GetSpan(0, count));
        }

        return JsValue.Object(result);
    }

    /// <summary>Immutable ArrayBuffer proposal: ArrayBuffer.prototype.sliceToImmutable.</summary>
    private static JsValue SliceToImmutable(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var buffer = ThisBuffer(realm, thisV, "prototype.sliceToImmutable");
        if (buffer.IsDetached)
        {
            throw new JsThrow(realm.NewTypeError("ArrayBuffer is detached"));
        }

        var (first, final) = ResolveBounds(realm, buffer.ByteLength, args);
        var newLen = Math.Max(final - first, 0);
        if (buffer.IsDetached)
        {
            throw new JsThrow(realm.NewTypeError("ArrayBuffer is detached"));
        }

        if (buffer.ByteLength < final)
        {
            throw new JsThrow(realm.NewRangeError("ArrayBuffer shrank below the slice end"));
        }

        var result = AllocateBuffer(realm, realm.ArrayBufferPrototype, newLen, -1);
        if (newLen > 0)
        {
            buffer.GetSpan(first, newLen).CopyTo(result.GetSpan());
        }

        result.MarkImmutable();
        return JsValue.Object(result);
    }

    /// <summary>ResolveBounds: relative start and end clamped to [0, len].</summary>
    private static (int First, int Final) ResolveBounds(JsRealm realm, int len, JsValue[] args)
    {
        var relativeStart = AbstractOperations.ToIntegerOrInfinity(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
        var first = relativeStart < 0 ? Math.Max(len + relativeStart, 0) : Math.Min(relativeStart, len);
        var relativeEnd = args.Length > 1 && !args[1].IsUndefined ? AbstractOperations.ToIntegerOrInfinity(realm, args[1]) : len;
        var final = relativeEnd < 0 ? Math.Max(len + relativeEnd, 0) : Math.Min(relativeEnd, len);
        return ((int)first, (int)final);
    }

    private static bool IsView(JsValue value)
        => value.IsObject && value.AsObject is JsTypedArray or JsDataView;

    internal static string IndexKey(int i) => i.ToString(CultureInfo.InvariantCulture);

    internal static void DefineMethod(JsRealm realm, JsObject target, string name, Func<JsValue, JsValue[], JsValue> body, int length)
        => IntrinsicHelpers.DefineMethod(realm, target, name, length, body);

    internal static void DefineData(JsObject target, string name, JsValue value, bool writable, bool enumerable, bool configurable)
        => target.DefineOwnProperty(name, PropertyDescriptor.Data(value, writable, enumerable, configurable));
}
