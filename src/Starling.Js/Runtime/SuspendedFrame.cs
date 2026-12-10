using Starling.Js.Intrinsics;

namespace Starling.Js.Runtime;

/// <summary>
/// Runtime handle for a generator, async function, or async generator body that
/// is parked at a <c>yield</c>, <c>await</c>, or prologue boundary.
/// </summary>
public sealed class SuspendedFrame
{
    private Action? _body;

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

    /// <summary>The throw that ended the body, when <see cref="ThrewUncaught"/>.
    /// Rethrowing it keeps the frames it has collected for <c>e.stack</c>.</summary>
    internal JsThrow? Thrown { get; private set; }
    public JsVm Vm { get; }

    internal bool Suspended { get; private set; }

    /// <summary>The body's own activation while it is parked. A resume runs
    /// it again in place, so the frame keeps its pooled stack and locals
    /// until the body completes.</summary>
    internal CallFrame? Parked { get; private set; }
    internal ContinuationResumeAction ResumeAction { get; private set; }
    internal YieldDelegateContinuation? YieldDelegate { get; set; }

    /// <summary>The await reactions of an async body, made at its first
    /// await and reused until it completes.</summary>
    internal (AwaitReaction Fulfill, AwaitReaction Reject)? AwaitReactions { get; set; }

    /// <summary>The sync generator that owns this frame, or null for an async
    /// function or async generator body.</summary>
    internal JsGenerator? Generator { get; set; }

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
    /// hot locals (Ip/Sp/MaxSp) to the frame first, and read its
    /// <see cref="CallFrame.Caller"/> if it still needs it.</summary>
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

        // A parked frame must not keep the frames that resumed it alive. A
        // frame resumed inside the dispatch loop returns to its caller first,
        // and that path drops the link.
        if (frame.Disposition == FrameDisposition.Call)
        {
            frame.Caller = null;
        }

        Parked = frame;
        YieldedValue = yieldedValue;
        SuspendKind = suspendKind;
        ResumeAction = resumeAction;
        Suspended = true;
    }

    public void ClearContinuation()
    {
        Parked = null;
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
        AwaitReactions = null;
    }

    internal void SetThrew(JsValue value)
    {
        ThrewUncaught = true;
        ReturnValue = value;
        Completed = true;
        ClearContinuation();
        AwaitReactions = null;
    }

    /// <summary>Ends a body that an abort stopped mid-step. Its frame state is
    /// gone, so it can never resume; a generator reports done and is no longer
    /// running.</summary>
    internal void Abandon()
    {
        Completed = true;
        ClearContinuation();
        AwaitReactions = null;
        if (Generator is { } generator)
        {
            generator.Done = true;
            generator.ExitResume();
        }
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
            if (Parked is { } parked)
            {
                var rv = Vm.ResumeParked(parked);
                if (!Suspended)
                {
                    SetReturnValue(rv);
                }
            }
            else
            {
                _body();
            }
        }
        catch (JsThrow ex)
        {
            SetThrew(ex.Value);
            Thrown = ex;
        }
        catch (OperationCanceledException)
        {
            Abandon();
            throw;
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
