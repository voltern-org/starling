// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>ECMA-262 §25.2 SharedArrayBuffer Objects, including growable buffers.
/// A shared buffer is a <see cref="JsArrayBuffer"/> with <see cref="JsArrayBuffer.IsShared"/>
/// set, so typed arrays and DataView view it through the same code paths.</summary>
public static class SharedArrayBufferCtor
{
    private sealed class RealmIntrinsics
    {
        public required JsObject Prototype { get; init; }
        public required JsNativeFunction Constructor { get; init; }
    }

    private static readonly ConditionalWeakTable<JsRealm, RealmIntrinsics> ByRealm = new();

    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        realm.GlobalObject.DefineOwnProperty("SharedArrayBuffer",
            PropertyDescriptor.Data(JsValue.Object(Of(realm).Constructor), true, false, true));
    }

    /// <summary>The realm's %SharedArrayBuffer% and its prototype. A realm whose
    /// global was deleted still has them, for GetPrototypeFromConstructor.</summary>
    private static RealmIntrinsics Of(JsRealm realm) => ByRealm.GetValue(realm, Create);

    private static RealmIntrinsics Create(JsRealm realm)
    {
        var proto = new JsObject(realm.ObjectPrototype);
        var ctor = new JsNativeFunction(realm, "SharedArrayBuffer", 1, (newTarget, args) =>
        {
            if (!IntrinsicHelpers.IsConstructInvocation(newTarget))
            {
                throw new JsThrow(realm.NewTypeError("SharedArrayBuffer constructor requires 'new'"));
            }

            var byteLength = AbstractOperations.ToIndex(realm, Arg(args, 0));
            var maxByteLength = GetMaxByteLengthOption(realm, Arg(args, 1));
            return JsValue.Object(Allocate(realm, newTarget, byteLength, maxByteLength));
        }, isConstructor: true);

        ctor.DefineOwnProperty("prototype", PropertyDescriptor.Data(JsValue.Object(proto), false, false, false));
        ctor.DefineOwnProperty(SymbolCtor.Species,
            PropertyDescriptor.Accessor(
                new JsNativeFunction(realm, "get [Symbol.species]", 0, (thisV, _) => thisV, isConstructor: false), null));

        proto.DefineOwnProperty("constructor", PropertyDescriptor.BuiltinMethod(JsValue.Object(ctor)));
        DefineGetter(realm, proto, "byteLength", thisV => JsValue.Number(ThisShared(realm, thisV, "byteLength").ByteLength));
        DefineGetter(realm, proto, "growable", thisV => JsValue.Boolean(ThisShared(realm, thisV, "growable").IsResizable));
        DefineGetter(realm, proto, "maxByteLength", thisV =>
        {
            var buffer = ThisShared(realm, thisV, "maxByteLength");
            return JsValue.Number(buffer.IsResizable ? buffer.MaxByteLength : buffer.ByteLength);
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "grow", 1, (thisV, args) => Grow(realm, thisV, args));
        IntrinsicHelpers.DefineMethod(realm, proto, "slice", 2, (thisV, args) => Slice(realm, thisV, args));
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("SharedArrayBuffer"), writable: false, enumerable: false, configurable: true));

        return new RealmIntrinsics { Prototype = proto, Constructor = ctor };
    }

    /// <summary>§25.2.2.1 AllocateSharedArrayBuffer. The prototype lookup runs
    /// before the allocation, so an observable <c>prototype</c> getter wins over
    /// an allocation RangeError.</summary>
    private static JsArrayBuffer Allocate(JsRealm realm, JsValue newTarget, long byteLength, long maxByteLength)
    {
        if (maxByteLength >= 0 && byteLength > maxByteLength)
        {
            throw new JsThrow(realm.NewRangeError("SharedArrayBuffer length exceeds maxByteLength"));
        }

        var instProto = IntrinsicHelpers.NewTargetPrototype(realm.ActiveVm, newTarget, Of(realm).Prototype,
            r => Of(r).Prototype);

        // CreateSharedByteDataBlock throws RangeError for a block it cannot create.
        // A growable buffer may later grow to maxByteLength, so that must fit too.
        if (byteLength > Array.MaxLength || maxByteLength > Array.MaxLength)
        {
            throw new JsThrow(realm.NewRangeError("SharedArrayBuffer allocation is too large"));
        }

        SharedDataBlock block;
        try
        {
            block = new SharedDataBlock((int)byteLength, (int)maxByteLength);
        }
        catch (OutOfMemoryException)
        {
            throw new JsThrow(realm.NewRangeError("SharedArrayBuffer allocation failed"));
        }

        return JsArrayBuffer.CreateShared(instProto, block);
    }

    /// <summary>Creates a SharedArrayBuffer in <paramref name="realm"/> that views
    /// the same Shared Data Block as <paramref name="source"/>, as when a host
    /// sends a shared buffer to another agent. Call it on the thread that runs
    /// <paramref name="realm"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="source"/> is not shared.</exception>
    public static JsArrayBuffer CreateSharing(JsRealm realm, JsArrayBuffer source)
    {
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(source);
        var block = source.SharedBlock ?? throw new ArgumentException("The buffer is not a SharedArrayBuffer.", nameof(source));
        return JsArrayBuffer.CreateShared(Of(realm).Prototype, block);
    }

    /// <summary>§25.2.5.3 SharedArrayBuffer.prototype.grow.</summary>
    private static JsValue Grow(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var buffer = ThisShared(realm, thisV, "grow");
        if (!buffer.IsResizable)
        {
            throw new JsThrow(realm.NewTypeError("SharedArrayBuffer.prototype.grow requires a growable buffer"));
        }

        var newByteLength = AbstractOperations.ToIndex(realm, Arg(args, 0));
        var block = buffer.SharedBlock!;

        // Agents on other threads may grow the same block.
        lock (block)
        {
            if (newByteLength > block.MaxByteLength)
            {
                throw new JsThrow(realm.NewRangeError("SharedArrayBuffer.prototype.grow beyond maxByteLength"));
            }

            if (newByteLength == block.ByteLength)
            {
                return JsValue.Undefined;
            }

            if (newByteLength < block.ByteLength)
            {
                throw new JsThrow(realm.NewRangeError("SharedArrayBuffer.prototype.grow cannot shrink"));
            }

            try
            {
                block.Grow((int)newByteLength);
            }
            catch (OutOfMemoryException)
            {
                throw new JsThrow(realm.NewRangeError("SharedArrayBuffer.prototype.grow allocation failed"));
            }
        }

        return JsValue.Undefined;
    }

    /// <summary>§25.2.5.6 SharedArrayBuffer.prototype.slice.</summary>
    private static JsValue Slice(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var buffer = ThisShared(realm, thisV, "slice");
        var len = (double)buffer.ByteLength;
        var relativeStart = AbstractOperations.ToIntegerOrInfinity(realm, Arg(args, 0));
        var first = relativeStart < 0 ? Math.Max(len + relativeStart, 0) : Math.Min(relativeStart, len);
        var endArg = Arg(args, 1);
        var relativeEnd = endArg.IsUndefined ? len : AbstractOperations.ToIntegerOrInfinity(realm, endArg);
        var final = relativeEnd < 0 ? Math.Max(len + relativeEnd, 0) : Math.Min(relativeEnd, len);
        var newLen = (int)Math.Max(final - first, 0);

        var ctor = SpeciesConstructor(realm, buffer, Of(realm).Constructor);
        var created = AbstractOperations.Construct(realm.ActiveVm, ctor, [JsValue.Number(newLen)]);
        if (!created.IsObject || created.AsObject is not JsArrayBuffer { IsShared: true } result)
        {
            throw new JsThrow(realm.NewTypeError("SharedArrayBuffer species constructor did not return a SharedArrayBuffer"));
        }

        if (ReferenceEquals(result.SharedBlock, buffer.SharedBlock))
        {
            throw new JsThrow(realm.NewTypeError("SharedArrayBuffer species constructor returned the same buffer"));
        }

        if (result.ByteLength < newLen)
        {
            throw new JsThrow(realm.NewTypeError("SharedArrayBuffer species constructor returned a too small buffer"));
        }

        buffer.GetSpan((int)first, newLen).CopyTo(result.GetSpan(0, newLen));
        return JsValue.Object(result);
    }

    /// <summary>§7.3.22 SpeciesConstructor.</summary>
    private static JsValue SpeciesConstructor(JsRealm realm, JsObject obj, JsObject defaultCtor)
    {
        var c = AbstractOperations.Get(realm.ActiveVm, obj, "constructor");
        if (c.IsUndefined)
        {
            return JsValue.Object(defaultCtor);
        }

        if (!c.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("object.constructor is not an object"));
        }

        var s = AbstractOperations.Get(realm.ActiveVm, c.AsObject, JsPropertyKey.Symbol(SymbolCtor.Species));
        if (s.IsUndefined || s.IsNull)
        {
            return JsValue.Object(defaultCtor);
        }

        if (AbstractOperations.IsConstructor(s))
        {
            return s;
        }

        throw new JsThrow(realm.NewTypeError("object.constructor[Symbol.species] is not a constructor"));
    }

    private static JsArrayBuffer ThisShared(JsRealm realm, JsValue thisV, string what)
        => thisV.IsObject && thisV.AsObject is JsArrayBuffer { IsShared: true } b
            ? b
            : throw new JsThrow(realm.NewTypeError("SharedArrayBuffer.prototype." + what + " called on incompatible receiver"));

    private static void DefineGetter(JsRealm realm, JsObject proto, string name, Func<JsValue, JsValue> getter)
    {
        var fn = new JsNativeFunction(realm, "get " + name, 0, (thisV, _) => getter(thisV), isConstructor: false);
        proto.DefineOwnProperty(name, PropertyDescriptor.Accessor(fn, setter: null, enumerable: false, configurable: true));
    }

    /// <summary>§25.1.3.7 GetArrayBufferMaxByteLengthOption; -1 means fixed length.</summary>
    private static long GetMaxByteLengthOption(JsRealm realm, JsValue options)
    {
        if (!options.IsObject)
        {
            return -1;
        }

        var maxV = AbstractOperations.Get(realm.ActiveVm, options.AsObject, "maxByteLength");
        return maxV.IsUndefined ? -1 : AbstractOperations.ToIndex(realm, maxV);
    }

    private static JsValue Arg(JsValue[] args, int i) => i < args.Length ? args[i] : JsValue.Undefined;
}
