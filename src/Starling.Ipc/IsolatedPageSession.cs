// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Starling.Ipc;

/// <summary>The program and arguments that start a page worker, such as <c>starling page-worker</c>.</summary>
public sealed record PageWorkerCommand(string FileName, IReadOnlyList<string> Arguments)
{
    /// <summary>The worker's managed heap limit in bytes, set through <c>DOTNET_GCHeapHardLimit</c>. Null leaves the
    /// .NET runtime default.</summary>
    public long? HeapHardLimitBytes { get; init; }
}

// Every instance needs a code, so the standard parameterless and message-only constructors do not apply.
#pragma warning disable RCS1194

/// <summary>A request to a page worker failed, or the worker is gone.</summary>
public sealed class IsolatedPageException(string code, string message) : Exception(message)
{
    /// <summary>A <see cref="PageWorkerErrorCode"/> value.</summary>
    public string Code { get; } = code;

    /// <summary>With <see cref="PageWorkerErrorCode.CrossSite"/>, the navigation to load in a worker bound to its
    /// site. Null for other codes, and for a URL no other worker could load, such as a <c>data:</c> URL.</summary>
    public PageCrossSiteNavigation? CrossSite { get; init; }
}
#pragma warning restore RCS1194

/// <summary>A presented frame.</summary>
/// <param name="Width">The width in device pixels.</param>
/// <param name="Height">The height in device pixels.</param>
/// <param name="Rgba">The pixels, 4 bytes each, row by row from the top left. The caller owns the array.</param>
public sealed record IsolatedPageFrame(int Width, int Height, byte[] Rgba);

/// <summary>
/// A live page in its own worker process. A crash in the page ends only that process, and the host's calls then
/// throw <see cref="IsolatedPageException"/> with <see cref="PageWorkerErrorCode.WorkerExited"/>. A hang stays in the
/// worker until the host disposes the session.
/// The worker is not a sandbox: it runs as the host's user, with the same file and network access.
/// </summary>
/// <remarks>
/// The worker runs requests one at a time in call order. Canceling a call's token throws
/// <see cref="OperationCanceledException"/> at once and asks the worker to cancel that request. Work that ignores
/// cancellation, such as one long native call in page script, delays the calls after it until it ends; dispose the
/// session to end the worker instead.
/// </remarks>
public sealed class IsolatedPageSession : IAsyncDisposable
{
    /// <summary>How long a worker has to exit after its input closes, before the session or the worker itself ends it.</summary>
    public static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(2);

    private readonly Process _process;
    private readonly Stream _input;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<Answer>> _pending = new();
    private readonly Task _reader;
    private long _lastMessageId;
    private volatile bool _workerGone;
    private int _disposed;

    private IsolatedPageSession(Process process)
    {
        _process = process;
        _input = process.StandardInput.BaseStream;
        _reader = ReadAnswersAsync(process.StandardOutput.BaseStream);
    }

