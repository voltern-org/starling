# Isolated page sessions

`Starling.Ipc.IsolatedPageSession` runs one live page in its own `starling page-worker` process. A crash in the page ends only that process, and the host keeps running. A hang stays in the worker until the host disposes the session. The worker is not a sandbox: it runs as the host's user, with the same file and network access.

The host process loads `Starling.Ipc`, not the engine. `SiteIsolatedTab` also loads `Starling.Net` and `Starling.Url`, to compute sites with the public suffix list. Each session starts its own worker. For an in-process page with the full API, use a [page session](page-session.md).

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

A handoff, `PageCrossSiteNavigation`, holds the HTTP(S) URL the navigation reached and its method there, `GET` or `POST`. To follow it, start a worker bound to its URL and call `FollowCrossSiteAsync`:

```csharp
catch (IsolatedPageException ex) when (ex.CrossSite is { Method: "GET" } or { Form: not null })
{
    var handoff = ex.CrossSite;
    await using var next = await IsolatedPageSession.StartAsync(worker, start with { SiteUrl = handoff.Url }, ct);
    await next.FollowCrossSiteAsync(handoff, ct);
}
```

A `GET` handoff loads its URL as `NavigateAsync` does, with no referrer. A form `POST` that the page started and the worker refused before any request has a `Form`, `PageCrossSiteForm`. It holds the body, its content type, the submitter's origin, the referrer that the referrer policy gives for the target, the policy and whether the user activated the submission. `FollowCrossSiteAsync` sends that POST once, as the page's own submission would have, and its entry is a POST result. The handoff carries the same data that the target would receive, and the host sees it.

A `POST` handoff without a `Form` cannot be followed: loading its URL would send a GET, a different request. A POST has no `Form` when:

- a redirect reaches another site with a `307` or `308`, which keep the POST. The worker does not keep the body after it sends it.
- the submitter has an opaque origin, such as a sandboxed frame or a `data:` document. Another process cannot name that origin.

`FollowCrossSiteAsync` accepts only GET without a form or POST with a form and body. The worker reports `failed` for other combinations, a non-HTTP(S) URL or origin, or an unknown referrer policy. It does not check that a worker refused the form: pass only a handoff that a worker returned.

Before you follow a form, check its origin and any referrer against the refusing worker's bound site. The worker supplies both values for the `Origin` and `Referer` headers. `SiteIsolatedTab` checks them in the host.

A page-started navigation is refused before it starts, so the page gets no `beforeunload` and its load goes on. A refusal at a redirect comes after the navigation started: the page got `beforeunload`, and its own load stops if it is still in progress, as for any failed navigation. A `SiteUrl` without a host, such as a `data:` URL, fails the start.

The binding covers top-level documents by default. A worker reports only the last handoff of one request.

Set `BlockCrossSiteFrames = true` to restrict frame documents to the worker's site. The worker checks each frame URL and each redirect before sending the request. A refused frame shows an error document without handing off the tab. Same-site frames, `about:blank` and `srcdoc` still load. Starting a session fails without `SiteUrl` or with an older worker that lacks this option. `SiteIsolatedTab` supplies the site for each worker.

Frames still share the parent process. The limit does not restrict images, scripts, `fetch`, workers or sockets. In-process hosts can set `RenderOptions.FrameSite` independently of `TopLevelSite`.

## Browse across sites in one tab

`SiteIsolatedTab` loads each site's top-level documents in a worker bound to that site. It follows GET handoffs and form POST handoffs that pass the site check. Back and forward cross between workers and show the other worker's page live, as it was left, without loading it again.

```csharp
await using var tab = new SiteIsolatedTab(worker, new PageStartRequest { Width = 800, Height = 600, FontSize = 16 });
await tab.NavigateAsync("https://example.com/", ct);
var state = await tab.RunAsync((page, token) => page.ClickAsync(40, 120, token), ct);
await tab.BackAsync(ct);
var frame = await tab.PresentIfChangedAsync(ct);
```

