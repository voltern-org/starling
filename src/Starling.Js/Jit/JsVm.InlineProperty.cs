// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;

namespace Starling.Js.Runtime;

public sealed partial class JsVm
{
    // Compiled code inlines these, so a cache hit on an own slot makes no
    // call. Each repeats one hit of the LoadProperty or StoreProperty arm of
    // Dispatch and must stay in step with it. Neither runs script or throws.
    // The object reference is read as a JsObject only after the kind check,
    // and the slot index is one the shape check proved for that object.

    /// <summary>Reads a cached data slot or an array's current length.
    /// On a miss the caller must perform the full lookup.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTryLoadDataProperty(JsVm vm, CallFrame frame, ref JsValue obj, int nameIdx, int cacheId, out JsValue value)
    {
        if (obj.IsObject)
        {
            var o = obj.AsObject;
            var chunk = frame.Chunk;
            ref readonly var ic = ref chunk.Caches[cacheId];
            if (ic.Kind is InlineCacheKind.OwnSlot or InlineCacheKind.ProtoSlot
                && ReferenceEquals(o.Shape, ic.Shape) && o.SupportsInlineCache)
            {
                if (ic.Kind == InlineCacheKind.OwnSlot)
                {
                    vm._lastLoadName = chunk.NameConstants[nameIdx];
                    value = o.ReadSlot(ic.Slot);
                    return true;
                }

                if (ReferenceEquals(o.Prototype, ic.Proto) && ic.Epoch == JsObject.ProtoEpoch)
                {
                    vm._lastLoadName = chunk.NameConstants[nameIdx];
                    value = ic.Target!.ReadSlot(ic.Slot);
                    return true;
                }
            }

            // Array length lives outside the shape and may change between reads.
            if (o is JsArray array && chunk.NameConstants[nameIdx] == "length")
            {
                vm._lastLoadName = "length";
                value = JsValue.Number(array.LengthLong);
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>The StoreSlot and StoreAdd hits of <see cref="JitStoreProperty"/>.
    /// False, with nothing changed, on any other receiver or cache state.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTryStoreSlot(CallFrame frame, ref JsValue obj, ref JsValue value, int cacheId)
    {
        if (obj.IsObject)
        {
            var o = obj.AsObject;
            ref readonly var ic = ref frame.Chunk.Caches[cacheId];
            var sh = o.Shape;
            if (sh is not null && ReferenceEquals(sh, ic.Shape) && o.SupportsInlineCache)
            {
                if (ic.Kind == InlineCacheKind.StoreSlot)
                {
                    o.WriteSlot(ic.Slot, value);
                    return true;
                }

                if (ic.Kind == InlineCacheKind.StoreAdd
                    && ReferenceEquals(o.Prototype, ic.Proto) && ic.Epoch == JsObject.ProtoEpoch
                    && !o.HasUnshadowedNames)
                {
                    o.FastAdd(ic.NextShape!, ic.Slot, value);
                    return true;
                }
            }
        }

        return false;
    }
}
