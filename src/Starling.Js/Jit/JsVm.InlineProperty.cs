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

    /// <summary>The OwnSlot hit of <see cref="JitLoadProperty"/>. False, with
    /// nothing changed, on any other receiver or cache state.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTryLoadOwnSlot(JsVm vm, CallFrame frame, ref JsValue obj, int nameIdx, int cacheId, out JsValue value)
    {
        if (obj.IsObject)
        {
            var o = obj.AsObject;
            var chunk = frame.Chunk;
            ref readonly var ic = ref chunk.Caches[cacheId];
            var sh = o.Shape;
            if (sh is not null && ReferenceEquals(sh, ic.Shape) && ic.Kind == InlineCacheKind.OwnSlot
                && o.SupportsInlineCache)
            {
                vm._lastLoadName = chunk.NameConstants[nameIdx];
                value = o.ReadSlot(ic.Slot);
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