- `RunAsync` runs any `IsolatedPageSession` call on the current worker and follows the handoff it returns. Do not keep the worker it passes.
- `ActivePage` is the shown worker, for calls that cannot navigate. It changes on each switch between workers.
- Back goes through the current worker's entries first, then to the previous worker. Forward returns to the next worker from the entry where the tab left it.
- A new entry in a worker after back, such as a link or `pushState`, ends the workers ahead, as a browser drops forward history.
- After a switch, `PresentIfChangedAsync` returns the whole frame of the shown worker. `ResizeAsync` and `SetDeviceScaleAsync` update every live worker and retire any cached worker that exited. They report an error if the shown worker exited.
- A cross-site form POST starts a worker of the target site and sends the POST there once. The tab, not the worker, checks that the form's origin and referrer are of the refusing worker's site.
- A POST stays on its page with the handoff in `CrossSite` when it has no `Form`, or when its origin or referrer is of another site. A form that a cross-site frame submits to the top-level document is of that kind: the tab does not send it, and the host decides.
- Back and forward can show a live POST result, including another entry in the same document. If traversal would resubmit the POST, the worker reports `navigationFailed` and keeps the current page. Reloading a live POST result sends the POST again.
- The tab hides the page it leaves and shows the page it returns to, as a browser does for a background tab: `document.visibilityState` changes and `visibilitychange` fires. A hidden page keeps running its timers.
- `SetVisibilityAsync` and `SetFocusAsync` on the tab report whether the host shows the tab and whether its view holds system focus. Only the shown page follows them. Pages behind and ahead in history stay hidden and unfocused, so `document.hasFocus()` is true in at most one of the tab's pages. A page the tab shows later, including a new worker and a retired visit it loads again, starts in the host's state.
- On a switch, the page the tab leaves loses focus first. Then the page it shows gets the host's visibility and focus, and the page it left becomes hidden. When the new page fails to load, the page the tab stays on gets its focus back.
- The tab follows at most `MaxHandoffsPerCall` (20) handoffs in one call. Its first URL must be HTTP(S).

### Recover from a crashed worker

A worker can exit while the tab runs, for example after a crash. The tab keeps its history and the host's visibility and focus, and loads a crashed visit again only when the host asks for it:

| Crashed worker | What the tab does |
|---|---|
| The shown worker, on `ReloadAsync` | Starts a new worker at the shown entry's URL with a GET, in the host's visibility and focus. The tab's other visits stay. |
| The shown worker, on `NavigateAsync` | Loads the URL in a new worker. |
| The shown worker, on `BackAsync` or `ForwardAsync` to another visit | Shows that visit. The crashed visit retires, so a later visit to it loads its entry again. |
| A cached worker, when back or forward reaches it | Treats it as retired: starts a new worker at its entry's URL with a GET. |

The tab never sends a POST again as a GET. When a crashed worker's entry came from a POST, `ReloadAsync` or the back or forward that reaches it throws `IsolatedPageException` with `workerExited` and makes no request. A cached visit of that kind leaves history; the shown page stays, and a navigation loads a new one. Other calls on a crashed shown worker, such as `RunAsync` or back within its own entries, throw `workerExited`.

A loaded-again visit keeps only its shown entry: the worker's other entries, script state, form values and scroll position are gone. `ReloadAsync` on a live worker reloads in that worker, and an entry that came from a POST sends the POST again, as an explicit reload does in `PageSession`.

### Bound the workers and the history

Each worker is a process, so the tab bounds them. `WorkerCount` counts the running workers, and `SiteCount` counts the site visits in history, running or retired.

| Limit | Default | Past the limit |
|---|---|---|
| `MaxLiveWorkers` | 4 | The worker farthest in history from the shown one retires. Its process ends, and the tab keeps only the URL it showed. |
| `MaxSites` | 50 | The oldest visit leaves history, as the oldest entry of a session history does. |
| Entries per worker | 50 | The worker drops its oldest entry, as a `PageSession` does. Back stops at its oldest kept entry, then goes to the previous visit. |

Retirement keeps history usable at a cost:

- Back or forward to a retired visit starts a new worker and loads its URL again with a GET and no referrer. The site sees a new request. Script state, form values and scroll position are lost.
- A retired visit keeps one entry. Its other entries leave history, so back from it goes to the previous visit.
- A visit whose shown entry came from a POST leaves history when it retires, because loading its URL with a GET would be another request. `IsolatedPageState.PostResult` reports such an entry.
- A higher `MaxLiveWorkers` keeps more pages live and uses more memory and processes. A lower one reloads more pages on back and forward.

`IsolatedPageState.HistoryIndex` and `HistoryKeys` report each worker's own session history. A key is the entry's `NavigationHistoryEntry.key`. `PresentAsync` returns the current frame whether or not it changed.

## Run, draw and send input

| Call | Result |
|---|---|
| `NavigateAsync` | Loads a URL and returns when its document commits at its first frame. |
| `FollowCrossSiteAsync` | Loads a handoff from a worker bound to another site. A form `POST` handoff sends its POST once. |
| `BackAsync`, `ForwardAsync` | Moves one session history entry. |
| `ReloadAsync` | Loads the current entry again. An entry that came from a POST sends the POST again. |
| `AdvanceAsync` | Runs one rendering opportunity at the worker's wall clock. Call it once per display frame. |
| `PresentIfChangedAsync` | Returns the frame when it changed since the last returned frame, otherwise null. |
| `ReadAudioAsync` | Fills a buffer with interleaved float samples of the page mix, or silence when nothing plays. |
| `ResizeAsync`, `GetStateAsync` | Sets the viewport in CSS px, or reads the state. |
| `SetVisibilityAsync` | Shows or hides the page. `document.visibilityState` follows. |
| `SetFocusAsync` | Gives or takes system focus. `document.hasFocus()` follows, and `focus` or `blur` fires. Pages start focused. |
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
