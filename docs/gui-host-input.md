# Connect a GUI to Starling text selection

For drag selection, connect the GUI's pointer events to `PageSession` and display the resulting frame. Starling already finds the text, updates the selection and paints the highlight. Copying that text into another application also needs access to the system clipboard.

```mermaid
flowchart LR
    M["MAUI or Uno view"] --> Q["Shared .NET input queue"]
    Q --> P["PageSession"]
    N["Swift, Rust or C++ view"] --> C["Starling C API"]
    C --> P
    P --> F["Page frame with selection"]
    F --> V["Host displays frame"]
```

Each GUI owns its event loop. It translates native input into page coordinates in CSS pixels, button changes and key modifiers. MAUI and Uno deliver those events through the [same queue](../samples/BrowserInput/BrowserInputQueue.cs). Native hosts reach the same engine through the [C API](../src/Starling.Native/starling.h).

## Choose a feature

For a new feature, first try the operation through `PageSession`. If the session lacks the operation, add it there so all hosts can use it. If only native hosts lack it, expose it through the C API. If the session already gives the expected result, check how the GUI forwards the input and presents the result.

| Feature | Engine work | Work in each GUI | C API for native hosts |
|---|---|---|---|
| Drag to select | Ready. The engine extends the range while the primary button is down. | Send press, moves and release. Keep receiving the release when a drag leaves the view. Display frames during the drag. | Ready |
| Select a word or paragraph | Ready. The engine counts presses and selects the word on the second or the paragraph on the third. | Forward each press and release. Advance the session clock. | Ready |
| Extend a selection | Ready for Shift-click in page text and Shift+arrows in editable text. | Forward Shift on the button press or keystroke. | Ready |
| Select All | Add a Ctrl/Cmd+A default for ordinary page text. Text controls and editing hosts already handle it. Reuse `Editor.SelectAll()` for the document. | Forward the shortcut when the page has keyboard focus. | Modified keys already reach the engine. |
| Copy, cut and paste plain text across apps | Ready for page events, editing and the session clipboard. | Forward the edit shortcut and exchange text with the system clipboard. | Ready |
| Show the mouse cursor on hover | Ready. `PageState.Cursor` holds the CSS cursor at the last pointer position. | Map each `PageCursor` to a native cursor, such as the I-beam for `Text`. Show the default cursor when the pointer leaves the view. | Ready. Read `starling_cursor` after each pointer call and each `starling_advance`. |
| Compose text with an input method | Ready for composition start, update, commit and cancel. | Map the platform's text-input callbacks to the four composition operations. | Expose the composition operations. |

## Wire drag selection first

| Native event | Call in the shared .NET queue |
|---|---|
| Primary button pressed | `MouseDownAsync(x, y, MouseButton.Primary, shift: shift)` |
| Pointer moved | `MoveAsync(x, y)` |
| Primary button released | `MouseUpAsync(x, y, MouseButton.Primary, shift: shift)` |
| Native input cancelled or capture lost during the gesture | `CancelPointerAsync()` |

Forward Control, Alt and Meta with button events in the same way as Shift. Keep the press and release in order. If the queue combines moves, combine only consecutive moves. A release already produces the click. Sending a tap for the same gesture would click twice.

The [MAUI view](../samples/MauiBrowser/Platforms/MacCatalyst/PageViewHandler.cs) tracks the UIKit touch from the press. The [Uno view](../samples/UnoBrowser/PageView.cs) captures the pointer. The [Swift view](../samples/SwiftHost/Sources/SwiftHost/PageView.swift) forwards AppKit mouse events through the C API.

To check a host, open the [selection test page](../testdata/host-input/selection.html) in a fresh navigation. Drag from the first paragraph into the middle of the second. Release, then Shift-click farther along the second paragraph. Select **Check selection**. All three checks should show `PASS`.

## Connect the system clipboard

Keep the following command sequence in shared host code. Supply the system clipboard read and write operations from each GUI.

- **Copy or cut.** Record `PageSession.Clipboard.ChangeCount`, then send the shortcut. If the count changes and `ReadText()` returns text, write it to the system clipboard. This preserves text supplied by a page's copy handler and leaves the system clipboard intact when the page writes nothing.
- **Paste.** Read the current system text, load it into the session clipboard, then send the shortcut. If the system has no supported format, clear the session's items first so an earlier copy cannot be pasted.

Native hosts make the same calls through `starling_clipboard_change_count`, `starling_clipboard_text` and `starling_set_clipboard_text`. The [Swift view](../samples/SwiftHost/Sources/SwiftHost/EngineSession.swift) follows this sequence for the Edit menu commands.

Check both directions. Copy a page selection into another app. Then copy different text in that app and paste into a Starling text field. For HTML and other formats, use the [session clipboard items](page-session.md#copy-cut-and-paste).
