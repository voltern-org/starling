// SPDX-License-Identifier: Apache-2.0
using System.Reflection;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Js.Jit;

/// <summary>Fields, methods and constructors that compiled loop code uses.
/// <see cref="JsValue"/>'s payload fields are private; the dynamic methods
/// skip visibility checks to read them.</summary>
internal static class JitMembers
{
    private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    public static readonly FieldInfo ValueKind = Required(typeof(JsValue).GetField(nameof(JsValue.Kind), Instance));
    public static readonly FieldInfo ValueNumber = Required(typeof(JsValue).GetField("_num", Instance));
    public static readonly FieldInfo ValueRef = Required(typeof(JsValue).GetField("_ref", Instance));
    public static readonly FieldInfo Undefined = Required(typeof(JsValue).GetField(nameof(JsValue.Undefined), Static));
    public static readonly FieldInfo Null = Required(typeof(JsValue).GetField(nameof(JsValue.Null), Static));
    public static readonly FieldInfo True = Required(typeof(JsValue).GetField(nameof(JsValue.True), Static));
    public static readonly FieldInfo False = Required(typeof(JsValue).GetField(nameof(JsValue.False), Static));
    public static readonly MethodInfo NumberValue = Required(typeof(JsValue).GetMethod(nameof(JsValue.Number), Static, [typeof(double)]));
    public static readonly MethodInfo BooleanValue = Required(typeof(JsValue).GetMethod(nameof(JsValue.Boolean), Static, [typeof(bool)]));
    public static readonly MethodInfo ObjectValue = Required(typeof(JsValue).GetMethod(nameof(JsValue.Object), Static, [typeof(JsObject)]));
    public static readonly MethodInfo ToBoolean = Required(typeof(JsValue).GetMethod(nameof(JsValue.ToBoolean), Static, [typeof(JsValue)]));
    public static readonly MethodInfo StrictEquals = Required(typeof(JsValue).GetMethod(nameof(JsValue.StrictEquals), Static, [typeof(JsValue), typeof(JsValue)]));

    public static readonly FieldInfo FrameLocals = Required(typeof(CallFrame).GetField(nameof(CallFrame.Locals), Instance));
    public static readonly FieldInfo FrameUpvalues = Required(typeof(CallFrame).GetField(nameof(CallFrame.Upvalues), Instance));
    public static readonly FieldInfo FrameLocalsEscaped = Required(typeof(CallFrame).GetField(nameof(CallFrame.LocalsEscaped), Instance));
    public static readonly FieldInfo FrameStack = Required(typeof(CallFrame).GetField(nameof(CallFrame.Stack), Instance));
    public static readonly FieldInfo FrameSp = Required(typeof(CallFrame).GetField(nameof(CallFrame.Sp), Instance));
    public static readonly FieldInfo FrameMaxSp = Required(typeof(CallFrame).GetField(nameof(CallFrame.MaxSp), Instance));
    public static readonly FieldInfo FrameJitIp = Required(typeof(CallFrame).GetField(nameof(CallFrame.JitIp), Instance));
    public static readonly FieldInfo FrameIp = Required(typeof(CallFrame).GetField(nameof(CallFrame.Ip), Instance));
    public static readonly FieldInfo FrameThis = Required(typeof(CallFrame).GetField(nameof(CallFrame.ThisV), Instance));

    public static readonly FieldInfo CellValue = Required(typeof(Cell).GetField(nameof(Cell.Value), Instance));
    public static readonly ConstructorInfo NewCell = Required(typeof(Cell).GetConstructor([typeof(JsValue)]));
    public static readonly MethodInfo UpvalueAt = Required(typeof(IReadOnlyList<JsValue>).GetMethod("get_Item", Instance, [typeof(int)]));

