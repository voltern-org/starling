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

## Bind a worker to one site

Set `SiteUrl` in `PageStartRequest` to keep the worker's top-level documents on the site of that URL, such as `https://example.com/` for `https://www.example.com` and `https://shop.example.com:8443`. A site is a scheme and a registrable domain. Without `SiteUrl`, the worker loads every site.

| Navigation to another site | Result in a bound worker |
|---|---|
| `NavigateAsync`, `BackAsync`, `ForwardAsync`, first URL or a redirect location | Throws `IsolatedPageException` with `crossSite`. Its `CrossSite` holds the handoff. The worker makes no request there, and the page stays. |
| A navigation the page starts, such as a link click, a form submission or a `location` change | Fails in the page and logs a console warning. The call returns the unchanged page with the handoff in `IsolatedPageState.CrossSite`. |
| `data:`, `file:` and other URLs with an opaque origin | Outside every site, with no handoff. `about:blank` stays allowed. |

A handoff, `PageCrossSiteNavigation`, holds only the HTTP(S) URL the navigation reached and its method there, `GET` or `POST`. It holds no POST body, referrer or initiator, so a frame that navigates the top-level document reveals only the URL it chose. To follow a `GET` handoff, start a worker bound to its URL and call `NavigateAsync`:

```csharp
catch (IsolatedPageException ex) when (ex.CrossSite is { Method: "GET", Url: var url })
{
    await using var next = await IsolatedPageSession.StartAsync(worker, start with { SiteUrl = url }, ct);
    await next.NavigateAsync(url, ct);
}
```

Do not load a `POST` handoff with `NavigateAsync`: that sends a GET, a different request. The worker cannot repeat the POST. A `307` or `308` redirect keeps a POST, and other redirects turn it into a GET, so the method is the one at the handed-off URL. `NavigateAsync` sends no referrer, so the new site sees none.

A page-started navigation is refused before it starts, so the page gets no `beforeunload` and its load goes on. A refusal at a redirect comes after the navigation started: the page got `beforeunload`, and its own load stops if it is still in progress, as for any failed navigation. A `SiteUrl` without a host, such as a `data:` URL, fails the start.

The binding covers only top-level documents. Frames, images, scripts, `fetch`, workers and sockets can still reach other sites, so a cross-site frame runs in the same process as its parent. A worker reports only the last handoff of one request.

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

- A failed request throws `IsolatedPageException`. Its `Code` is a `PageWorkerErrorCode`: `navigationFailed`, `crossSite` or `failed`. The page stays usable, and a failed navigation keeps the previous page.
- When the worker exits, every pending and later call throws `IsolatedPageException` with `workerExited`. Dispose the session and start a new one.
- The worker runs requests one at a time in call order. Canceling a call's token throws `OperationCanceledException` at once and asks the worker to cancel that request. A page script loop stops.
- One long native call, such as a large string `replace`, ignores cancellation. It delays the calls after it until it ends.
- `DisposeAsync` closes the worker's input, which cancels its requests. It kills a worker that has not exited 2 seconds later.
- A worker whose host is gone exits 2 seconds after its input closes, even when its page is stuck.

The protocol is in `Starling.Ipc.PageWorkerKind`. It uses the length-prefixed JSON frames of `IpcFraming`. A frame answer is followed by its raw RGBA bytes. An audio answer is followed by its 32-bit float samples in host byte order.
