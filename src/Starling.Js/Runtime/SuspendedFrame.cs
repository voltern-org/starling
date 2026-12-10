using Starling.Js.Bytecode;
using Starling.Js.Intrinsics;

namespace Starling.Js.Runtime;

/// <summary>
/// Runtime handle for a generator, async function, or async generator body that
/// is parked at a <c>yield</c>, <c>await</c>, or prologue boundary.
/// </summary>
public sealed class SuspendedFrame
{
    private Action? _body;
    private ContinuationFrameState? _stateBuffer;

    public JsValue ResumeValue { get; private set; } = JsValue.Undefined;
    public bool ResumeWithThrow { get; private set; }
    public bool ResumeWithReturn { get; private set; }
    public JsValue YieldedValue { get; private set; } = JsValue.Undefined;

    /// <summary>The <see cref="SuspendKind"/> of a sync generator's <c>yield*</c>
    /// step: <see cref="YieldedValue"/> is the inner iterator's result object,
    /// which the generator returns unchanged.</summary>
    internal const int DelegatedResultKind = 2;
    public int SuspendKind { get; private set; }
    public bool Completed { get; private set; }
    public JsValue ReturnValue { get; private set; } = JsValue.Undefined;
    public bool ThrewUncaught { get; private set; }
    public JsVm Vm { get; }

    internal bool Suspended { get; private set; }
    internal ContinuationFrameState? State { get; private set; }
    internal ContinuationResumeAction ResumeAction { get; private set; }
    internal YieldDelegateContinuation? YieldDelegate { get; set; }

    /// <summary>The result object a sync generator's <c>next</c>, <c>throw</c>
    /// or <c>return</c> gives for this suspension.</summary>
    internal JsValue YieldResult(JsRealm realm)
        => SuspendKind == DelegatedResultKind
            ? YieldedValue
            : IteratorIntrinsics.MakeResult(realm, YieldedValue, done: false);

    public SuspendedFrame(JsVm vm)
    {
        Vm = vm ?? throw new ArgumentNullException(nameof(vm));
    }

    public void Start(Action body)
    {
        if (_body is not null)
        {
            throw new InvalidOperationException("SuspendedFrame already started");
        }

        _body = body ?? throw new ArgumentNullException(nameof(body));
    }

    /// <summary>Park <paramref name="frame"/>. The caller must have flushed the
    /// hot locals (Ip/Sp/MaxSp) to the frame first. The pooled Stack and Locals
    /// arrays are not returned to the pool: the continuation keeps them until
    /// the body completes.</summary>
    internal void Suspend(
        CallFrame frame,
        JsValue yieldedValue,
        int suspendKind,
        ContinuationResumeAction resumeAction)
    {
        if (Completed)
        {
            return;
        }

        // One buffer serves every suspension: the resume copies it into a new
        // CallFrame before the body can suspend again.
        var state = _stateBuffer ??= new ContinuationFrameState();
        state.Chunk = frame.Chunk;
        state.Stack = frame.Stack;
        state.Locals = frame.Locals;
        state.LocalsEscaped = frame.LocalsEscaped;
        state.Upvalues = frame.Upvalues;
        state.TryStack = frame.TryStack;
        state.CurrentFunction = frame.CurrentFunction;
        state.NewTarget = frame.NewTarget;
        state.EvalScope = frame.EvalScope;
        state.FrameVarStore = frame.FrameVarStore;
        state.WithStack = frame.WithStack;
        state.ThisValue = frame.ThisV;
        state.Ip = frame.Ip;
        state.Sp = frame.Sp;
        state.MaxSp = frame.MaxSp;
        state.InitDepth = frame.InitDepth;
        state.ClassDefinitionDepth = frame.ClassDefinitionDepth;
        state.ClassPrivateEnvironments = frame.ClassPrivateEnvironments;
        State = state;
        YieldedValue = yieldedValue;
        SuspendKind = suspendKind;
        ResumeAction = resumeAction;
        Suspended = true;
    }

    public void ClearContinuation()
    {
        State = null;
        YieldDelegate = null;
        ResumeAction = ContinuationResumeAction.None;
        Suspended = false;
    }

    internal void ClearResumeAction() => ResumeAction = ContinuationResumeAction.None;

    internal ResumeCompletion ConsumeResume()
    {
        var result = ResumeWithThrow
            ? new ResumeCompletion(ResumeCompletionKind.Throw, ResumeValue)
            : ResumeWithReturn
                ? new ResumeCompletion(ResumeCompletionKind.Return, ResumeValue)
                : new ResumeCompletion(ResumeCompletionKind.Normal, ResumeValue);

        ResumeWithThrow = false;
        ResumeWithReturn = false;
        return result;
    }