    /// <summary>Starts a worker with no page loaded.</summary>
    /// <exception cref="IsolatedPageException">The worker did not start or did not complete the handshake.</exception>
    public static async Task<IsolatedPageSession> StartAsync(PageWorkerCommand command, PageStartRequest options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(options);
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

        // The worker must not open a second telemetry MCP server on the host's endpoint.
        info.Environment.Remove("STARLING_HEADLESS_MCP_URL");
        if (command.HeapHardLimitBytes is { } bytes)
        {
            info.Environment["DOTNET_GCHeapHardLimit"] = bytes.ToString("X", CultureInfo.InvariantCulture);
        }

        Process process;
        try
        {
            process = Process.Start(info)
                ?? throw new IsolatedPageException(PageWorkerErrorCode.WorkerExited, $"could not start the page worker '{command.FileName}'");
        }
        catch (Win32Exception ex)
        {
            throw new IsolatedPageException(PageWorkerErrorCode.WorkerExited, $"could not start the page worker '{command.FileName}': {ex.Message}");
        }

        var session = new IsolatedPageSession(process);
        try
        {
            var ack = await session.SendAsync(IpcMessageKind.Hello, new HelloRequest("starling"), ct).ConfigureAwait(false);
            var capabilities = ack.Envelope.Kind == IpcMessageKind.HelloAck ? ack.Envelope.ReadPayload<HelloAck>().Capabilities : [];
            if (!capabilities.Contains(PageWorkerKind.Start))
            {
                throw new IsolatedPageException(PageWorkerErrorCode.Failed, $"page worker answered the hello with '{ack.Envelope.Kind}'");
            }

            if (options.BlockCrossSiteFrames is true && !capabilities.Contains(PageWorkerKind.FrameSiteCapability))
            {
                throw new IsolatedPageException(PageWorkerErrorCode.Failed, "The page worker cannot block cross-site frames.");
            }

            await session.SendAsync(PageWorkerKind.Start, options, ct).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Loads <paramref name="url"/> and returns once its document commits at its first frame.</summary>
    /// <exception cref="IsolatedPageException">With <see cref="PageWorkerErrorCode.NavigationFailed"/> when the page
    /// did not load, or <see cref="PageWorkerErrorCode.CrossSite"/> when it is outside the worker's
    /// <see cref="PageStartRequest.SiteUrl"/> site. The previous page stays.</exception>
    public Task<IsolatedPageState> NavigateAsync(string url, CancellationToken ct) =>
        StateAsync(PageWorkerKind.Navigate, new PageNavigateRequest(url), ct);

    /// <summary>Goes back one session history entry.</summary>
    /// <exception cref="IsolatedPageException">With <see cref="PageWorkerErrorCode.NavigationFailed"/> when the entry
    /// did not load.</exception>
    public Task<IsolatedPageState> BackAsync(CancellationToken ct) => StateAsync(PageWorkerKind.Back, new PageEmpty(), ct);

    /// <summary>Goes forward one session history entry.</summary>
    /// <exception cref="IsolatedPageException">With <see cref="PageWorkerErrorCode.NavigationFailed"/> when the entry
    /// did not load.</exception>
    public Task<IsolatedPageState> ForwardAsync(CancellationToken ct) => StateAsync(PageWorkerKind.Forward, new PageEmpty(), ct);

    /// <summary>Loads a navigation that a worker bound to another site handed off. A GET loads its URL as
    /// <see cref="NavigateAsync"/> does. A form POST sends its body with the submitter's origin and referrer, and its
    /// entry is a POST result. Pass only a handoff a worker returned.</summary>
    /// <exception cref="IsolatedPageException">With <see cref="PageWorkerErrorCode.NavigationFailed"/> or
    /// <see cref="PageWorkerErrorCode.CrossSite"/> as for <see cref="NavigateAsync"/>, or
    /// <see cref="PageWorkerErrorCode.Failed"/> for a malformed form.</exception>
    public Task<IsolatedPageState> FollowCrossSiteAsync(PageCrossSiteNavigation navigation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        return StateAsync(PageWorkerKind.FollowCrossSite, navigation, ct);
    }

    /// <summary>Loads the current entry again. An entry that came from a POST sends the POST again.</summary>
    /// <exception cref="IsolatedPageException">With <see cref="PageWorkerErrorCode.NavigationFailed"/> when the entry
    /// did not load.</exception>
    public Task<IsolatedPageState> ReloadAsync(CancellationToken ct) => StateAsync(PageWorkerKind.Reload, new PageEmpty(), ct);

    /// <summary>Runs one rendering opportunity of the page at the worker's wall clock.</summary>
    public Task<IsolatedPageState> AdvanceAsync(CancellationToken ct) => StateAsync(PageWorkerKind.Advance, new PageEmpty(), ct);

    /// <summary>The page's state without running it.</summary>
    public Task<IsolatedPageState> GetStateAsync(CancellationToken ct) => StateAsync(PageWorkerKind.GetState, new PageEmpty(), ct);

    /// <summary>Sets the viewport and lays the page out again.</summary>
    /// <param name="width">The viewport width in CSS px.</param>
    /// <param name="height">The viewport height in CSS px.</param>
    /// <param name="ct">Cancels the request.</param>
    public Task<IsolatedPageState> ResizeAsync(int width, int height, CancellationToken ct) =>
        StateAsync(PageWorkerKind.Resize, new PageResizeRequest(width, height), ct);

    /// <summary>Sets device pixels per CSS pixel. Frames grow with the scale; layout and input stay in CSS px. The
    /// page sees the new <c>devicePixelRatio</c>.</summary>
    public Task<IsolatedPageState> SetDeviceScaleAsync(double scale, CancellationToken ct) =>
        StateAsync(PageWorkerKind.SetDeviceScale, new PageScaleRequest(scale), ct);

    /// <summary>Shows or hides the page. The page's <c>document.visibilityState</c> follows, and a change fires
    /// <c>visibilitychange</c>. A hidden page keeps running.</summary>
    public Task<IsolatedPageState> SetVisibilityAsync(bool visible, CancellationToken ct) =>
        StateAsync(PageWorkerKind.SetVisibility, new PageVisibilityRequest(visible), ct);

    /// <summary>Tells the page whether the host's view holds system focus. <c>document.hasFocus()</c> follows, and a
    /// change fires <c>focus</c> or <c>blur</c> at the window and the focused element. Pages start focused. Before the
    /// first navigation it sets the state the first page loads with.</summary>
    public Task<IsolatedPageState> SetFocusAsync(bool focused, CancellationToken ct) =>
        StateAsync(PageWorkerKind.SetFocus, new PageFocusRequest(focused), ct);

    /// <summary>The current frame when it changed since the last frame this method or <see cref="PresentAsync"/>
    /// returned, otherwise null.</summary>
    public Task<IsolatedPageFrame?> PresentIfChangedAsync(CancellationToken ct) => PresentFrameAsync(PageWorkerKind.Present, ct);

    /// <summary>The current frame, changed or not. Call it once a page is loaded.</summary>
    public async Task<IsolatedPageFrame> PresentAsync(CancellationToken ct) =>
        await PresentFrameAsync(PageWorkerKind.PresentAlways, ct).ConfigureAwait(false)
        ?? throw new IsolatedPageException(PageWorkerErrorCode.WorkerExited, "page worker answered without a frame");

    private async Task<IsolatedPageFrame?> PresentFrameAsync(string kind, CancellationToken ct)
    {
        var answer = await SendAsync(kind, new PageEmpty(), ct).ConfigureAwait(false);
        return answer.Envelope.Kind switch
        {
            PageWorkerKind.FrameUnchanged => null,
            PageWorkerKind.Frame when answer.Bytes is { } pixels => answer.Envelope.ReadPayload<PageFrame>() is var frame
                ? new IsolatedPageFrame(frame.Width, frame.Height, pixels)
                : null,
            var other => throw Unexpected(other),
        };
    }

    /// <summary>Reads the next interleaved samples of the page mix at <paramref name="sampleRate"/> frames per
    /// second. Supply whole frames, up to <see cref="PageAudioBlock.MaxSamples"/> samples. Reads queue behind
    /// other page operations, so buffer the result outside the audio device callback.</summary>
    public async Task ReadAudioAsync(Memory<float> destination, int sampleRate, int channels, CancellationToken ct)
    {
        var block = new PageAudioBlock(destination.Length, sampleRate, channels);
        if (!block.IsValid)
        {
            throw new ArgumentException("Use a positive sample rate and channel count and a nonempty block of whole frames up to 65536 samples.");
        }

        var answer = await SendAsync(PageWorkerKind.ReadAudio, block, ct).ConfigureAwait(false);
        if (answer.Envelope.Kind != PageWorkerKind.Audio || answer.Envelope.ReadPayload<PageAudioBlock>() != block || answer.Bytes is null)
        {
            throw Unexpected(answer.Envelope.Kind);
        }

        MemoryMarshal.Cast<byte, float>(answer.Bytes.AsSpan()).CopyTo(destination.Span);
    }

    /// <summary>Moves the pointer to a viewport point in CSS px.</summary>
    public Task<IsolatedPageState> MoveAsync(double x, double y, CancellationToken ct) =>
        StateAsync(PageWorkerKind.PointerMove, new PagePointRequest(x, y), ct);

    /// <summary>Presses a button at a viewport point in CSS px. The button stays held until a release.</summary>
    public Task<IsolatedPageState> MouseDownAsync(double x, double y, PageMouseButton button, PageKeyModifiers modifiers, CancellationToken ct) =>
        StateAsync(PageWorkerKind.PointerDown, new PageButtonRequest(x, y, button, modifiers), ct);

    /// <summary>Releases a button at a viewport point in CSS px, which can click.</summary>
    /// <exception cref="IsolatedPageException">With <see cref="PageWorkerErrorCode.NavigationFailed"/> when a
    /// navigation the release started did not load.</exception>
    public Task<IsolatedPageState> MouseUpAsync(double x, double y, PageMouseButton button, PageKeyModifiers modifiers, CancellationToken ct) =>
        StateAsync(PageWorkerKind.PointerUp, new PageButtonRequest(x, y, button, modifiers), ct);

    /// <summary>Clicks the primary button at a viewport point in CSS px.</summary>
    /// <exception cref="IsolatedPageException">With <see cref="PageWorkerErrorCode.NavigationFailed"/> when a
    /// navigation the click started did not load.</exception>
    public Task<IsolatedPageState> ClickAsync(double x, double y, CancellationToken ct) =>
        StateAsync(PageWorkerKind.Click, new PagePointRequest(x, y), ct);

    /// <summary>Scrolls with the wheel at a viewport point. The point and deltas are in CSS px.</summary>
    public Task<IsolatedPageState> ScrollAsync(double x, double y, double deltaX, double deltaY, CancellationToken ct) =>
        StateAsync(PageWorkerKind.Scroll, new PageScrollRequest(x, y, deltaX, deltaY), ct);

    /// <summary>Types text into the focused text control or editing host.</summary>
    public Task<IsolatedPageState> TypeTextAsync(string text, CancellationToken ct) =>
        StateAsync(PageWorkerKind.TypeText, new PageTextRequest(text), ct);

    /// <summary>Presses and releases a key, given as a UI Events key value such as <c>Enter</c>.</summary>
    public Task<IsolatedPageState> PressKeyAsync(string key, PageKeyModifiers modifiers, CancellationToken ct) =>
        StateAsync(PageWorkerKind.PressKey, new PageKeyRequest(key, modifiers), ct);

    /// <summary>Replaces the input method's composed text, starting a composition in the focused text control or
    /// editing host when none is in progress.</summary>
    public Task<IsolatedPageState> UpdateCompositionAsync(string text, CancellationToken ct) =>
        StateAsync(PageWorkerKind.CompositionUpdate, new PageTextRequest(text), ct);

    /// <summary>Ends the composition with <paramref name="text"/> as the final text.</summary>
    public Task<IsolatedPageState> CommitCompositionAsync(string text, CancellationToken ct) =>
        StateAsync(PageWorkerKind.CompositionCommit, new PageTextRequest(text), ct);

    /// <summary>Ends the composition and removes the composed text.</summary>
    public Task<IsolatedPageState> CancelCompositionAsync(CancellationToken ct) =>
        StateAsync(PageWorkerKind.CompositionCancel, new PageEmpty(), ct);

    /// <summary>Closes the worker's input, which cancels its requests, and kills the worker if it has not exited
    /// after <see cref="ExitGrace"/>.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _writeGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            _input.Dispose();
        }
        catch (IOException)
        {
            // The worker already exited.
        }
        finally
        {
            _writeGate.Release();
        }

        try
        {
            await _process.WaitForExitAsync(CancellationToken.None).WaitAsync(ExitGrace, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        await _reader.ConfigureAwait(false);
        _process.Dispose();
    }

    private async Task<IsolatedPageState> StateAsync<TPayload>(string kind, TPayload payload, CancellationToken ct)
    {
        var answer = await SendAsync(kind, payload, ct).ConfigureAwait(false);
        return answer.Envelope.Kind == PageWorkerKind.State
            ? answer.Envelope.ReadPayload<IsolatedPageState>()
            : throw Unexpected(answer.Envelope.Kind);
    }

    private async Task<Answer> SendAsync<TPayload>(string kind, TPayload payload, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ct.ThrowIfCancellationRequested();
        var id = Interlocked.Increment(ref _lastMessageId);
        var pending = new TaskCompletionSource<Answer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = pending;

        // The reader marks the worker gone before it fails the pending answers, so one of the two sees this one.
        if (_workerGone && _pending.TryRemove(id, out _))
        {
            throw WorkerExited();
        }

        if (!await TryWriteAsync(IpcFraming.CreateEnvelope(id, null, kind, payload)).ConfigureAwait(false))
        {
            _pending.TryRemove(id, out _);
            throw WorkerExited();
        }

        Answer answer;
        try
        {
            answer = await pending.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A late answer finds no pending entry and is dropped.
            _pending.TryRemove(id, out _);
            await TryWriteAsync(IpcFraming.CreateEnvelope(Interlocked.Increment(ref _lastMessageId), null, PageWorkerKind.Cancel, new PageCancelRequest(id)))
                .ConfigureAwait(false);
            throw;
        }

        if (answer.Envelope.Kind == IpcMessageKind.Error)
        {
            var error = answer.Envelope.ReadPayload<IpcError>();
            throw new IsolatedPageException(error.Code, error.Message)
            {
                // A cross-site error's detail is the handoff as JSON.
                CrossSite = error is { Code: PageWorkerErrorCode.CrossSite, Detail: { } detail }
                    ? JsonSerializer.Deserialize(detail, IpcJsonContext.Default.PageCrossSiteNavigation)
                    : null,
            };
        }

        return answer;
    }

    // False when the worker's input is closed.
    private async Task<bool> TryWriteAsync(IpcEnvelope envelope)
    {
        await _writeGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            // A canceled write could leave half a frame, so writes always finish.
            await IpcFraming.WriteAsync(_input, envelope, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task ReadAnswersAsync(Stream output)
    {
        try
        {
            while (await IpcFraming.ReadAsync(output, CancellationToken.None).ConfigureAwait(false) is { } envelope)
            {
                byte[]? bytes = null;
                if (envelope.Kind == PageWorkerKind.Frame)
                {
                    var frame = envelope.ReadPayload<PageFrame>();
                    if (frame.Width <= 0 || frame.Height <= 0 || frame.ByteCount != (long)frame.Width * frame.Height * 4)
                    {
                        throw new InvalidDataException($"Invalid page frame {frame.Width}x{frame.Height} with {frame.ByteCount} bytes.");
                    }

                    bytes = GC.AllocateUninitializedArray<byte>(frame.ByteCount);
                }
                else if (envelope.Kind == PageWorkerKind.Audio)
                {
                    var block = envelope.ReadPayload<PageAudioBlock>();
                    if (!block.IsValid)
                    {
                        throw new InvalidDataException("Invalid page audio block.");
                    }

                    bytes = GC.AllocateUninitializedArray<byte>(block.SampleCount * sizeof(float));
                }

                if (bytes is not null)
                {
                    await output.ReadExactlyAsync(bytes, CancellationToken.None).ConfigureAwait(false);
                }

                if (_pending.TryRemove(envelope.MessageId, out var pending))
                {
                    pending.TrySetResult(new Answer(envelope, bytes));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or InvalidOperationException or ObjectDisposedException)
        {
            // The worker exited or broke the protocol. Either way it can answer nothing more.
        }
        finally
        {
            _workerGone = true;
            foreach (var id in _pending.Keys)
            {
                if (_pending.TryRemove(id, out var pending))
                {
                    pending.TrySetException(WorkerExited());
                }
            }
        }
    }

    private static IsolatedPageException WorkerExited() =>
        new(PageWorkerErrorCode.WorkerExited, "the page worker exited");

    private static IsolatedPageException Unexpected(string kind) =>
        new(PageWorkerErrorCode.Failed, $"page worker answered with '{kind}'");

    private sealed record Answer(IpcEnvelope Envelope, byte[]? Bytes);
}
