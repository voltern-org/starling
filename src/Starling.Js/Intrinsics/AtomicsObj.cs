// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Numerics;
using System.Diagnostics;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>ECMA-262 §25.4 The Atomics Object.</summary>
public static class AtomicsObj
{
    /// <summary>The critical section of the memory model: atomic operations and
    /// the waiter lists of every Shared Data Block, which agents on other threads
    /// may use at the same time.</summary>
    private static readonly object Gate = new();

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
        lock (Gate)
        {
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
    }

    private static JsValue CompareExchange(JsRealm realm, JsValue[] args)
    {
        var ta = ValidateIntegerTypedArray(realm, Arg(args, 0), waitable: false, forWrite: true);
        var byteIndex = ValidateAtomicAccess(realm, ta, Arg(args, 1));
        var expected = Truncate(ta, ToBits(CoerceValue(realm, ta, Arg(args, 2))));
        var replacement = Truncate(ta, ToBits(CoerceValue(realm, ta, Arg(args, 3))));
        RevalidateAtomicAccess(realm, ta, byteIndex);
        lock (Gate)
        {
            var old = ReadBits(ta, byteIndex);
            if (old == expected)
            {
                WriteBits(ta, byteIndex, replacement);
            }

            return FromBits(ta, old);
        }
    }

    private static JsValue Load(JsRealm realm, JsValue[] args)
    {
        var ta = ValidateIntegerTypedArray(realm, Arg(args, 0), waitable: false, forWrite: false);
        var byteIndex = ValidateAtomicAccess(realm, ta, Arg(args, 1));
        RevalidateAtomicAccess(realm, ta, byteIndex);
        lock (Gate)
        {
            return FromBits(ta, ReadBits(ta, byteIndex));
        }
    }

