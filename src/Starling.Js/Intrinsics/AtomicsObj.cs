// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>ECMA-262 §25.4 The Atomics Object.</summary>
public static class AtomicsObj
{
    /// <summary>WaiterList records of each shared buffer, by byte index.
    /// Only <c>waitAsync</c> adds waiters, because the only agent cannot block.</summary>
    private static readonly ConditionalWeakTable<JsArrayBuffer, Dictionary<int, List<JsPromise>>> WaiterLists = new();

    private enum RmwOp
    {
        Unknown = 0,
        Add,
        And,
        Exchange,
        Or,
        Sub,
        Xor,
    }

    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        var atomics = new JsObject(realm.ObjectPrototype);

        Define(realm, atomics, "add", 3, (_, a) => ReadModifyWrite(realm, a, RmwOp.Add));
        Define(realm, atomics, "and", 3, (_, a) => ReadModifyWrite(realm, a, RmwOp.And));
        Define(realm, atomics, "compareExchange", 4, (_, a) => CompareExchange(realm, a));
        Define(realm, atomics, "exchange", 3, (_, a) => ReadModifyWrite(realm, a, RmwOp.Exchange));
        Define(realm, atomics, "isLockFree", 1, (_, a) => IsLockFree(realm, a));
        Define(realm, atomics, "load", 2, (_, a) => Load(realm, a));
        Define(realm, atomics, "or", 3, (_, a) => ReadModifyWrite(realm, a, RmwOp.Or));
        Define(realm, atomics, "store", 3, (_, a) => Store(realm, a));
        Define(realm, atomics, "sub", 3, (_, a) => ReadModifyWrite(realm, a, RmwOp.Sub));
        Define(realm, atomics, "wait", 4, (_, a) => Wait(realm, a));
        Define(realm, atomics, "waitAsync", 4, (_, a) => WaitAsync(realm, a));
        Define(realm, atomics, "notify", 3, (_, a) => Notify(realm, a));
        Define(realm, atomics, "xor", 3, (_, a) => ReadModifyWrite(realm, a, RmwOp.Xor));
        Define(realm, atomics, "pause", 0, (_, a) => Pause(realm, a));
        atomics.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("Atomics"), writable: false, enumerable: false, configurable: true));

        realm.GlobalObject.DefineOwnProperty("Atomics", PropertyDescriptor.Data(JsValue.Object(atomics), true, false, true));
    }

    private static void Define(JsRealm realm, JsObject target, string name, int length, Func<JsValue, JsValue[], JsValue> body)
        => IntrinsicHelpers.DefineMethod(realm, target, name, length, body);

    private static JsValue Arg(JsValue[] args, int i) => i < args.Length ? args[i] : JsValue.Undefined;

    private static JsTypedArray ValidateIntegerTypedArray(JsRealm realm, JsValue value, bool waitable, bool forWrite)
    {
        if (!value.IsObject || value.AsObject is not JsTypedArray ta)
        {
            throw new JsThrow(realm.NewTypeError("Atomics operation requires an integer typed array"));
        }

        if (ta.IsOutOfBounds)
        {
            throw new JsThrow(realm.NewTypeError("Atomics operation on a detached or out-of-bounds typed array"));
        }

        if (forWrite && ta.Buffer.IsImmutable)
        {
            throw new JsThrow(realm.NewTypeError("Atomics cannot write to an immutable ArrayBuffer"));
        }

        var ok = waitable
            ? ta.Kind is JsTypedArrayKind.Int32 or JsTypedArrayKind.BigInt64
            : ta.Kind is JsTypedArrayKind.Int8 or JsTypedArrayKind.Uint8 or JsTypedArrayKind.Int16
                or JsTypedArrayKind.Uint16 or JsTypedArrayKind.Int32 or JsTypedArrayKind.Uint32
                or JsTypedArrayKind.BigInt64 or JsTypedArrayKind.BigUint64;
        if (!ok)
        {
            throw new JsThrow(realm.NewTypeError(waitable
                ? "Atomics wait and notify require an Int32Array or BigInt64Array"
                : "Atomics operation requires an integer typed array"));
        }

        return ta;
    }

    /// <summary>ValidateAtomicAccess; returns the byte index in the buffer.</summary>
    private static int ValidateAtomicAccess(JsRealm realm, JsTypedArray ta, JsValue requestIndex)
    {
        var length = ta.Length;
        var accessIndex = AbstractOperations.ToIndex(realm, requestIndex);
        if (accessIndex >= length)
        {
            throw new JsThrow(realm.NewRangeError("Atomics access index is out of range"));
        }

        return ta.ByteOffset + ((int)accessIndex * ta.BytesPerElement);
    }

    /// <summary>RevalidateAtomicAccess: value coercion may have
    /// detached or shrunk the buffer.</summary>
    private static void RevalidateAtomicAccess(JsRealm realm, JsTypedArray ta, int byteIndex)
    {
        if (ta.IsOutOfBounds)
        {
            throw new JsThrow(realm.NewTypeError("Atomics operation on a detached or out-of-bounds typed array"));
        }

        if (byteIndex >= ta.ByteOffset + ta.ByteLength)
        {
            throw new JsThrow(realm.NewRangeError("Atomics access index is out of range"));
        }
    }

    /// <summary>Converts the value argument. For Number element types the result
    /// is ToIntegerOrInfinity; for BigInt element types it is ToBigInt.</summary>
    private static JsValue CoerceValue(JsRealm realm, JsTypedArray ta, JsValue value)
    {
        if (ta.IsBigIntKind)
        {
            return JsValue.BigInt(AbstractOperations.ToBigInt(realm, value));
        }

        return JsValue.Number(AbstractOperations.ToIntegerOrInfinity(realm, value));
    }

    /// <summary>The value modulo 2^64, as raw element bits before truncation.</summary>
    private static ulong ToBits(JsValue value)
    {
        if (value.IsBigInt)
        {
            return (ulong)(value.AsBigInt & ulong.MaxValue);
        }

        var d = value.AsNumber;
        if (!double.IsFinite(d))
        {
            return 0;
        }

        if (Math.Abs(d) < 9.2e18)
        {
            return unchecked((ulong)(long)d);
        }

        return (ulong)(new BigInteger(d) & ulong.MaxValue);
    }

    private static ulong ReadBits(JsTypedArray ta, int byteIndex)
    {
        var span = ta.Buffer.GetSpan()[byteIndex..];
        return ta.BytesPerElement switch
        {
            1 => span[0],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(span),
            4 => BinaryPrimitives.ReadUInt32LittleEndian(span),
            _ => BinaryPrimitives.ReadUInt64LittleEndian(span),
        };
    }

    private static void WriteBits(JsTypedArray ta, int byteIndex, ulong bits)
    {
        var span = ta.Buffer.GetSpan()[byteIndex..];
        switch (ta.BytesPerElement)
        {
            case 1:
                span[0] = unchecked((byte)bits);
                break;
            case 2:
                BinaryPrimitives.WriteUInt16LittleEndian(span, unchecked((ushort)bits));
                break;
            case 4:
                BinaryPrimitives.WriteUInt32LittleEndian(span, unchecked((uint)bits));
                break;
            default:
                BinaryPrimitives.WriteUInt64LittleEndian(span, bits);
                break;
        }
    }

    private static ulong Truncate(JsTypedArray ta, ulong bits) => ta.BytesPerElement switch
    {
        1 => bits & 0xFF,
        2 => bits & 0xFFFF,
        4 => bits & 0xFFFF_FFFF,
        _ => bits,
    };

    /// <summary>Raw element bits as the element type's JS value.</summary>
    private static JsValue FromBits(JsTypedArray ta, ulong bits) => ta.Kind switch
    {
        JsTypedArrayKind.Int8 => JsValue.Number(unchecked((sbyte)bits)),
        JsTypedArrayKind.Uint8 => JsValue.Number(unchecked((byte)bits)),
        JsTypedArrayKind.Int16 => JsValue.Number(unchecked((short)bits)),
        JsTypedArrayKind.Uint16 => JsValue.Number(unchecked((ushort)bits)),
        JsTypedArrayKind.Int32 => JsValue.Number(unchecked((int)bits)),
        JsTypedArrayKind.Uint32 => JsValue.Number(unchecked((uint)bits)),
        JsTypedArrayKind.BigInt64 => JsValue.BigInt(new BigInteger(unchecked((long)bits))),
        _ => JsValue.BigInt(new BigInteger(bits)),
    };

    private static JsValue ReadModifyWrite(JsRealm realm, JsValue[] args, RmwOp op)
    {
        var ta = ValidateIntegerTypedArray(realm, Arg(args, 0), waitable: false, forWrite: true);
        var byteIndex = ValidateAtomicAccess(realm, ta, Arg(args, 1));
        var v = ToBits(CoerceValue(realm, ta, Arg(args, 2)));
        RevalidateAtomicAccess(realm, ta, byteIndex);
        var old = ReadBits(ta, byteIndex);
        var next = op switch
        {
            RmwOp.Add => unchecked(old + v),
            RmwOp.And => old & v,
            RmwOp.Exchange => v,
            RmwOp.Or => old | v,
            RmwOp.Sub => unchecked(old - v),
            RmwOp.Xor => old ^ v,
            _ => throw new ArgumentOutOfRangeException(nameof(op)),
        };
        WriteBits(ta, byteIndex, Truncate(ta, next));
        return FromBits(ta, old);
    }

    private static JsValue CompareExchange(JsRealm realm, JsValue[] args)
    {
        var ta = ValidateIntegerTypedArray(realm, Arg(args, 0), waitable: false, forWrite: true);
        var byteIndex = ValidateAtomicAccess(realm, ta, Arg(args, 1));
        var expected = Truncate(ta, ToBits(CoerceValue(realm, ta, Arg(args, 2))));
        var replacement = Truncate(ta, ToBits(CoerceValue(realm, ta, Arg(args, 3))));
        RevalidateAtomicAccess(realm, ta, byteIndex);
        var old = ReadBits(ta, byteIndex);
        if (old == expected)
        {
            WriteBits(ta, byteIndex, replacement);
        }

        return FromBits(ta, old);
    }

    private static JsValue Load(JsRealm realm, JsValue[] args)
    {
        var ta = ValidateIntegerTypedArray(realm, Arg(args, 0), waitable: false, forWrite: false);
        var byteIndex = ValidateAtomicAccess(realm, ta, Arg(args, 1));
        RevalidateAtomicAccess(realm, ta, byteIndex);
        return FromBits(ta, ReadBits(ta, byteIndex));
    }

    /// <summary>Returns the coerced value, not the stored bits.</summary>
    private static JsValue Store(JsRealm realm, JsValue[] args)
    {
        var ta = ValidateIntegerTypedArray(realm, Arg(args, 0), waitable: false, forWrite: true);
        var byteIndex = ValidateAtomicAccess(realm, ta, Arg(args, 1));
        var v = CoerceValue(realm, ta, Arg(args, 2));
        RevalidateAtomicAccess(realm, ta, byteIndex);
        WriteBits(ta, byteIndex, Truncate(ta, ToBits(v)));

        return v;
    }

    private static JsValue IsLockFree(JsRealm realm, JsValue[] args)
    {
        var n = AbstractOperations.ToIntegerOrInfinity(realm, Arg(args, 0));
        return JsValue.Boolean(n is 1 or 2 or 4 or 8);
    }

    /// <summary>Validates the iteration hint; the spin itself is not observable.</summary>
    private static JsValue Pause(JsRealm realm, JsValue[] args)
    {
        var n = Arg(args, 0);
        if (!n.IsUndefined)
        {
            if (!n.IsNumber || !double.IsFinite(n.AsNumber) || Math.Truncate(n.AsNumber) != n.AsNumber)
            {
                throw new JsThrow(realm.NewTypeError("Atomics.pause argument must be an integral Number"));
            }
        }

        Thread.SpinWait(1);
        return JsValue.Undefined;
    }

    /// <summary>The validated arguments of <c>Atomics.wait</c> and <c>Atomics.waitAsync</c>.</summary>
    private readonly record struct WaitRequest(JsTypedArray TypedArray, int ByteIndex, ulong Value, double TimeoutMs);

    /// <summary>The DoWait steps before the mode check, shared by both modes.</summary>
    private static WaitRequest ValidateWait(JsRealm realm, JsValue[] args, string name)
    {
        var ta = ValidateIntegerTypedArray(realm, Arg(args, 0), waitable: true, forWrite: false);
        if (!ta.Buffer.IsShared)
        {
            throw new JsThrow(realm.NewTypeError("Atomics." + name + " requires a shared typed array"));
        }

        var byteIndex = ValidateAtomicAccess(realm, ta, Arg(args, 1));
        var value = ta.Kind == JsTypedArrayKind.BigInt64
            ? ToBits(JsValue.BigInt(AbstractOperations.ToBigInt(realm, Arg(args, 2))))
            : unchecked((uint)AbstractOperations.ToInt32(realm, Arg(args, 2)));
        var q = AbstractOperations.ToNumber(realm, Arg(args, 3));
        var timeout = double.IsNaN(q) || double.IsPositiveInfinity(q) ? double.PositiveInfinity
            : double.IsNegativeInfinity(q) ? 0
            : Math.Max(q, 0);
        return new WaitRequest(ta, byteIndex, value, timeout);
    }

    /// <summary>Atomics.wait. The engine runs one agent, which cannot
    /// suspend, so the AgentCanSuspend check in DoWait always throws.</summary>
    private static JsValue Wait(JsRealm realm, JsValue[] args)
    {
        _ = ValidateWait(realm, args, "wait");
        throw new JsThrow(realm.NewTypeError("Atomics.wait cannot suspend this agent"));
    }

    /// <summary>Atomics.waitAsync. A finite timeout never settles the
    /// promise, because the host has no timer to run the timeout job.</summary>
    private static JsValue WaitAsync(JsRealm realm, JsValue[] args)
    {
        var request = ValidateWait(realm, args, "waitAsync");
        if (ReadBits(request.TypedArray, request.ByteIndex) != request.Value)
        {
            return AsyncResult(realm, false, JsValue.String("not-equal"));
        }

        if (request.TimeoutMs == 0)
        {
            return AsyncResult(realm, false, JsValue.String("timed-out"));
        }

        var promise = new JsPromise(realm.PromisePrototype);
        var lists = WaiterLists.GetOrCreateValue(request.TypedArray.Buffer);
        if (!lists.TryGetValue(request.ByteIndex, out var list))
        {
            list = [];
            lists.Add(request.ByteIndex, list);
        }

        list.Add(promise);
        return AsyncResult(realm, true, JsValue.Object(promise));
    }

    private static JsValue AsyncResult(JsRealm realm, bool isAsync, JsValue value)
    {
        var result = realm.NewOrdinaryObject();
        result.DefineOwnProperty("async", PropertyDescriptor.Data(JsValue.Boolean(isAsync), true, true, true));
        result.DefineOwnProperty("value", PropertyDescriptor.Data(value, true, true, true));
        return JsValue.Object(result);
    }

    /// <summary>Atomics.notify. Every waiter belongs to this agent, so
    /// NotifyWaiter resolves its promise at once.</summary>
    private static JsValue Notify(JsRealm realm, JsValue[] args)
    {
        var ta = ValidateIntegerTypedArray(realm, Arg(args, 0), waitable: true, forWrite: false);
        var byteIndex = ValidateAtomicAccess(realm, ta, Arg(args, 1));
        var countArg = Arg(args, 2);
        var count = countArg.IsUndefined
            ? double.PositiveInfinity
            : Math.Max(AbstractOperations.ToIntegerOrInfinity(realm, countArg), 0);
        if (!ta.Buffer.IsShared
            || !WaiterLists.TryGetValue(ta.Buffer, out var lists)
            || !lists.TryGetValue(byteIndex, out var list))
        {
            return JsValue.Number(0);
        }

        var n = 0;
        while (list.Count > 0 && n < count)
        {
            var promise = list[0];
            list.RemoveAt(0);
            PromiseCtor.Resolve(realm, promise, JsValue.String("ok"));
            n++;
        }

        if (list.Count == 0)
        {
            lists.Remove(byteIndex);
        }

        return JsValue.Number(n);
    }
}
