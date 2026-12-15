// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Starling.Common;
using Starling.Common.Diagnostics;
using Starling.Engine;
using Starling.Ipc;

namespace Starling.Headless;

/// <summary>
/// The worker side of an isolated render: reads one <see cref="RenderJobRequest"/> from stdin, renders it and writes
/// the answer to stdout. See <see cref="RenderJobKind"/> for the exchange.
/// </summary>
internal static class RenderWorker
{
    public const string CommandName = "render-worker";

    /// <summary>The worker's name in its hello answer and its telemetry service name.</summary>
    public const string ServerName = "starling-render-worker";

    /// <summary>Exits with 0 after it answers the job, 1 on a protocol error and 130 when canceled.</summary>
    public static async Task<int> RunAsync(ILoggerFactory loggerFactory, CancellationToken ct)
    {
        var input = Console.OpenStandardInput();
        var output = Console.OpenStandardOutput();

        // Stdout carries frames, so a stray write from any module goes to stderr instead.
        Console.SetOut(Console.Error);

        var hello = await IpcFraming.ReadAsync(input, ct);
        if (hello is null)
        {
            // The supervisor stopped before the job started.
            return Program.ExitCanceled;
        }

        if (hello.Kind != IpcMessageKind.Hello)
        {
            await Console.Error.WriteLineAsync("error: render worker expected a hello message.");
            return 1;
        }

        await IpcFraming.WriteAsync(
            output,
            IpcFraming.CreateEnvelope(hello.MessageId, null, IpcMessageKind.HelloAck, new HelloAck(ServerName, IpcProtocol.Version, [RenderJobKind.Run])),
            ct);

        var request = await IpcFraming.ReadAsync(input, ct);
        if (request is not { Kind: RenderJobKind.Run })
        {
            // The supervisor closes stdin without a job when it stops before the job starts.
            return request is null ? Program.ExitCanceled : 1;
        }

        var renderJob = request.ReadPayload<RenderJobRequest>();
        using var span = ActivityContext.TryParse(renderJob.TraceParent, null, out var parent)
            ? StarlingTelemetry.Source.StartActivity("render.worker", ActivityKind.Internal, parent)
            : StarlingTelemetry.Source.StartActivity("render.worker");
        using var job = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = CancelAtEndOfInputAsync(input, job);
        Result<RenderJobCompleted, RenderJobFailed> result;
        try
        {
            result = await RenderJob.RunAsync(
                new StarlingEngine(loggerFactory: loggerFactory),
                renderJob,
                file => IpcFraming.WriteAsync(output, IpcFraming.CreateEnvelope(request.MessageId, null, RenderJobKind.File, file), job.Token),
                job.Token);
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested)
        {
            return Program.ExitCanceled;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync(ex.ToString());
            result = Result<RenderJobCompleted, RenderJobFailed>.Err(new RenderJobFailed(ex.Message));
        }

        var answer = result.Match(
            completed => IpcFraming.CreateEnvelope(request.MessageId, null, RenderJobKind.Completed, completed),
            failed => IpcFraming.CreateEnvelope(request.MessageId, null, RenderJobKind.Failed, failed));
        await IpcFraming.WriteAsync(output, answer, CancellationToken.None);
        return 0;
    }

    // The supervisor sends nothing after the job, so any read that returns ends the job: the supervisor stopped it or
    // exited.
    private static async Task CancelAtEndOfInputAsync(Stream input, CancellationTokenSource job)
    {
        var buffer = new byte[1];
        try
        {
            await input.ReadAtLeastAsync(buffer, 1, throwOnEndOfStream: false, job.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (IOException)
        {
        }

        try
        {
            await job.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // The job already answered.
            return;
        }

        // A supervisor that died cannot kill this worker, so a job that ignores cancellation must not outlive it.
        await Task.Delay(IsolatedRender.ExitGrace, CancellationToken.None);
        Environment.Exit(Program.ExitCanceled);
    }
}
