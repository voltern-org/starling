# Page sessions

`Starling.Engine.PageSession` owns one live page without a window. Use it from a .NET app or a host that will expose commands. It handles navigation, input, page queries, logs and CPU frames. MCP and CLI integration is planned in the [roadmap](roadmap.md).

## Load, inspect and draw a page

Install the `Starling.Engine` NuGet package, or reference `src/Starling.Engine/Starling.Engine.csproj` from a source checkout. No desktop framework is required.

```csharp
using Starling.Engine;

await using var page = new PageSession(
    new RenderOptions(new ViewportSize(800, 600), 16));

var load = await page.NavigateAsync("https://example.com/");
if (load.IsErr)
{
    throw new InvalidOperationException(load.Error.Message);
}

var headings = await page.QueryAsync("h1");
using var frame = await page.RenderAsync();
// frame.Rgba contains top-down RGBA bytes, with frame.Width * 4 bytes per row.
```

The host displays or encodes those pixels. `RenderAsync` always uses CPU paint, regardless of the process paint-backend setting. The returned buffer belongs to the caller and remains valid after navigation or disposal.

`RenderOptions`, `ResizeAsync` and `PageState.Viewport` use `Starling.Engine.ViewportSize`, with integer width and height in CSS pixels. Replace `SixLabors.ImageSharp.Size` with `ViewportSize` in existing callers. The page-session API does not expose ImageSharp types; the renderer still uses ImageSharp internally.

## Drive a live page

| Action | API |
|---|---|
| Load and traverse history | `NavigateAsync`, `BackAsync`, `ForwardAsync`, `ReloadAsync` |
| Read URL, title, viewport, scroll and history | `GetStateAsync` |
| Change viewport | `ResizeAsync` |
| Scroll the page or the container at a point | `ScrollToAsync`, `ScrollAsync` |
| Send input | `MoveAsync`, `ClickAsync`, `FocusAsync`, `TypeTextAsync`, `PressKeyAsync` |
| Read elements, CSS or accessibility | `QueryAsync`, `GetComputedStyleAsync`, `GetAccessibilityTreeAsync` |
| Read diagnostics | `GetConsoleAsync`, `GetNetworkAsync` |
| Run timers, scroll events and animation frames | `AdvanceAsync` |
| Get viewport pixels | `RenderAsync` |

Coordinates use viewport CSS pixels. `ScrollToAsync` uses absolute document offsets. Selector clicks target the first match and send mouse events at `(0, 0)` without scrolling it into view. Use coordinate clicks to test hit targets.

There is no background frame loop. Call `AdvanceAsync()` from the host loop to use elapsed time, or pass an increasing millisecond timestamp for controlled tests. Time starts at zero after each navigation. Rendering does not advance time.

## Ownership and failures

- Calls serialize within a session. No UI dispatcher is needed. Separate sessions can run at the same time.
- Navigation commits the page and history only after loading settles. Failed or cancelled loads keep the previous page. `history.pushState` and `replaceState` update `PageState.Url` and `PageState.History`. Host back and forward dispatch `popstate` in the live page for same-document entries. They load the document again when crossing documents.
- Scripts see the whole top-level history length. Script traversal to another document and `history.go(0)` do nothing. Frames have separate histories; their entries do not contribute to the top-level history length.
- Both `localStorage` and `sessionStorage` survive same-origin document loads in a `PageSession`. A separate `PageSession` gets separate stores. Frames use the host's stores for their own origin. Neither store persists to disk or dispatches `storage` events.
- Storage belongs to the engine instance; sharing a `CookieJar` between `BrowserSession` instances does not share storage. Direct `StarlingEngine` renders share local storage but start a new session store and history per render.
- Navigation errors return `Result<PageState, RenderError>`. Cancellation throws `OperationCanceledException`. Bad arguments, missing targets and calls that require a page before one is loaded throw exceptions.
- Cancellation stops waiting for a session and cancels network loading. Synchronous script, layout and paint work cannot be interrupted mid-call.
- A navigation token no longer controls the live page once navigation returns.
- `DisposeAsync` waits for the active call, releases the page and rejects later calls. It does not cancel that active call.
- Queries, accessibility, state, logs and pixels are detached snapshots. No mutable DOM or box tree escapes the session.
- Cookies are shared within a session. Console and network snapshots retain the latest 512 entries each across navigation. A supplied logger factory remains owned by the host.

## Current limits

This API exposes the engine's current behavior, not full browser compatibility. Input supports mouse events, focus, text edits, Backspace, Delete and link navigation. Tab traversal, caret navigation, checkbox activation, form submission, touch and input-method composition are not yet wired into the session. It does not fetch new image or stylesheet resources after load.

Input and frame advances currently rebuild layout. This keeps paint, hit testing and script geometry together, but is not a performance target for large pages.

This is not a sandbox for hostile content. The embedding host must set its own content and network trust policy. An email client must not treat page rendering as HTML sanitization.

## Check the API

```bash
dotnet test tests/Starling.Engine.Tests --filter FullyQualifiedName~PageSessionTests
```

These tests use disposable files and loopback HTTP fixtures. For demo-site checks, use the [Aspire HTTP harness](development.md#run-a-demo-through-http). The Todo page can exercise text edits and captures. The Animations page can exercise frame advances and pause/resume clicks. Todo submission remains outside the input support above.
