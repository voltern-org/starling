# Isolated page sessions

`Starling.Ipc.IsolatedPageSession` runs one live page in its own `starling page-worker` process. A crash in the page ends only that process, and the host keeps running. A hang stays in the worker until the host disposes the session. The worker is not a sandbox: it runs as the host's user, with the same file and network access.

The host process loads only `Starling.Ipc`, not the engine. Each session starts its own worker. For an in-process page with the full API, use a [page session](page-session.md).

## Start a session

Reference `src/Starling.Ipc/Starling.Ipc.csproj` and ship the `starling` CLI beside the host. `Starling.Ipc` is not published as a package.

```csharp
var worker = new PageWorkerCommand("starling", ["page-worker"]) { HeapHardLimitBytes = 512L << 20 };
await using var page = await IsolatedPageSession.StartAsync(
    worker, new PageStartRequest { Width = 800, Height = 600, FontSize = 16 }, ct);

await page.NavigateAsync("https://example.com/", ct);
await page.AdvanceAsync(ct);
if (await page.PresentIfChangedAsync(ct) is { } frame)
{
    // frame.Rgba holds frame.Width x frame.Height RGBA pixels.
}
```

WebRTC is off unless the host sets `AllowWebRtc = true` in `PageStartRequest`. It then gives page script `RTCPeerConnection` and data channels, as described in [WebRTC](webrtc.md). They open UDP sockets in the worker and reveal the machine's local addresses to the page and its peers.

For a framework-dependent build, start the worker as `dotnet starling.dll page-worker`. `HeapHardLimitBytes` sets the worker's `DOTNET_GCHeapHardLimit`. An allocation over the limit fails in the worker.

## Run, draw and send input

| Call | Result |
|---|---|
| `NavigateAsync` | Loads a URL and returns when its document commits at its first frame. |
| `BackAsync`, `ForwardAsync` | Moves one session history entry. |
| `AdvanceAsync` | Runs one rendering opportunity at the worker's wall clock. Call it once per display frame. |
| `PresentIfChangedAsync` | Returns the frame when it changed since the last returned frame, otherwise null. |
| `ReadAudioAsync` | Fills a buffer with interleaved float samples of the page mix, or silence when nothing plays. |
| `ResizeAsync`, `GetStateAsync` | Sets the viewport in CSS px, or reads the state. |
| `SetDeviceScaleAsync` | Sets device pixels per CSS pixel. Frames grow with the scale. The page sees the new `devicePixelRatio`. |
| `MoveAsync`, `MouseDownAsync`, `MouseUpAsync`, `ClickAsync`, `ScrollAsync` | Sends pointer input at a viewport point in CSS px. A click can navigate. |
| `TypeTextAsync`, `PressKeyAsync` | Sends text to the focused control, or presses a key such as `Enter`. |
| `UpdateCompositionAsync`, `CommitCompositionAsync`, `CancelCompositionAsync` | Reports input method text. An update starts a composition when none is in progress. |

Except for frame and audio reads, each call returns an `IsolatedPageState` with the URL, title, viewport, scroll offset, history flags, HTTP status and load state. Frames are in device pixels, 1 per CSS pixel until `SetDeviceScaleAsync` changes the scale. Pointer coordinates stay in CSS px.

Call `await page.ReadAudioAsync(samples, 48000, 2, ct)` for 48 kHz stereo. Supply a nonempty `Memory<float>` of whole frames, up to 65,536 samples. The worker uses [the page audio mix](media.md). Requests wait behind page operations. Buffer the samples before the device callback.

## Handle failures and cancellation

- A failed request throws `IsolatedPageException`. Its `Code` is a `PageWorkerErrorCode`: `navigationFailed` or `failed`. The page stays usable, and a failed navigation keeps the previous page.
- When the worker exits, every pending and later call throws `IsolatedPageException` with `workerExited`. Dispose the session and start a new one.
- The worker runs requests one at a time in call order. Canceling a call's token throws `OperationCanceledException` at once and asks the worker to cancel that request. A page script loop stops.
- One long native call, such as a large string `replace`, ignores cancellation. It delays the calls after it until it ends.
- `DisposeAsync` closes the worker's input, which cancels its requests. It kills a worker that has not exited 2 seconds later.
- A worker whose host is gone exits 2 seconds after its input closes, even when its page is stuck.

The protocol is in `Starling.Ipc.PageWorkerKind`. It uses the length-prefixed JSON frames of `IpcFraming`. A frame answer is followed by its raw RGBA bytes. An audio answer is followed by its 32-bit float samples in host byte order.
