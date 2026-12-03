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
        for (var frame = t_current; frame is not null; frame = frame.Caller)
        {
            frames.Add((frame.CurrentFunction, StackFrameAt(frame.Chunk, frame.Ip, frame.CurrentFunction)));
        }

        return frames;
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
