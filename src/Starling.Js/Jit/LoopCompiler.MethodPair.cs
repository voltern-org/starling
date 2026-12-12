// SPDX-License-Identifier: Apache-2.0
using System.Reflection.Emit;
using Starling.Js.Bytecode;
using Starling.Js.Runtime;

namespace Starling.Js.Jit;

internal sealed record MethodPair(JitFunctionEntry Producer, JitFunctionEntry Consumer, int[] FieldStores, Shape Fields)
{
    public required int ProducerCapture { get; init; }
    public required int ConsumerCapture { get; init; }
    public required Shape ConstructorShape { get; init; }
    public required int PrototypeSlot { get; init; }
    public required LoopMethods? Methods { get; init; }

    internal sealed record LoopMethods(string ProducerName, string ConsumerName, string ReaderName, JitFunctionEntry Reader);

    public JsObject? MatchLoop(JsRealm realm, JitFrameStack frames, JsValue left, JsValue right)
    {
        if (!left.IsObject || !right.IsObject || left.AsObject.GetType() != typeof(JsObject)
            || right.AsObject.GetType() != typeof(JsObject) || left.AsObject.Prototype is not { Shape: { } shape } proto
            || right.AsObject.Prototype != proto || proto.GetType() != typeof(JsObject))
        {
            return null;
        }

        JsValue Method(string name) => !Fields.TryGet(name, out _) && shape.TryGet(name, out var property)
            ? proto.ReadSlot(property.Slot) : JsValue.Undefined;

        var methods = Methods!;
        var read = Method(methods.ReaderName);
        return read.IsObject && read.AsObject is JsFunction fn && fn.JitEntry == methods.Reader && fn.Realm == realm
            && Match(realm, frames, left, Method(methods.ConsumerName), right, Method(methods.ProducerName)) == proto
            ? proto : null;
    }

    // The code can run in a new realm. Check the actual method values already evaluated by
    // the caller, including their live captures, rather than retaining the original objects.
    public JsObject? Match(JsRealm realm, JitFrameStack frames, JsValue left, JsValue consume, JsValue right, JsValue produce)
    {
        if (frames.Limit - frames.Depth < 2
            || !produce.IsObject || produce.AsObject is not JsFunction p || p.JitEntry != Producer || p.Realm != realm
            || !consume.IsObject || consume.AsObject is not JsFunction c || c.JitEntry != Consumer || c.Realm != realm
            || !left.IsObject || left.AsObject.Shape != Fields || !left.AsObject.SupportsInlineCache
            || !right.IsObject || right.AsObject.Shape != Fields || !right.AsObject.SupportsInlineCache)
        {
            return null;
        }

        var a = JsVm.JitReadUpvalue(p.Upvalues, ProducerCapture);
        var b = JsVm.JitReadUpvalue(c.Upvalues, ConsumerCapture);
        if (!a.IsObject || a.AsObject is not JsFunction ctor || !b.IsObject || b.AsObject != ctor
            || ctor.CompiledBody?.JitState?.Function?.FieldStores != FieldStores || ctor.Realm != realm || ctor.Shape != ConstructorShape
            || ctor.ConstructorKind != ClassConstructorKind.Base || ctor.InstanceFieldInitializers is not null
            || ctor.InstancePrivateBrands is not null || ctor.ReadSlot(PrototypeSlot) is not { IsObject: true } proto)
        {
            return null;
        }

        return JsVm.FieldShape(ctor, proto.AsObject, FieldStores) == Fields
            ? proto.AsObject : null;
    }

    public static JsValue Read(JsValue receiver, int slot) => receiver.AsObject.ReadSlot(slot);

    public JsValue Create(JsRealm realm, JsObject prototype, JsValue[] values)
    {
        var result = realm.NewObjectWithProto(prototype);
        result.AdoptShape(Fields, values);
        return JsValue.Object(result);
    }
}

internal sealed partial class LoopCompiler
{
    private sealed record Factory(JsFunction Constructor, int Capture, Shape Fields, List<Insn> Expression, string? LastName)
    {
        public required int[] FieldStores { get; init; }
    }

