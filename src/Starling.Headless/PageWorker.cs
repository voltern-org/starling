// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Starling.Common;
using Starling.Common.Image;
using Starling.Engine;
using Starling.Ipc;
using Starling.Net;
using Starling.Net.Fetch;
using Starling.Net.WebRtc;
using Starling.Url;

namespace Starling.Headless;

/// <summary>
/// The worker side of <see cref="IsolatedPageSession"/>: one <see cref="PageSession"/> driven by requests on stdin,
/// with answers on stdout. See <see cref="PageWorkerKind"/> for the exchange.
/// </summary>
internal static class PageWorker
{
    public const string CommandName = "page-worker";

    /// <summary>The worker's name in its hello answer and its telemetry service name.</summary>
    public const string ServerName = "starling-page-worker";

    /// <summary>Exits with 0 when its input ends, 1 on a protocol error and 130 when stopped before it starts.</summary>
    public static async Task<int> RunAsync(ILoggerFactory loggerFactory, CancellationToken ct)
    {
        var input = Console.OpenStandardInput();
        var output = Console.OpenStandardOutput();

        // Stdout carries frames, so a stray write from any module goes to stderr instead.
        Console.SetOut(Console.Error);

        var hello = await IpcFraming.ReadAsync(input, ct);
        if (hello is null)
        {
            // The host stopped before the session started.
            return Program.ExitCanceled;
        }

        if (hello.Kind != IpcMessageKind.Hello)
        {
            await Console.Error.WriteLineAsync("error: page worker expected a hello message.");
            return 1;
        }

        await IpcFraming.WriteAsync(
            output,
            IpcFraming.CreateEnvelope(hello.MessageId, null, IpcMessageKind.HelloAck,
                new HelloAck(ServerName, IpcProtocol.Version, [PageWorkerKind.Start, PageWorkerKind.FrameSiteCapability])),
            ct);

        var start = await IpcFraming.ReadAsync(input, ct);
        if (start is not { Kind: PageWorkerKind.Start })
        {
            return start is null ? Program.ExitCanceled : 1;
        }

        var options = start.ReadPayload<PageStartRequest>();
        Site? site = null;
        if (options.SiteUrl is { } siteUrl)
        {
            site = UrlParser.Parse(siteUrl) is { IsOk: true } parsed ? Site.Of(Origin.Of(parsed.Value)) : null;
            if (site is null)
            {
                await ErrorAsync(output, start, PageWorkerErrorCode.Failed, $"'{siteUrl}' has no site.");
                return 1;
            }
        }

        if (options.BlockCrossSiteFrames is true && site is null)
        {
            await ErrorAsync(output, start, PageWorkerErrorCode.Failed, "Blocking cross-site frames requires a site URL.");
            return 1;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var renderOptions = new RenderOptions(new ViewportSize(options.Width, options.Height), options.FontSize)
        {
            WebRtc = options.AllowWebRtc is true ? WebRtcNetworkAccess.Allowed : WebRtcNetworkAccess.Denied,
            TopLevelSite = site,
            FrameSite = options.BlockCrossSiteFrames is true ? site : null,
        };
        await using var session = new PageSession(renderOptions, loggerFactory);
        using var frames = session.CreateBitmapOutput(static (_, _) => ValueTask.FromResult(true));
        await IpcFraming.WriteAsync(output, IpcFraming.CreateEnvelope(start.MessageId, null, PageWorkerKind.Started, new PageEmpty()), ct);

        var queue = Channel.CreateUnbounded<IpcEnvelope>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var running = new ConcurrentDictionary<long, CancellationTokenSource>();
        var serving = ServeAsync(session, frames, output, queue.Reader, running);
        try
        {
            while (await IpcFraming.ReadAsync(input, CancellationToken.None) is { } message)
            {
                if (message.Kind == PageWorkerKind.Cancel)
                {
                    if (running.TryGetValue(message.ReadPayload<PageCancelRequest>().RequestId, out var request))
                    {
                        await request.CancelAsync();
                    }

                    continue;
                }

                running[message.MessageId] = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                queue.Writer.TryWrite(message);
            }
        }
        catch (IOException)
        {
            // The host exited.
        }

        queue.Writer.TryComplete();
        await lifetime.CancelAsync();

        // A host that died cannot kill this worker, so a request that ignores cancellation must not outlive it.
        try
        {
            await serving.WaitAsync(IsolatedPageSession.ExitGrace, CancellationToken.None);
        }
        catch (TimeoutException)
        {
            Environment.Exit(Program.ExitCanceled);
        }

        return 0;
    }

    // Runs the queued requests one at a time and writes each answer. Only this loop writes to the output after the
    // session starts.
    private static async Task ServeAsync(
        PageSession session,
        IFrameOutput<BitmapView> frames,
        Stream output,
        ChannelReader<IpcEnvelope> queue,
        ConcurrentDictionary<long, CancellationTokenSource> running)
    {
        await foreach (var request in queue.ReadAllAsync(CancellationToken.None))
        {
            var cancel = running[request.MessageId];
            try
            {
                await AnswerAsync(session, frames, output, request, cancel.Token);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                await ErrorAsync(output, request, PageWorkerErrorCode.Canceled, "The request was canceled.");
            }
            catch (IOException)
            {
                // The host stopped reading. The input loop ends the worker.
                return;
            }
            catch (Exception ex)
            {
                await ErrorAsync(output, request, PageWorkerErrorCode.Failed, ex.Message);
            }
            finally
            {
                running.TryRemove(request.MessageId, out _);
                cancel.Dispose();
            }
        }
    }

    private static async Task AnswerAsync(
        PageSession session, IFrameOutput<BitmapView> frames, Stream output, IpcEnvelope request, CancellationToken ct)
    {
        switch (request.Kind)
        {
            case PageWorkerKind.Navigate:
                await NavigatedAsync(output, request, await session.NavigateAsync(request.ReadPayload<PageNavigateRequest>().Url, ct));
                break;
            case PageWorkerKind.Back:
                await NavigatedAsync(output, request, await session.BackAsync(ct));
                break;
            case PageWorkerKind.Forward:
                await NavigatedAsync(output, request, await session.ForwardAsync(ct));
                break;
            case PageWorkerKind.FollowCrossSite:
                await NavigatedAsync(output, request, await session.FollowCrossSiteAsync(FromIpc(request.ReadPayload<PageCrossSiteNavigation>()), ct));
                break;
            case PageWorkerKind.Reload:
                await NavigatedAsync(output, request, await session.ReloadAsync(ct));
                break;
            case PageWorkerKind.SetDeviceScale:
                await StateAsync(output, request, await session.SetDeviceScaleAsync(request.ReadPayload<PageScaleRequest>().Scale, ct));
                break;
            case PageWorkerKind.CompositionUpdate:
                await StateAsync(output, request, await session.UpdateCompositionAsync(request.ReadPayload<PageTextRequest>().Text, ct));
                break;
            case PageWorkerKind.CompositionCommit:
                await StateAsync(output, request, await session.CommitCompositionAsync(request.ReadPayload<PageTextRequest>().Text, ct));
                break;
            case PageWorkerKind.CompositionCancel:
                await StateAsync(output, request, await session.CancelCompositionAsync(ct));
                break;
            case PageWorkerKind.Advance:
                await StateAsync(output, request, await session.AdvanceAsync(ct));
                break;
            case PageWorkerKind.GetState:
                await StateAsync(output, request, await session.GetStateAsync(ct));
                break;
            case PageWorkerKind.Resize:
                var size = request.ReadPayload<PageResizeRequest>();
                await StateAsync(output, request, await session.ResizeAsync(new ViewportSize(size.Width, size.Height), ct));
                break;
            case PageWorkerKind.Present:
                await PresentAsync(frames, output, request, always: false, ct);
                break;
            case PageWorkerKind.SetFocus:
                var focused = request.ReadPayload<PageFocusRequest>().Focused;
                await StateAsync(output, request, await session.SetFocusAsync(focused ? PageFocus.Focused : PageFocus.Unfocused, ct));
                break;
            case PageWorkerKind.SetVisibility:
                var visible = request.ReadPayload<PageVisibilityRequest>().Visible;
                await StateAsync(output, request, await session.SetVisibilityAsync(visible ? PageVisibility.Visible : PageVisibility.Hidden, ct));
                break;
            case PageWorkerKind.PresentAlways:
                await PresentAsync(frames, output, request, always: true, ct);
                break;
            case PageWorkerKind.ReadAudio:
                ct.ThrowIfCancellationRequested();
                var block = request.ReadPayload<PageAudioBlock>();
                if (!block.IsValid)
                {
                    throw new ArgumentException("Invalid page audio block.");
                }

                var bytes = GC.AllocateUninitializedArray<byte>(block.SampleCount * sizeof(float));
                session.Audio.Read(MemoryMarshal.Cast<byte, float>(bytes.AsSpan()), block.SampleRate, block.Channels);
                await WriteAsync(output, IpcFraming.CreateEnvelope(request.MessageId, null, PageWorkerKind.Audio, block));
                await output.WriteAsync(bytes, CancellationToken.None);
                await output.FlushAsync(CancellationToken.None);
                break;
            case PageWorkerKind.PointerMove:
                var point = request.ReadPayload<PagePointRequest>();
                await StateAsync(output, request, await session.MoveAsync(point.X, point.Y, ct));
                break;
            case PageWorkerKind.PointerDown:
                var down = request.ReadPayload<PageButtonRequest>();
                await StateAsync(output, request, await session.MouseDownAsync(
                    down.X, down.Y, Button(down.Button), Has(down, PageKeyModifiers.Shift), Has(down, PageKeyModifiers.Control),
                    Has(down, PageKeyModifiers.Alt), Has(down, PageKeyModifiers.Meta), ct));
                break;
            case PageWorkerKind.PointerUp:
                var up = request.ReadPayload<PageButtonRequest>();
                await NavigatedAsync(output, request, await session.MouseUpAsync(
                    up.X, up.Y, Button(up.Button), Has(up, PageKeyModifiers.Shift), Has(up, PageKeyModifiers.Control),
                    Has(up, PageKeyModifiers.Alt), Has(up, PageKeyModifiers.Meta), ct));
                break;
            case PageWorkerKind.Click:
                var click = request.ReadPayload<PagePointRequest>();
                await NavigatedAsync(output, request, await session.ClickAsync(click.X, click.Y, ct));
                break;
            case PageWorkerKind.Scroll:
                var scroll = request.ReadPayload<PageScrollRequest>();
                await StateAsync(output, request, await session.ScrollAsync(scroll.X, scroll.Y, scroll.DeltaX, scroll.DeltaY, ct));
                break;
            case PageWorkerKind.TypeText:
                await StateAsync(output, request, await session.TypeTextAsync(request.ReadPayload<PageTextRequest>().Text, ct));
                break;
            case PageWorkerKind.PressKey:
                var key = request.ReadPayload<PageKeyRequest>();
                await StateAsync(output, request, await session.PressKeyAsync(
                    key.Key, key.Modifiers.HasFlag(PageKeyModifiers.Shift), key.Modifiers.HasFlag(PageKeyModifiers.Control),
                    key.Modifiers.HasFlag(PageKeyModifiers.Alt), key.Modifiers.HasFlag(PageKeyModifiers.Meta), ct));
                break;
            default:
                await ErrorAsync(output, request, PageWorkerErrorCode.Failed, $"Unknown page request '{request.Kind}'.");
                break;
        }
    }

    private static async Task PresentAsync(IFrameOutput<BitmapView> frames, Stream output, IpcEnvelope request, bool always, CancellationToken ct)
    {
        if (!always && !await frames.NeedsRenderAsync(ct))
        {
            await WriteAsync(output, IpcFraming.CreateEnvelope(request.MessageId, null, PageWorkerKind.FrameUnchanged, new PageEmpty()));
            return;
        }

        using var lease = await frames.AcquireAsync(ct);
        var view = lease.View;
        await WriteAsync(output, IpcFraming.CreateEnvelope(request.MessageId, null, PageWorkerKind.Frame, new PageFrame(view.Width, view.Height, view.Rgba.Length)));

        // The pixels follow the header without a length prefix; the header gives their count.
        await output.WriteAsync(view.Rgba, CancellationToken.None);
        await output.FlushAsync(CancellationToken.None);
    }

    private static MouseButton Button(PageMouseButton button) => button switch
    {
        PageMouseButton.Primary => MouseButton.Primary,
        PageMouseButton.Auxiliary => MouseButton.Auxiliary,
        PageMouseButton.Secondary => MouseButton.Secondary,
        _ => throw new ArgumentOutOfRangeException(nameof(button), button, "Unknown mouse button."),
    };

    private static PageCrossSiteNavigation ToIpc(CrossSiteNavigation handoff) => new(handoff.Url, handoff.Method)
    {
        Form = handoff.Form is { } form
            ? new PageCrossSiteForm
            {
                Body = form.Body.ToArray(),
                ContentType = form.ContentType,
                Origin = form.Origin,
                Referrer = form.Referrer,
                ReferrerPolicy = form.ReferrerPolicy.ToString(),
                UserActivation = form.UserActivation,
            }
            : null,
    };

    private static CrossSiteNavigation FromIpc(PageCrossSiteNavigation handoff) => new(handoff.Url, handoff.Method)
    {
        Form = handoff.Form is { } form
            ? new CrossSiteForm
            {
                Body = form.Body ?? throw new ArgumentException("A POST handoff needs a body.", nameof(handoff)),
                ContentType = form.ContentType,
                Origin = form.Origin,
                Referrer = form.Referrer,
                ReferrerPolicy = Enum.TryParse<ReferrerPolicy>(form.ReferrerPolicy, out var policy) && Enum.IsDefined(policy)
                    ? policy
                    : throw new ArgumentException($"Unknown referrer policy '{form.ReferrerPolicy}'."),
                UserActivation = form.UserActivation,
            }
            : null,
    };

    private static bool Has(PageButtonRequest request, PageKeyModifiers modifier) => request.Modifiers.HasFlag(modifier);

    private static Task NavigatedAsync(Stream output, IpcEnvelope request, Result<PageState, RenderError> result) =>
        result.IsOk
            ? StateAsync(output, request, result.Value)
            : result.Error.OutsideSite is { } refusal
                ? WriteAsync(output, IpcFraming.CreateEnvelope(request.MessageId, null, IpcMessageKind.Error, new IpcError(
                    PageWorkerErrorCode.CrossSite,
                    result.Error.Message,
                    refusal.Handoff is { } handoff
                        ? JsonSerializer.Serialize(ToIpc(handoff), IpcJsonContext.Default.PageCrossSiteNavigation)
                        : null)))
                : ErrorAsync(output, request, PageWorkerErrorCode.NavigationFailed, result.Error.Message);

    private static Task StateAsync(Stream output, IpcEnvelope request, PageState state) =>
        WriteAsync(output, IpcFraming.CreateEnvelope(request.MessageId, null, PageWorkerKind.State, new IsolatedPageState
        {
            Url = state.Url,
            Title = state.Title,
            Width = state.Viewport.Width,
            Height = state.Viewport.Height,
            ScrollX = state.ScrollX,
            ScrollY = state.ScrollY,
            CanGoBack = state.CanGoBack,
            CanGoForward = state.CanGoForward,
            HttpStatus = state.HttpStatus,
            Loading = state.Loading,
            CrossSite = state.Navigation is NavigationResult.CrossSite { Navigation: var handoff }
                ? ToIpc(handoff)
                : null,
            HistoryIndex = state.HistoryIndex,
            HistoryKeys = state.HistoryKeys,
            PostResult = state.PostResult,
        }));

    private static Task ErrorAsync(Stream output, IpcEnvelope request, string code, string message) =>
        WriteAsync(output, IpcFraming.CreateEnvelope(request.MessageId, null, IpcMessageKind.Error, new IpcError(code, message)));

    // An answer always finishes writing, so a canceled request cannot leave half a frame on the stream.
    private static Task WriteAsync(Stream output, IpcEnvelope answer) => IpcFraming.WriteAsync(output, answer, CancellationToken.None).AsTask();
}
