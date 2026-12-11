// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Js.Bytecode;

namespace Starling.Js.Runtime;

public sealed partial class JsVm
{
    /// <summary>The JS frames on this thread, innermost first, with the
    /// function each one runs (null for script and eval code). A frame's
    /// position is the last one the VM stored for it, so the line of any frame
    /// that has called into native code can lag its call site.</summary>
    internal static List<(JsFunction? Function, JsStackFrame Frame)> CaptureCurrentFrames()
    {
        var frames = new List<(JsFunction?, JsStackFrame)>();
        var jit = Jit.JitFrameStack.Current;
        var top = jit?.Depth ?? 0;
        for (var frame = t_current; frame is not null; frame = frame.Caller)
        {
            AddJitRecords(frames, jit, frame.JitBase, top);
            top = Math.Min(top, frame.JitBase);
            frames.Add((frame.CurrentFunction, StackFrameAt(frame.Chunk, frame.Ip, frame.CurrentFunction)));
        }

        AddJitRecords(frames, jit, 0, top);
        return frames;
    }

    /// <summary>The legacy <c>fn.caller</c> of a sloppy function: the function
    /// whose code called the innermost running activation of
    /// <paramref name="fn"/>, past the frames of direct eval code. Null when
    /// <paramref name="fn"/> is not running, when script code called it, and
    /// when the caller is not a plain sloppy function. ECMA-262 §17.1 forbids
    /// exposing strict callers; the legacy function reflection proposal also
    /// hides async, generator, arrow and method callers.</summary>
    internal static JsValue LegacyCaller(JsFunction fn)
    {
        var found = false;
        foreach (var (function, kind, _) in Activations())
        {
            if (!found)
            {
                found = kind == ActivationKind.Function && ReferenceEquals(function, fn);
                continue;
            }

            switch (kind)
            {
                case ActivationKind.Eval:
                    continue;
                case ActivationKind.Function:
                    return function!.HasLegacyReflection ? JsValue.Object(function) : JsValue.Null;
                default:
                    return JsValue.Null;
            }
        }

        return JsValue.Null;
    }

    /// <summary>The legacy <c>fn.arguments</c> of a sloppy function: a new
    /// arguments object with the arguments of the innermost running activation
    /// of <paramref name="fn"/>. Null when it is not running, and when compiled
    /// code runs that activation, which keeps no argument array.</summary>
    internal static JsValue LegacyArguments(JsRealm realm, JsFunction fn)
    {
        foreach (var (function, kind, args) in Activations())
        {
            if (kind == ActivationKind.Function && ReferenceEquals(function, fn))
            {
                return args is null ? JsValue.Null : JsValue.Object(realm.CreateArgumentsObject(args));
            }
        }

        return JsValue.Null;
    }

    private enum ActivationKind { Function, Eval, Script }

    /// <summary>The activations on this thread, innermost first: a function
    /// body with its arguments (null for compiled code), direct eval code, or
    /// script code.</summary>
    private static IEnumerable<(JsFunction? Function, ActivationKind Kind, JsValue[]? Args)> Activations()
    {
        var jit = Jit.JitFrameStack.Current;
        var top = jit?.Depth ?? 0;
        for (var frame = t_current; frame is not null; frame = frame.Caller)
        {
            for (var i = top - 1; i >= frame.JitBase; i--)
            {
                yield return (jit!.Records[i].Function, ActivationKind.Function, null);
            }

            top = Math.Min(top, frame.JitBase);
            var function = frame.CurrentFunction;
            if (function is null)
            {
                yield return (null, ActivationKind.Script, null);
            }
            else
            {
                // Direct eval code runs with its caller as the current function.
                var kind = ReferenceEquals(frame.Chunk, function.Body) ? ActivationKind.Function : ActivationKind.Eval;
                yield return (function, kind, kind == ActivationKind.Function ? frame.Args : null);
            }
        }

        for (var i = top - 1; i >= 0; i--)
        {
            yield return (jit!.Records[i].Function, ActivationKind.Function, null);
        }
    }

    /// <summary>Adds the compiled-function records in [<paramref name="from"/>,
    /// <paramref name="to"/>), innermost first. A frame's records are those
    /// pushed after it was created and before the next inner frame.</summary>
    private static void AddJitRecords(List<(JsFunction?, JsStackFrame)> frames, Jit.JitFrameStack? jit, int from, int to)
    {
        if (jit is null)
        {
            return;
        }

        for (var i = to - 1; i >= from; i--)
        {
            var record = jit.Records[i];
            frames.Add((record.Function, StackFrameAt(record.Function.Body, record.CallIp, record.Function)));
        }
    }

    /// <summary>Appends one <c>    at name (source:line:column)</c> line per
    /// frame, each after a line break.</summary>
    internal static void AppendStackFrames(StringBuilder sb, IEnumerable<JsStackFrame> frames)
    {
        foreach (var frame in frames)
        {
            sb.AppendLine();
            sb.Append("    at ");
            sb.Append(string.IsNullOrEmpty(frame.FunctionName) ? "<anonymous>" : frame.FunctionName);
            sb.Append(" (");
            sb.Append(string.IsNullOrEmpty(frame.SourceName) ? "<unknown>" : frame.SourceName);
            if (frame.Line is { } line)
            {
                sb.Append(':');
                sb.Append(line.ToString(CultureInfo.InvariantCulture));
                if (frame.Column is { } column)
                {
                    sb.Append(':');
                    sb.Append(column.ToString(CultureInfo.InvariantCulture));
                }
            }

            sb.Append(')');
        }
    }

    private static JsStackFrame StackFrameAt(Chunk chunk, int ip, JsFunction? function)
    {
        var pos = chunk.PositionAt(ip);
        var name = function?.Name;
        return new JsStackFrame(
            string.IsNullOrEmpty(name) ? "<anonymous>" : name,
            chunk.SourcePath ?? chunk.Name ?? "<unknown>",
            pos?.Line,
            pos?.Col);
    }
}