    private sealed record PairPlan(Insn First, Insn Second, MethodPair Guard, List<Insn> Produce, List<Insn> Consume)
    {
        public required string LastName { get; init; }
    }

    private PairPlan? _pair;

    private void ChooseMethodPair(List<Insn> ordered)
    {
        // In a.f(b.g(x)), the result of g is consumed exactly once. The property caches
        // only suggest bodies to inline; the emitted guards establish their identities.
        Insn? previous = null;
        Insn? latest = null;
        foreach (var call in ordered)
        {
            if (call.IsLabel)
            {
                previous = latest = null;
            }

            if (call.Op == Opcode.LoadProperty && !call.IsExit)
            {
                previous = latest;
                latest = call;
            }

            if (call is not { Op: Opcode.CallMethod, A: 1, IsExit: false, DepthIn: >= 5 }
                || !_insns.TryGetValue(call.Next, out var next)
                || next is not { Op: Opcode.CallMethod, A: 1, IsExit: false, IsLabel: false }
                || _virtualCalls.ContainsKey(call.Ip) || _virtualCalls.ContainsKey(next.Ip) || CachedMethod(latest) is not { } producer
                || CachedMethod(previous) is not { } consumer)
            {
                continue;
            }

            if (ReadFactory(producer, scalarArgument: true) is not { } produce
                || ReadFactory(consumer, scalarArgument: false) is not { LastName: { } name } consume
                || produce.Constructor != consume.Constructor || produce.Constructor.Shape is not { } shape
                || !shape.TryGet("prototype", out var proto))
            {
                continue;
            }

            var guard = new MethodPair(producer.JitEntry!, consumer.JitEntry!, produce.FieldStores, produce.Fields)
            {
                ProducerCapture = produce.Capture,
                ConsumerCapture = consume.Capture,
                ConstructorShape = shape,
                PrototypeSlot = proto.Slot,
                Methods = null,
            };
            _pair = new PairPlan(call, next, guard, produce.Expression, consume.Expression) { LastName = name };
            ChooseCarriedFields(ordered, _pair);
            return;
        }
    }

    private JsFunction? CachedMethod(Insn? load)
    {
        if (load is null || load.B == ushort.MaxValue)
        {
            return null;
        }

        ref readonly var site = ref _chunk.Caches[load.B];
        return site.Kind == InlineCacheKind.ProtoSlot && site.Epoch == JsObject.ProtoEpoch
            && site.Target!.Shape is { } shape && shape.TryGet((string)_chunk.Constants[load.A]!, out var prop)
            && site.Target.ReadSlot(prop.Slot) is { IsObject: true } value
            && value.AsObject is JsFunction { JitEntry: { } entry, IsArrow: false, ArityDeclared: 1 } fn && entry.Has(1) ? fn : null;
    }

    private static Factory? ReadFactory(JsFunction fn, bool scalarArgument)
    {
        var body = fn.Body;
        var decoder = new LoopCompiler(body, 0, body.Code.Length, 0, MaxFunctionStack, LocalTyping.Doubles, function: true);
        var first = decoder.Decode(0);
        if (first.Op is not (Opcode.LoadUpvalue or Opcode.LoadUpvalueChecked)
            || JsVm.JitReadUpvalue(fn.Upvalues, first.A) is not { IsObject: true } value
            || value.AsObject is not JsFunction { ConstructorKind: ClassConstructorKind.Base } target
            || target.CompiledBody?.JitState?.Function?.FieldStores is not { } stores
            || target.Shape is not { } shape || !shape.TryGet("prototype", out var prop)
            || target.ReadSlot(prop.Slot) is not { IsObject: true } proto
            || JsVm.FieldShape(target, proto.AsObject, stores) is not { } layout)
        {
            return null;
        }

        var expression = ReadFieldExpression(body, decoder, first.Next, layout, scalarArgument, out var lastName);
        return expression is null ? null : new Factory(target, first.A, layout, expression, lastName) { FieldStores = stores };
    }

