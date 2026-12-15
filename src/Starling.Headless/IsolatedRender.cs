// SPDX-License-Identifier: Apache-2.0
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Starling.Common;
using Starling.Common.Diagnostics;
using Starling.Ipc;

namespace Starling.Headless;

/// <summary>The program and arguments that start a render worker.</summary>
internal sealed record RenderWorkerCommand(string FileName, IReadOnlyList<string> Arguments)
{
    /// <summary>The worker command of this starling executable, run directly or through the dotnet host.</summary>
    public static RenderWorkerCommand ForThisProcess()
    {
        var process = Environment.ProcessPath
            ?? throw new InvalidOperationException("The path of the starling executable is unknown.");
        if (Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var assembly = Path.Combine(AppContext.BaseDirectory, typeof(RenderWorker).Assembly.GetName().Name + ".dll");
            return new RenderWorkerCommand(process, [assembly, RenderWorker.CommandName]);
        }

        return new RenderWorkerCommand(process, [RenderWorker.CommandName]);
    }
}

/// <summary>Limits on one isolated render job.</summary>
/// <param name="Timeout">The wall time the whole job may take, worker start included. Null for no limit.</param>
/// <param name="MemoryLimitBytes">The worker's managed heap limit. Null leaves the .NET runtime default.</param>
internal sealed record RenderIsolation(TimeSpan? Timeout, long? MemoryLimitBytes);

/// <summary>
/// Runs a render job in a new worker process, so a crash, a hang or an exhausted heap ends that process and not the
/// caller. The worker writes into a staging directory beside the output. The job's files replace the output files
/// only when the worker reports a completed render. A failed, timed-out or canceled job writes no output file.
/// This contains failures. It is not a sandbox: the worker runs with the caller's user, files and network.
/// </summary>
internal static class IsolatedRender
{
    /// <summary>How long a worker has to exit after the supervisor closes its input, before the supervisor kills it.</summary>
    internal static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Runs <paramref name="job"/> in a worker that <paramref name="command"/> starts, and calls
    /// <paramref name="rendered"/> for each output file after it publishes them all. Throws
    /// <see cref="OperationCanceledException"/> after it stops the worker when <paramref name="ct"/> is canceled.
    /// </summary>
    public static async Task<Result<RenderJobCompleted, RenderJobFailed>> RunAsync(
        RenderWorkerCommand command,
        RenderJobRequest job,
        RenderIsolation isolation,
        Func<RenderedFile, ValueTask> rendered,
        CancellationToken ct)
    {
        var output = Path.GetFullPath(job.OutputPath);
        var outputDirectory = Path.GetDirectoryName(output)!;
        var staging = Path.Combine(outputDirectory, $".starling-render-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        using var span = StarlingTelemetry.Source.StartActivity("render.isolated");
        Process? process = null;
        try
        {
            try
            {
                process = Start(command, isolation);
            }
            catch (Win32Exception ex)
            {
                return Failed($"could not start the render worker '{command.FileName}': {ex.Message}");
            }

            using var timeout = new CancellationTokenSource();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            if (isolation.Timeout is { } limit)
            {
                timeout.CancelAfter(limit);
            }

            var workerJob = job with
            {
                OutputPath = Path.Combine(staging, Path.GetFileName(output)),
                TraceParent = span?.Id,
            };
            var staged = new List<RenderedFile>();
            var conversation = ConverseAsync(process, workerJob, staged, stop.Token);
            Result<RenderJobCompleted, RenderJobFailed>? answer;
            try
            {
                answer = await conversation.WaitAsync(stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                await StopAsync(process);
                await ObserveAsync(conversation);
                ct.ThrowIfCancellationRequested();
                return Failed($"render job timed out after {FormatDuration(isolation.Timeout!.Value)}");
            }

            await StopAsync(process);
            if (answer is not { } result)
            {
                return Failed($"render worker exited with code {process.ExitCode} before it finished the job");
            }

            if (result.IsErr)
            {
                return result;
            }

            var published = Publish(staged, staging, job.OutputPath);
            if (published.IsErr)
            {
                return Failed($"render worker reported a file outside its staging directory: {published.Error}");
            }

            foreach (var file in published.Value)
            {
                await rendered(file);
            }

            return result;
        }
        finally
        {
            if (process is not null)
            {
                // An exception on the way out must not leave the worker running.
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }

                process.Dispose();
            }

            DeleteStaging(staging);
        }
    }

    private static Process Start(RenderWorkerCommand command, RenderIsolation isolation)
    {
        var info = new ProcessStartInfo(command.FileName)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var argument in command.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        // The worker must not open a second telemetry MCP server on the caller's endpoint.
        info.Environment.Remove("STARLING_HEADLESS_MCP_URL");
        if (isolation.MemoryLimitBytes is { } bytes)
        {
            info.Environment["DOTNET_GCHeapHardLimit"] = bytes.ToString("X", CultureInfo.InvariantCulture);
        }

        return Process.Start(info) ?? throw new InvalidOperationException($"Could not start the render worker '{command.FileName}'.");
    }

    // Adds each file the worker reports to staged. Null when the worker exits or closes its output before it answers.
    private static async Task<Result<RenderJobCompleted, RenderJobFailed>?> ConverseAsync(
        Process process, RenderJobRequest job, List<RenderedFile> staged, CancellationToken ct)
    {
        var input = process.StandardInput.BaseStream;
        var output = process.StandardOutput.BaseStream;
        try
        {
            await IpcFraming.WriteAsync(input, IpcFraming.CreateEnvelope(1, null, IpcMessageKind.Hello, new HelloRequest("starling")), ct);
            var ack = await IpcFraming.ReadAsync(output, ct);
            if (ack is null)
            {
                return null;
            }

            if (ack.Kind != IpcMessageKind.HelloAck || !ack.ReadPayload<HelloAck>().Capabilities.Contains(RenderJobKind.Run))
            {
                return Failed($"render worker answered the hello with '{ack.Kind}'");
            }

            await IpcFraming.WriteAsync(input, IpcFraming.CreateEnvelope(2, null, RenderJobKind.Run, job), ct);
            while (await IpcFraming.ReadAsync(output, ct) is { } answer)
            {
                switch (answer.Kind)
                {
                    case RenderJobKind.File:
                        staged.Add(answer.ReadPayload<RenderedFile>());
                        break;
                    case RenderJobKind.Completed:
                        return Result<RenderJobCompleted, RenderJobFailed>.Ok(answer.ReadPayload<RenderJobCompleted>());
                    case RenderJobKind.Failed:
                        return Result<RenderJobCompleted, RenderJobFailed>.Err(answer.ReadPayload<RenderJobFailed>());
                    default:
                        return Failed($"render worker answered the job with '{answer.Kind}'");
                }
            }

            return null;
        }
        catch (IOException)
        {
            // A worker that exits while the supervisor writes breaks the pipe.
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException)
        {
            return Failed($"render worker sent an invalid message: {ex.Message}");
        }
    }

    /// <summary>Closes the worker's input, which cancels a running job, then kills the worker if it does not exit.</summary>
    private static async Task StopAsync(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
        }

        try
        {
            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(ExitGrace, CancellationToken.None);
        }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }

