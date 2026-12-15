// SPDX-License-Identifier: Apache-2.0

namespace Starling.Ipc;

/// <summary>
/// Messages between a supervisor and a render worker process. One worker runs one job: the supervisor sends
/// <see cref="IpcMessageKind.Hello"/>, then <see cref="Run"/>. The worker answers the hello with
/// <see cref="IpcMessageKind.HelloAck"/>, which lists <see cref="Run"/> as a capability. It answers the job with
/// exactly one of <see cref="Completed"/> or <see cref="Failed"/> and exits. The end of the worker's input before
/// its answer cancels the job.
/// </summary>
public static class RenderJobKind
{
    public const string Run = "renderJob";
    public const string Completed = "renderJobCompleted";
    public const string Failed = "renderJobFailed";
}

public sealed record RenderJobRequest
{
    public required string Url { get; init; }

    /// <summary>The PNG file to write. With more than one frame, each frame number goes before the extension.</summary>
    public required string OutputPath { get; init; }

    /// <summary>The viewport width in CSS px.</summary>
    public required int Width { get; init; }

    /// <summary>The viewport height in CSS px.</summary>
    public required int Height { get; init; }

    /// <summary>The default font size in CSS px.</summary>
    public required float FontSize { get; init; }

    public required int Frames { get; init; }

    /// <summary>The time between frames, in milliseconds.</summary>
    public required long FrameStepMs { get; init; }

    /// <summary>Lets a local page read the files in its own directory and below.</summary>
    public required bool AllowLocalFiles { get; init; }

    /// <summary>Prints the box tree to the worker's stderr.</summary>
    public required bool DumpLayout { get; init; }

    /// <summary>
    /// The supervisor's span as a W3C Trace Context <c>traceparent</c> value, which parents the worker's spans.
    /// Null when the supervisor records no trace.
    /// </summary>
    public string? TraceParent { get; init; }
}

/// <summary>A PNG file that a job wrote.</summary>
/// <param name="Path">The file.</param>
/// <param name="Width">The image width in device pixels.</param>
/// <param name="Height">The image height in device pixels.</param>
/// <param name="TimeMs">The page time of the frame, in milliseconds.</param>
public sealed record RenderedFile(string Path, int Width, int Height, long TimeMs);

/// <summary>The render finished and wrote every file.</summary>
/// <param name="Files">One file per frame, in frame order.</param>
/// <param name="HttpStatus">The status of the top-level response, or null for a page without one, such as a file.</param>
public sealed record RenderJobCompleted(RenderedFile[] Files, int? HttpStatus);

/// <summary>The render failed. Files that the worker wrote before the failure are not listed.</summary>
public sealed record RenderJobFailed(string Message);
