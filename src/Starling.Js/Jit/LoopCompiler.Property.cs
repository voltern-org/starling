// SPDX-License-Identifier: Apache-2.0
using System.Reflection.Emit;
using Starling.Js.Runtime;

namespace Starling.Js.Jit;

internal sealed partial class LoopCompiler
{
    private LocalBuilder? _propertyObject;
    private LocalBuilder? _propertyValue;

    private void MarkIfAny(Label? label)
    {
        if (label is { } target)
        {
            _il.MarkLabel(target);
        }
    }

    /// <summary>Emits the inline own-slot read of a LoadProperty with a cache.
    /// On a hit the code pushes the value and branches to the returned label,
    /// which the caller marks after its helper call. Null when the site has
    /// no cache.</summary>
    private Label? EmitTryLoadOwnSlot(Insn insn, int top)
    {
        if (insn.B == 0xFFFF)
        {
            return null;
        }

        var loaded = _il.DefineLabel();
        var miss = _il.DefineLabel();
        var obj = _propertyObject ??= _il.DeclareLocal(typeof(JsValue));
        var value = _propertyValue ??= _il.DeclareLocal(typeof(JsValue));
        EmitLoadValue(top);
        _il.Emit(OpCodes.Stloc, obj);
        _il.Emit(OpCodes.Ldarg, ArgVm);
        EmitHelperFrame();
        _il.Emit(OpCodes.Ldloca, obj);
        _il.Emit(OpCodes.Ldc_I4, insn.A);
        _il.Emit(OpCodes.Ldc_I4, insn.B);
        _il.Emit(OpCodes.Ldloca, value);
        _il.Emit(OpCodes.Call, JitMembers.TryLoadOwnSlot);
        _il.Emit(OpCodes.Brfalse, miss);
        if (_lastGlobalLoad is not null)
        {
            // The read noted its own name, which a cached global read before
            // it must not overwrite at the next sync.
            _il.Emit(OpCodes.Ldc_I4_M1);
            _il.Emit(OpCodes.Stloc, _lastGlobalLoad);
        }

        _il.Emit(OpCodes.Ldloc, value);
        _il.Emit(OpCodes.Br, loaded);
        _il.MarkLabel(miss);
        return loaded;
    }

    /// <summary>Emits the inline slot write or add of a StoreProperty with a cache.
    /// On a hit the code branches to the returned label, which the caller
    /// marks after its helper call. Null when the site has no cache.</summary>
    private Label? EmitTryStoreSlot(Insn insn, int top)
    {
        if (insn.B == 0xFFFF)
        {
            return null;
        }

        var stored = _il.DefineLabel();
        var obj = _propertyObject ??= _il.DeclareLocal(typeof(JsValue));
        var value = _propertyValue ??= _il.DeclareLocal(typeof(JsValue));
        EmitLoadValue(top - 1);
        _il.Emit(OpCodes.Stloc, obj);
        EmitLoadValue(top);
        _il.Emit(OpCodes.Stloc, value);
        EmitHelperFrame();
        _il.Emit(OpCodes.Ldloca, obj);
        _il.Emit(OpCodes.Ldloca, value);
        _il.Emit(OpCodes.Ldc_I4, insn.B);
        _il.Emit(OpCodes.Call, JitMembers.TryStoreSlot);
        _il.Emit(OpCodes.Brtrue, stored);
        return stored;
    }
}