    // The conversation ends once the worker is gone. Its result no longer matters, but its exception must not go
    // unobserved.
    private static async Task ObserveAsync(Task conversation)
    {
        try
        {
            await conversation;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    // Moves each staged file to the output directory. Fails, and moves nothing, when the worker reported a file outside
    // its staging directory.
    private static Result<RenderedFile[], string> Publish(List<RenderedFile> staged, string staging, string outputPath)
    {
        var directory = Path.GetDirectoryName(outputPath);
        var published = new RenderedFile[staged.Count];
        for (var i = 0; i < published.Length; i++)
        {
            var file = staged[i];
            var path = Path.GetFullPath(file.Path);
            if (!string.Equals(Path.GetDirectoryName(path), staging, StringComparison.Ordinal) || !File.Exists(path))
            {
                return Result<RenderedFile[], string>.Err(file.Path);
            }

            published[i] = file with { Path = string.IsNullOrEmpty(directory) ? Path.GetFileName(path) : Path.Combine(directory, Path.GetFileName(path)) };
        }

        for (var i = 0; i < published.Length; i++)
        {
            File.Move(Path.GetFullPath(staged[i].Path), published[i].Path, overwrite: true);
        }

        return Result<RenderedFile[], string>.Ok(published);
    }

    private static void DeleteStaging(string staging)
    {
        try
        {
            Directory.Delete(staging, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file the worker still holds open on Windows can keep the directory; it holds no output.
        }
    }

    private static Result<RenderJobCompleted, RenderJobFailed> Failed(string message) =>
        Result<RenderJobCompleted, RenderJobFailed>.Err(new RenderJobFailed(message));

    private static string FormatDuration(TimeSpan duration) =>
        duration.TotalSeconds >= 1 && duration.Milliseconds == 0
            ? $"{duration.TotalSeconds.ToString(CultureInfo.InvariantCulture)}s"
            : $"{duration.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)}ms";
}