    public static readonly MethodInfo ToInt32 = Required(typeof(JitOps).GetMethod(nameof(JitOps.ToInt32), Static, [typeof(double)]));
    public static readonly MethodInfo Mod = Required(typeof(JitOps).GetMethod(nameof(JitOps.Mod), Static, [typeof(double), typeof(double)]));
    public static readonly MethodInfo ModByPositiveInt = Required(typeof(JitOps).GetMethod(nameof(JitOps.ModByPositiveInt), Static, [typeof(double), typeof(int)]));
    public static readonly MethodInfo Truncate = Required(typeof(JitOps).GetMethod(nameof(JitOps.Truncate), Static, [typeof(double)]));
    public static readonly MethodInfo IsExactInt32 = Required(typeof(JitOps).GetMethod(nameof(JitOps.IsExactInt32), Static, [typeof(double), typeof(int)]));
    public static readonly MethodInfo KeepInFrame = Required(typeof(JitOps).GetMethod(nameof(JitOps.KeepInFrame), Static, [typeof(JitLoopClosure).MakeByRefType(), typeof(JsVm).MakeByRefType(), typeof(CallFrame).MakeByRefType()]));
    public static readonly FieldInfo LoopStrings = Required(typeof(JitLoopClosure).GetField(nameof(JitLoopClosure.Strings)));
    public static readonly MethodInfo Matches = Required(typeof(JitLoopClosure).GetMethod(nameof(JitLoopClosure.Matches), Instance));
    public static readonly MethodInfo LoopPair = Required(typeof(JitLoopClosure).GetProperty(nameof(JitLoopClosure.Pair), Instance)?.GetMethod);
    public static readonly MethodInfo MatchPair = Required(typeof(MethodPair).GetMethod(nameof(MethodPair.Match), Instance));
    public static readonly MethodInfo MatchLoop = Required(typeof(MethodPair).GetMethod(nameof(MethodPair.MatchLoop), Instance));
    public static readonly MethodInfo ReadField = Required(typeof(MethodPair).GetMethod(nameof(MethodPair.Read), Static));
    public static readonly MethodInfo CreateResult = Required(typeof(MethodPair).GetMethod(nameof(MethodPair.Create), Instance));
    public static readonly MethodInfo ReadGlobalNumber = VmMethod(nameof(JsVm.JitReadGlobalNumber), typeof(string), typeof(double).MakeByRefType());
    public static readonly MethodInfo Truthy = Required(typeof(JitOps).GetMethod(nameof(JitOps.Truthy), Static, [typeof(double)]));
    public static readonly MethodInfo Pow = Required(typeof(MathObj).GetMethod(nameof(MathObj.Pow), Static, [typeof(double), typeof(double)]));