    private static List<Insn>? ReadFieldExpression(Chunk body, LoopCompiler decoder, int ip, Shape layout,
        bool scalarArgument, out string? lastName)
    {
        lastName = null;
        var factory = ip != 0;
        var expression = new List<Insn>();
        var depth = 0;
        while (ip < body.Code.Length && expression.Count < 32)
        {
            var op = decoder.Decode(ip);
            ip = op.Next;
            switch (op.Op)
            {
                case Opcode.LoadLocal when op.A == 0 && scalarArgument:
                    depth++;
                    break;
                case Opcode.LoadThis or Opcode.LoadThisChecked:
                case Opcode.LoadLocal when op.A == 0:
                    var read = decoder.Decode(ip);
                    if (read.Op != Opcode.LoadProperty || body.Constants[read.A] is not string key
                        || !layout.TryGet(key, out var field))
                    {
                        return null;
                    }

                    lastName = key;
                    op.A = field.Slot;
                    ip = read.Next;
                    depth++;
                    break;
                case Opcode.Add or Opcode.Sub or Opcode.Mul or Opcode.Div when depth >= 2:
                    depth--;
                    break;
                case Opcode.Return when !factory && depth == 1:
                case Opcode.New when factory && depth == layout.SlotCount && op.A == depth && decoder.Decode(ip).Op == Opcode.Return:
                    return expression;
                default:
                    return null;
            }

            expression.Add(op);
        }

        return null;
    }

    private void EmitMethodPair(PairPlan pair)
    {
        var start = _stack.Count - 5;
        var arg = start + 4;
        if (!CanBeNumber(_stack[arg]))
        {
            _pair = null;
            EmitCall(pair.First);
            return;
        }

        var miss = ColdExit([.. _stack], pair.First.Ip);
        EmitNumberCheck(_stack[arg], arg, miss);
        var prototype = _il.DeclareLocal(typeof(JsObject));
        _il.Emit(OpCodes.Ldarg, ArgClosure);
        _il.Emit(OpCodes.Call, JitMembers.LoopPair);
        _il.Emit(OpCodes.Ldloc, _realm!);
        _il.Emit(OpCodes.Ldarg, ArgFrames);
        for (var i = start; i < arg; i++)
        {
            EmitLoadValue(i);
        }

        _il.Emit(OpCodes.Call, JitMembers.MatchPair);
        _il.Emit(OpCodes.Stloc, prototype);
        _il.Emit(OpCodes.Ldloc, prototype);
        _il.Emit(OpCodes.Brfalse, miss);

        // Leave the original operands intact until all checks pass. The interpreter
        // can then run both calls without repeating either method lookup.
        var current = NumberFields(pair.Guard.Fields.SlotCount);
        var input = NumberFields(current.Length);
        EmitReadFields(ValueLocal(start), current, miss);
        EmitReadFields(ValueLocal(start + 2), input, miss);
        EmitLoadDouble(_stack[arg], arg);
        EmitFieldUpdate(pair, current, input);
        _il.Emit(OpCodes.Ldarg, ArgVm);
        _il.Emit(OpCodes.Ldstr, pair.LastName);
        _il.Emit(OpCodes.Call, JitMembers.NotePropertyLoad);
        if (_lastGlobalLoad is not null)
        {
            _il.Emit(OpCodes.Ldc_I4_M1);
            _il.Emit(OpCodes.Stloc, _lastGlobalLoad);
        }

        EmitFieldObject(prototype, current);
        ReplaceTop(_stack.Count - start, LocalKind.Value);
    }

    private void EmitReadFields(LocalBuilder receiver, LocalBuilder[] fields, Label miss)
    {
        for (var i = 0; i < fields.Length; i++)
        {
            _il.Emit(OpCodes.Ldloc, receiver);
            _il.Emit(OpCodes.Ldc_I4, i);
            _il.Emit(OpCodes.Call, JitMembers.ReadField);
            _il.Emit(OpCodes.Stloc, ValueTemp());
            EmitUnpack(LocalKind.Number, fields[i], miss);
        }
    }
}
