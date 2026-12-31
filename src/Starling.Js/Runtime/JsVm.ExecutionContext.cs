// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Runtime;

public sealed partial class JsVm
{
    [ThreadStatic] private static JsRealm? t_entryRealm;

    /// <summary>The realm of the outermost script or callback in this chain
    /// of calls, including calls that run in a different window.</summary>
    public static JsRealm? EntryRealm => t_entryRealm;

    private JsRealm? EnterBarrier()
    {
        t_barrierDepth++;
        var previous = t_entryRealm;
        t_entryRealm ??= Realm;
        return previous;
    }

    private static void ExitBarrier(JsRealm? previous)
    {
        t_entryRealm = previous;
        t_barrierDepth--;
    }

    /// <summary>The current script location, when the interpreter or compiled
    /// function has source information for the call into the host.</summary>
    public static (string Source, int Line, int Column)? CurrentLocation
    {
        get
        {
            JsStackFrame frame;
            if (Jit.JitFrameStack.Current is { } jit && jit.Depth > (t_current?.JitBase ?? 0))
            {
                var record = jit.Records[jit.Depth - 1];
                frame = StackFrameAt(record.Function.Body, record.CallIp, record.Function);
            }
            else if (t_current is { } current)
            {
                frame = StackFrameAt(current.Chunk, current.Ip, current.CurrentFunction);
            }
            else
            {
                return null;
            }

            return frame.Line is { } line ? (frame.SourceName, line, frame.Column ?? 0) : null;
        }
    }

    /// <summary>The source path of the script or module whose code is running
    /// on this thread, or null outside script code. A native function uses it
    /// as the referrer when it resolves a module specifier.</summary>
    internal static string? CurrentScriptPath
    {
        get
        {
            var chunk = t_current?.Chunk;
            if (Jit.JitFrameStack.Current is { } jit && jit.Depth > (t_current?.JitBase ?? 0))
            {
                chunk = jit.Records[jit.Depth - 1].Function.Body;
            }

            return chunk is not null ? chunk.SourcePath ?? chunk.Name : null;
        }
    }

    /// <summary>The script-running state of this thread: the frame chain, the running
    /// execution context, the depth counters and the arrays being joined.</summary>
    internal static ScriptThreadState CaptureThreadState() => new(
        t_current, t_activeOnThread, t_entryRealm, t_frameDepth, t_barrierDepth, AbstractOperations.NativeCallState, Intrinsics.ArrayCtor.JoinStack,
        Jit.JitFrameStack.Current);

    /// <summary>Makes <paramref name="state"/> this thread's script-running state. A thread
    /// that continues script while the thread that captured it waits takes its state, so
    /// script on it sees the same running realm and execution context stack.</summary>
    internal static void RestoreThreadState(ScriptThreadState state)
    {
        t_current = state.Current;
        t_activeOnThread = state.Active;
        t_entryRealm = state.Entry;
        t_frameDepth = state.FrameDepth;
        t_barrierDepth = state.BarrierDepth;
        AbstractOperations.NativeCallState = state.NativeCall;
        Intrinsics.ArrayCtor.JoinStack = state.JoinStack;
        Jit.JitFrameStack.Restore(state.JitFrames);
    }

    /// <summary>Runs <paramref name="body"/> with <paramref name="vm"/> as this
    /// thread's active VM, so natives that take the running realm from
    /// <see cref="ActiveOnThread"/>, such as Proxy traps, use its realm.</summary>
    internal static JsValue RunAsActiveOnThread(JsVm vm, Func<JsVm, JsValue> body)
    {
        var previous = t_activeOnThread;
        t_activeOnThread = vm;
        try
        {
            return body(vm);
        }
        finally
        {
            t_activeOnThread = previous;
        }
    }
}

internal readonly record struct ScriptThreadState(
    CallFrame? Current,
    JsVm? Active,
    JsRealm? Entry,
    int FrameDepth,
    int BarrierDepth,
    (int Depth, JsObject? NewTarget) NativeCall,
    HashSet<JsObject>? JoinStack,
    Jit.JitFrameStack? JitFrames);