    internal void SetReturnValue(JsValue value)
    {
        ReturnValue = value;
        Completed = true;
        ClearContinuation();
        _stateBuffer = null;
    }

    internal void SetThrew(JsValue value)
    {
        ThrewUncaught = true;
        ReturnValue = value;
        Completed = true;
        ClearContinuation();
        _stateBuffer = null;
    }

    public void Resume(JsValue value, bool withThrow = false, bool withReturn = false)
    {
        if (Completed)
        {
            return;
        }

        if (_body is null)
        {
            throw new InvalidOperationException("SuspendedFrame has not been started");
        }

        ResumeValue = value;
        ResumeWithThrow = withThrow;
        ResumeWithReturn = withReturn;
        Suspended = false;

        try
        {
            _body();
        }
        catch (JsThrow ex)
        {
            SetThrew(ex.Value);
        }
        catch (Exception ex)
        {
            SetThrew(JsValue.String("internal VM error: " + ex.Message));
        }
    }
}

internal enum ContinuationResumeAction
{
    None,
    IgnoreResume,
    PushResume,
    AsyncGeneratorYieldAwait,
    AsyncGeneratorYieldResume,
    AsyncGeneratorReturnAwait,
    YieldDelegate,
}

internal enum ResumeCompletionKind
{
    Normal,
    Throw,
    Return,
}

internal readonly record struct ResumeCompletion(ResumeCompletionKind Kind, JsValue Value);

internal sealed class ContinuationFrameState
{
    public Chunk Chunk { get; set; } = null!;
    public JsValue[] Stack { get; set; } = null!;
    public JsValue[] Locals { get; set; } = null!;
    /// <summary>Carries <see cref="CallFrame.LocalsEscaped"/> across the
    /// suspension so the resumed frame still skips returning an escaped
    /// locals array to the pool at completion.</summary>
    public bool LocalsEscaped { get; set; }
    public IReadOnlyList<JsValue> Upvalues { get; set; } = null!;
    /// <summary>Null when the frame never entered a try (lazily created).</summary>
    public Stack<TryFrame>? TryStack { get; set; }
    public JsFunction? CurrentFunction { get; set; }
    public JsObject? NewTarget { get; set; }
    public EvalScope? EvalScope { get; set; }
    public EvalVarStore? FrameVarStore { get; set; }
    public List<JsObject>? WithStack { get; set; }
    public JsValue ThisValue { get; set; }
    public int Ip { get; set; }
    public int Sp { get; set; }
    public int MaxSp { get; set; }
    public int InitDepth { get; set; }
    public int ClassDefinitionDepth { get; set; }
    public List<Dictionary<string, string>>? ClassPrivateEnvironments { get; set; }
}

internal sealed class YieldDelegateContinuation
{
    public required bool IsAsync { get; init; }
    public required bool SyncWrapped { get; init; }
    public required IteratorRecord Record { get; init; }
    public JsValue InnerIterator { get; init; }
    public JsValue NextMethod { get; init; }
    public JsValue Received { get; set; } = JsValue.Undefined;
    public int ReceivedKind { get; set; }
    public YieldDelegatePhase Phase { get; set; }
    public bool ProcessingReturnResult { get; set; }
    public bool PendingOuterReturn { get; set; }
}

internal enum YieldDelegatePhase
{
    CallInner,
    AwaitInnerResult,
    AfterOuterYield,
    AwaitOuterReturn,
    AwaitReturnValue,
}

/// <summary>How the dispatch loop proceeds after a suspended frame resumes.</summary>
internal enum ResumeOutcome
{
    /// <summary>Run the body on from the current ip.</summary>
    Continue,
    /// <summary>The frame suspended again; Dispatch returns the value.</summary>
    Parked,
    /// <summary>A return completion at the suspension point: the value
    /// leaves the body through any enclosing finalizers.</summary>
    Return,
}

internal readonly record struct YieldDelegateStep(ResumeOutcome Outcome, JsValue Value)
{
    public static YieldDelegateStep Parked() => new(ResumeOutcome.Parked, JsValue.Undefined);
    public static YieldDelegateStep Done(JsValue value) => new(ResumeOutcome.Continue, value);
    public static YieldDelegateStep Return(JsValue value) => new(ResumeOutcome.Return, value);
}