    /// <summary>Returns the coerced value, not the stored bits.</summary>
    private static JsValue Store(JsRealm realm, JsValue[] args)
    {
        var ta = ValidateIntegerTypedArray(realm, Arg(args, 0), waitable: false, forWrite: true);
        var byteIndex = ValidateAtomicAccess(realm, ta, Arg(args, 1));
        var v = CoerceValue(realm, ta, Arg(args, 2));
        RevalidateAtomicAccess(realm, ta, byteIndex);
        lock (Gate)
        {
            WriteBits(ta, byteIndex, Truncate(ta, ToBits(v)));
        }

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

    private static JsValue Wait(JsRealm realm, JsValue[] args)
    {
        var request = ValidateWait(realm, args, "wait");
        var agent = realm.OwnerRuntime;
        if (agent is not { CanBlock: true })
        {
            throw new JsThrow(realm.NewTypeError("Atomics.wait cannot suspend this agent"));
        }

        var block = request.TypedArray.Buffer.SharedBlock!;
        var started = Stopwatch.GetTimestamp();
        lock (Gate)
        {
            if (ReadBits(request.TypedArray, request.ByteIndex) != request.Value)
            {
                return JsValue.String("not-equal");
            }

            var waiter = new AtomicsWaiter { Agent = agent, Promise = null };
            AddWaiter(block, request.ByteIndex, waiter);
            while (!waiter.Notified)
            {
                var remainingMs = request.TimeoutMs - Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (remainingMs <= 0)
                {
                    RemoveWaiter(block, request.ByteIndex, waiter);
                    return JsValue.String("timed-out");
                }

                if (agent.AbortToken.IsCancellationRequested)
                {
                    RemoveWaiter(block, request.ByteIndex, waiter);
                    agent.AbortToken.ThrowIfCancellationRequested();
                }

                // Wake at least every 100 ms so a host abort ends the wait.
                Monitor.Wait(Gate, (int)Math.Clamp(Math.Ceiling(remainingMs), 1, 100));
            }

            return JsValue.String("ok");
        }
    }

    private static JsValue WaitAsync(JsRealm realm, JsValue[] args)
    {
        var request = ValidateWait(realm, args, "waitAsync");
        var block = request.TypedArray.Buffer.SharedBlock!;
        var agent = realm.OwnerRuntime!;
        AtomicsWaiter waiter;
        lock (Gate)
        {
            if (ReadBits(request.TypedArray, request.ByteIndex) != request.Value)
            {
                return AsyncResult(realm, false, JsValue.String("not-equal"));
            }

            if (request.TimeoutMs == 0)
            {
                return AsyncResult(realm, false, JsValue.String("timed-out"));
            }

            waiter = new AtomicsWaiter { Agent = agent, Promise = new JsPromise(realm.PromisePrototype) };
            AddWaiter(block, request.ByteIndex, waiter);
        }

        if (double.IsFinite(request.TimeoutMs))
        {
            ScheduleTimeout(realm, block, request.ByteIndex, waiter, request.TimeoutMs);
        }

        return AsyncResult(realm, true, JsValue.Object(waiter.Promise!));
    }

    private static void ScheduleTimeout(JsRealm realm, SharedDataBlock block, int byteIndex, AtomicsWaiter waiter, double remainingMs)
    {
        // A host timer fits in an Int32, but the requested wait can span many timers.
        var delay = (int)Math.Ceiling(Math.Min(remainingMs, int.MaxValue));

        void Elapsed()
        {
            if (remainingMs > delay)
            {
                ScheduleTimeout(realm, block, byteIndex, waiter, remainingMs - delay);
            }
            else
            {
                TimeOut(realm, block, byteIndex, waiter);
            }
        }

        if (waiter.Agent.ScheduleTimeoutJob is { } schedule)
        {
            waiter.CancelTimeout = schedule(Elapsed, delay);
        }
        else if (waiter.Agent.EnqueueTimeoutJob is { } enqueue)
        {
            waiter.CancelTimeout = EnqueueDetachable(enqueue, Elapsed, TimeSpan.FromMilliseconds(delay));
        }
    }

    // Hosts without cancellation can retain the callback until the deadline, but not the waiter.
    private static Action EnqueueDetachable(Action<Action, TimeSpan> enqueue, Action job, TimeSpan delay)
    {
        Action? pending = job;
        enqueue(() => pending?.Invoke(), delay);
        return () => pending = null;
    }

    private static void TimeOut(JsRealm realm, SharedDataBlock block, int byteIndex, AtomicsWaiter waiter)
    {
        lock (Gate)
        {
            if (waiter.Notified)
            {
                return;
            }

            waiter.Notified = true;
            RemoveWaiter(block, byteIndex, waiter);
        }

        PromiseCtor.Resolve(realm, waiter.Promise!, JsValue.String("timed-out"));
    }

    private static void AddWaiter(SharedDataBlock block, int byteIndex, AtomicsWaiter waiter)
    {
        if (!block.Waiters.TryGetValue(byteIndex, out var list))
        {
            list = [];
            block.Waiters.Add(byteIndex, list);
        }

        list.Add(waiter);
    }

    private static void RemoveWaiter(SharedDataBlock block, int byteIndex, AtomicsWaiter waiter)
    {
        var list = block.Waiters[byteIndex];
        list.Remove(waiter);
        if (list.Count == 0)
        {
            block.Waiters.Remove(byteIndex);
        }
    }

    private static JsValue AsyncResult(JsRealm realm, bool isAsync, JsValue value)
    {
        var result = realm.NewOrdinaryObject();
        result.DefineOwnProperty("async", PropertyDescriptor.Data(JsValue.Boolean(isAsync), true, true, true));
        result.DefineOwnProperty("value", PropertyDescriptor.Data(value, true, true, true));
        return JsValue.Object(result);
    }

    /// <summary>A waiter of this agent has its promise resolved at once; a waiter
    /// of another agent gets a job in that agent's queue.</summary>
    private static JsValue Notify(JsRealm realm, JsValue[] args)
    {
        var ta = ValidateIntegerTypedArray(realm, Arg(args, 0), waitable: true, forWrite: false);
        var byteIndex = ValidateAtomicAccess(realm, ta, Arg(args, 1));
        var countArg = Arg(args, 2);
        var count = countArg.IsUndefined
            ? double.PositiveInfinity
            : Math.Max(AbstractOperations.ToIntegerOrInfinity(realm, countArg), 0);
        if (ta.Buffer.SharedBlock is not { } block)
        {
            return JsValue.Number(0);
        }

        var woken = new List<AtomicsWaiter>();
        lock (Gate)
        {
            if (block.Waiters.TryGetValue(byteIndex, out var list))
            {
                while (list.Count > 0 && woken.Count < count)
                {
                    var waiter = list[0];
                    list.RemoveAt(0);
                    waiter.Notified = true;
                    woken.Add(waiter);
                }

                if (list.Count == 0)
                {
                    block.Waiters.Remove(byteIndex);
                }
            }

            Monitor.PulseAll(Gate);
        }

        foreach (var waiter in woken)
        {
            if (waiter.Promise is null)
            {
                continue;
            }

            if (ReferenceEquals(waiter.Agent, realm.OwnerRuntime))
            {
                ResolveNotified(realm, waiter);
            }
            else
            {
                var waiterRealm = waiter.Agent.Realm;
                waiterRealm.Microtasks.Enqueue(() => ResolveNotified(waiterRealm, waiter));
            }
        }

        return JsValue.Number(woken.Count);
    }

    private static void ResolveNotified(JsRealm realm, AtomicsWaiter waiter)
    {
        waiter.CancelTimeout?.Invoke();
        PromiseCtor.Resolve(realm, waiter.Promise!, JsValue.String("ok"));
    }
}