    public static readonly MethodInfo ExitStack = VmMethod(nameof(JsVm.JitExitStack), typeof(CallFrame), typeof(int));
    public static readonly MethodInfo CheckAbort = VmMethod(nameof(JsVm.JitCheckAbort));
    public static readonly MethodInfo AbortRequested = VmMethod(nameof(JsVm.JitAbortRequested));
    public static readonly MethodInfo ReadGlobalBinding = VmMethod(nameof(JsVm.JitReadGlobalBinding), typeof(CallFrame), typeof(int), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo NoteGlobalLoad = VmMethod(nameof(JsVm.JitNoteGlobalLoad), typeof(CallFrame), typeof(int), typeof(JitLoopClosure));
    public static readonly MethodInfo NotePropertyLoad = VmMethod(nameof(JsVm.JitNotePropertyLoad), typeof(string));
    public static readonly MethodInfo TdzSentinel = VmMethod(nameof(JsVm.JitTdzSentinel));
    public static readonly MethodInfo TdzError = VmMethod(nameof(JsVm.JitTdzError));
    public static readonly MethodInfo ReadUpvalue = VmMethod(nameof(JsVm.JitReadUpvalue), typeof(IReadOnlyList<JsValue>), typeof(int));
    public static readonly MethodInfo UpvalueCellOrValue = VmMethod(nameof(JsVm.JitUpvalueCellOrValue), typeof(IReadOnlyList<JsValue>), typeof(int));
    public static readonly MethodInfo UpvalueCell = VmMethod(nameof(JsVm.JitUpvalueCell), typeof(IReadOnlyList<JsValue>), typeof(int));
    public static readonly MethodInfo NewObject = VmMethod(nameof(JsVm.JitNewObject));
    public static readonly MethodInfo NewArray = VmMethod(nameof(JsVm.JitNewArray));
    public static readonly MethodInfo Add = VmMethod(nameof(JsVm.JitAdd), typeof(JsValue), typeof(JsValue));
    public static readonly MethodInfo ArithBinary = VmMethod(nameof(JsVm.JitArith), typeof(CallFrame), typeof(Bytecode.Opcode), typeof(JsValue), typeof(JsValue));
    public static readonly MethodInfo ArithUnary = VmMethod(nameof(JsVm.JitArith), typeof(CallFrame), typeof(Bytecode.Opcode), typeof(JsValue));
    public static readonly MethodInfo Compare = VmMethod(nameof(JsVm.JitCompare), typeof(CallFrame), typeof(Bytecode.Opcode), typeof(JsValue), typeof(JsValue));
    public static readonly MethodInfo CompareBool = VmMethod(nameof(JsVm.JitCompareBool), typeof(CallFrame), typeof(Bytecode.Opcode), typeof(JsValue), typeof(JsValue));
    public static readonly MethodInfo TypeOf = VmMethod(nameof(JsVm.JitTypeOf), typeof(CallFrame), typeof(JsValue));
    public static readonly MethodInfo Cold = VmMethod(nameof(JsVm.JitCold), typeof(CallFrame), typeof(Bytecode.Opcode), typeof(int), typeof(int), typeof(JsValue), typeof(JsValue));
    public static readonly MethodInfo ToStringValue = VmMethod(nameof(JsVm.JitToStringValue), typeof(JsValue));
    public static readonly MethodInfo RentArgs = VmMethod(nameof(JsVm.JitRentArgs), typeof(int));
    public static readonly MethodInfo RentConstructArgs = VmMethod(nameof(JsVm.JitRentConstructArgs), typeof(JitFrameStack), typeof(int));
    public static readonly MethodInfo LoadGlobal = VmMethod(nameof(JsVm.JitLoadGlobal), typeof(CallFrame), typeof(int));
    public static readonly MethodInfo LoadGlobalChecked = VmMethod(nameof(JsVm.JitLoadGlobalChecked), typeof(CallFrame), typeof(int));
    public static readonly MethodInfo StoreGlobal = VmMethod(nameof(JsVm.JitStoreGlobal), typeof(CallFrame), typeof(int), typeof(JsValue));
    public static readonly MethodInfo TryLoadDataProperty = VmMethod(nameof(JsVm.JitTryLoadDataProperty), typeof(JsVm), typeof(CallFrame), typeof(JsValue).MakeByRefType(), typeof(int), typeof(int), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo TryStoreSlot = VmMethod(nameof(JsVm.JitTryStoreSlot), typeof(CallFrame), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(int));
    public static readonly MethodInfo LoadProperty = VmMethod(nameof(JsVm.JitLoadProperty), typeof(CallFrame), typeof(JsValue), typeof(int), typeof(int));
    public static readonly MethodInfo StoreProperty = VmMethod(nameof(JsVm.JitStoreProperty), typeof(CallFrame), typeof(JsValue), typeof(JsValue), typeof(int), typeof(int));
    public static readonly MethodInfo TryReadGlobalData = VmMethod(nameof(JsVm.JitTryReadGlobalData), typeof(CallFrame), typeof(int), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo DefineAdd = VmMethod(nameof(JsVm.JitDefineAdd), typeof(CallFrame), typeof(JsValue), typeof(JsValue), typeof(int));
    public static readonly MethodInfo DefineDataProperty = VmMethod(nameof(JsVm.JitDefineDataProperty), typeof(CallFrame), typeof(JsValue), typeof(JsValue), typeof(int), typeof(int));
    public static readonly MethodInfo ForOfStepPlain = VmMethod(nameof(JsVm.JitForOfStepPlain), typeof(JsValue), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo ForOfStep = VmMethod(nameof(JsVm.JitForOfStep), typeof(JsValue), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo ForOfStepGenerator = VmMethod(nameof(JsVm.JitForOfStepGenerator), typeof(CallFrame), typeof(JsValue), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo IsScriptCallee = VmMethod(nameof(JsVm.JitIsScriptCallee), typeof(JsValue));
    public static readonly MethodInfo TakeGeneratorThrow = VmMethod(nameof(JsVm.JitTakeGeneratorThrow));
    public static readonly MethodInfo ArrayAppend = Required(typeof(JsArray).GetMethod(nameof(JsArray.Append), Instance, [typeof(JsValue)]));
    public static readonly MethodInfo ArrayAppendHole = Required(typeof(JsArray).GetMethod(nameof(JsArray.AppendHole), Instance, Type.EmptyTypes));
    public static readonly MethodInfo ArrayTryGetDense = Required(typeof(JsArray).GetMethod(nameof(JsArray.TryGetDense), Instance, [typeof(long), typeof(JsValue).MakeByRefType()]));
    public static readonly MethodInfo LoadComputed = VmMethod(nameof(JsVm.JitLoadComputed), typeof(JsValue), typeof(JsValue));
    public static readonly MethodInfo StoreComputed = VmMethod(nameof(JsVm.JitStoreComputed), typeof(CallFrame), typeof(JsValue), typeof(JsValue), typeof(JsValue));

    public static readonly FieldInfo FunctionJitEntry = Required(typeof(JsFunction).GetField(nameof(JsFunction.JitEntry), Instance));
    public static readonly MethodInfo FunctionRealm = Required(typeof(JsFunction).GetProperty(nameof(JsFunction.Realm))?.GetMethod);
    public static readonly MethodInfo FunctionUpvalues = Required(typeof(JsFunction).GetProperty(nameof(JsFunction.Upvalues))?.GetMethod);

    public static readonly Type[] FunctionDelegates =
        [typeof(JitFunction0), typeof(JitFunction1), typeof(JitFunction2), typeof(JitFunction3), typeof(JitFunction4)];

    // Each type is named here, not read from FunctionDelegates, so the trimmer keeps each Invoke.
    public static readonly MethodInfo[] FunctionInvokes =
    [
        Required(typeof(JitFunction0).GetMethod("Invoke")),
        Required(typeof(JitFunction1).GetMethod("Invoke")),
        Required(typeof(JitFunction2).GetMethod("Invoke")),
        Required(typeof(JitFunction3).GetMethod("Invoke")),
        Required(typeof(JitFunction4).GetMethod("Invoke")),
    ];

    public static readonly FieldInfo[] EntryBodies =
    [
        Required(typeof(JitFunctionEntry).GetField(nameof(JitFunctionEntry.Arity0))),
        Required(typeof(JitFunctionEntry).GetField(nameof(JitFunctionEntry.Arity1))),
        Required(typeof(JitFunctionEntry).GetField(nameof(JitFunctionEntry.Arity2))),
        Required(typeof(JitFunctionEntry).GetField(nameof(JitFunctionEntry.Arity3))),
        Required(typeof(JitFunctionEntry).GetField(nameof(JitFunctionEntry.Arity4))),
    ];

    public static readonly FieldInfo FramesRecords = Required(typeof(JitFrameStack).GetField(nameof(JitFrameStack.Records)));
    public static readonly FieldInfo FramesDepth = Required(typeof(JitFrameStack).GetField(nameof(JitFrameStack.Depth)));
    public static readonly FieldInfo FramesLimit = Required(typeof(JitFrameStack).GetField(nameof(JitFrameStack.Limit)));
    public static readonly FieldInfo FramesFloor = Required(typeof(JitFrameStack).GetField(nameof(JitFrameStack.Floor)));
    public static readonly FieldInfo FramesCalls = Required(typeof(JitFrameStack).GetField(nameof(JitFrameStack.Calls)));
    public static readonly FieldInfo RecordFunction = Required(typeof(JitFrameRecord).GetField(nameof(JitFrameRecord.Function)));
    public static readonly FieldInfo RecordCallIp = Required(typeof(JitFrameRecord).GetField(nameof(JitFrameRecord.CallIp)));
    public static readonly FieldInfo RecordIp = Required(typeof(JitFrameRecord).GetField(nameof(JitFrameRecord.Ip)));
    public static readonly FieldInfo ClosureStrings = Required(typeof(JitFunctionClosure).GetField(nameof(JitFunctionClosure.Strings)));
    public static readonly FieldInfo ClosureContext = Required(typeof(JitFunctionClosure).GetField(nameof(JitFunctionClosure.Context)));

    public static readonly MethodInfo VmRealm = VmMethod(nameof(JsVm.JitRealm));
    public static readonly MethodInfo CoerceThis = VmMethod(nameof(JsVm.JitCoerceThis), typeof(JsValue));
    public static readonly MethodInfo CallSlow = VmMethod(nameof(JsVm.JitCallSlow), typeof(JitFrameStack), typeof(CallFrame),
        typeof(int), typeof(bool), typeof(JsValue), typeof(JsValue), typeof(JsValue[]));
    public static readonly MethodInfo LoopCall = VmMethod(nameof(JsVm.JitLoopCall), typeof(JitFrameStack), typeof(JsValue),
        typeof(JsValue), typeof(JsValue[]), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo LoopSpreadCall = VmMethod(nameof(JsVm.JitLoopSpreadCall), typeof(JitFrameStack), typeof(JsValue),
        typeof(JsValue), typeof(JsValue), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo DeoptBegin = VmMethod(nameof(JsVm.JitDeoptBegin), typeof(JitFunctionClosure), typeof(JitFrameStack),
        typeof(int), typeof(JsFunction), typeof(JsValue), typeof(JsObject), typeof(JsValue[]), typeof(int));
    public static readonly MethodInfo DeoptTry = VmMethod(nameof(JsVm.JitDeoptTry), typeof(CallFrame), typeof(int), typeof(int),
        typeof(int), typeof(int), typeof(JsValue));
    public static readonly MethodInfo ConstructInterpreted = VmMethod(nameof(JsVm.JitConstructInterpreted), typeof(JitFunctionClosure),
        typeof(JitFrameStack), typeof(JsFunction), typeof(JsValue), typeof(JsValue[]), typeof(JsObject), typeof(bool));
    public static readonly MethodInfo New = VmMethod(nameof(JsVm.JitNew), typeof(JitFrameStack), typeof(CallFrame), typeof(int),
        typeof(JsValue), typeof(JsValue[]));
    public static readonly MethodInfo SuperConstruct = VmMethod(nameof(JsVm.JitSuperConstruct), typeof(JitFrameStack), typeof(JsObject),
        typeof(JsValue), typeof(JsValue));
    public static readonly MethodInfo ConstructResult = VmMethod(nameof(JsVm.JitConstructResult), typeof(JsFunction), typeof(JsValue), typeof(JsValue));
    public static readonly MethodInfo ThisSentinel = VmMethod(nameof(JsVm.JitThisSentinel));
    public static readonly MethodInfo ThisError = VmMethod(nameof(JsVm.JitThisError));
    public static readonly MethodInfo BindThis = VmMethod(nameof(JsVm.JitBindThis), typeof(JsValue), typeof(JsValue));
    public static readonly MethodInfo LexicalNewTarget = VmMethod(nameof(JsVm.JitLexicalNewTarget), typeof(JsFunction));
    public static readonly MethodInfo SuperConstructor = VmMethod(nameof(JsVm.JitSuperConstructor), typeof(JsFunction));
    public static readonly MethodInfo CallerArgs = VmMethod(nameof(JsVm.JitCallerArgs), typeof(JsValue[]));
    public static readonly MethodInfo RunFieldInits = VmMethod(nameof(JsVm.JitRunFieldInits), typeof(JitFrameStack), typeof(JsFunction), typeof(JsValue));
    public static readonly MethodInfo MakeClosure = VmMethod(nameof(JsVm.JitMakeClosure), typeof(CallFrame), typeof(JsFunction),
        typeof(JsValue), typeof(JsObject), typeof(int), typeof(JsValue[]));
    public static readonly MethodInfo SetFunctionName = VmMethod(nameof(JsVm.JitSetFunctionName), typeof(CallFrame), typeof(JsValue), typeof(int));
    public static readonly MethodInfo NewThrow = VmMethod(nameof(JsVm.JitNewThrow), typeof(JsValue));
    public static readonly MethodInfo Catch = VmMethod(nameof(JsVm.JitCatch), typeof(JitFrameStack), typeof(int), typeof(JsThrow));
    public static readonly MethodInfo DeoptFinish = VmMethod(nameof(JsVm.JitDeoptFinish), typeof(JitFrameStack), typeof(CallFrame));
    public static readonly MethodInfo EnterInterpreted = VmMethod(nameof(JsVm.JitEnterInterpreted), typeof(JitFunctionClosure),
        typeof(JitFrameStack), typeof(JsFunction), typeof(JsValue), typeof(JsValue[]), typeof(bool), typeof(bool));

    private static MethodInfo VmMethod(string name, params Type[] parameters)
        => Required(typeof(JsVm).GetMethod(name, Instance | Static, parameters));

    private static T Required<T>(T? member)
        where T : MemberInfo
        => member ?? throw new MissingMemberException("A member that compiled loop code uses is missing.");
}
