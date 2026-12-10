// SPDX-License-Identifier: Apache-2.0
import AppKit

enum LoadStatus {
    case idle
    case loading
    case failed(String)
}

@MainActor
final class PageView: NSView {
    private static let frameInterval = Duration.milliseconds(33)
    private static let wheelLinePixels = 40.0
    // A step slower than this blocks input long enough for the user to notice.
    private static let busyDelay = Duration.milliseconds(150)

    private let session: EngineSession
    private var pending: [Input] = []
    private var pump: Task<Void, Never>?
    private var lastReport = ""
    private var loadsInFlight = 0
    private var stepping = false
    private var loadFrames: Task<Void, Never>?
    // Starts equal to what the window shows, so a failed first load leaves the typed address in place.
    private var lastState = PageState.noPage
    private var cursor = PageCursor.arrow

    var onLoadStatus: (LoadStatus) -> Void = { _ in }
    var onState: (PageState) -> Void = { _ in }
    /// True while an engine step has run longer than `busyDelay`, false when it returns.
    /// Covers loads that start inside the engine, such as a link click, as well as host loads.
    var onBusy: (Bool) -> Void = { _ in }

    init(frame: NSRect, session: EngineSession) {
        self.session = session
        super.init(frame: frame)
        wantsLayer = true
        // A frame of the old size stays unscaled at the top left while the view resizes.
        // The view is flipped, so the layer's bottom is the top of the page.
        layer?.contentsGravity = .bottomLeft
        layer?.masksToBounds = true
        layer?.backgroundColor = Theme.bg.cgColor
        addTrackingArea(NSTrackingArea(
            rect: .zero, options: [.mouseMoved, .activeInKeyWindow, .inVisibleRect], owner: self))
        loadFrames = Task { [weak self, session] in
            for await frame in session.loadFrames {
                // A frame that arrives after its step returned would cover the step's own frame.
                guard let self, stepping else {
                    continue
                }
                layer?.show(frame)
            }
        }
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    // A flipped view has its origin at the top left, like the engine's CSS pixels.
    override var isFlipped: Bool { true }

    override var acceptsFirstResponder: Bool { true }

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    func load(_ url: String) {
        startLoad(.navigate(url))
    }

    func goBack() {
        startLoad(.back)
    }

    func goForward() {
        startLoad(.forward)
    }

    func reload() {
        startLoad(.reload)
    }

    func stop() {
        session.stop()
    }

    private func startLoad(_ input: Input) {
        loadsInFlight += 1
        onLoadStatus(.loading)
        enqueue(input)
    }

    /// One engine call runs at a time. Inputs that arrive during a slow step wait in `pending`
    /// and frames are skipped, so nothing queues behind a blocking call. Between frames the pump
    /// sleeps until the next frame is due or the engine has queued work, which then runs at once.
    private func startPump() {
        guard pump == nil else {
            return
        }
        pump = Task { [weak self, session] in
            let clock = ContinuousClock()
            var deadline = clock.now
            while !Task.isCancelled {
                if clock.now >= deadline {
                    deadline = clock.now + PageView.frameInterval
                    // The frame runs the queued work too.
                    session.wake.clear()
                    guard let inputs = self?.takePending(),
                          let result = await self?.run({ await session.step(inputs) }) else {
                        return
                    }
                    self?.report(result.errors)
                    self?.show(result, loads: inputs.count(where: \.isLoad))
                } else {
                    guard let result = await self?.run({ await session.runTasks() }) else {
                        return
                    }
                    // A clean task step says nothing about an input error a frame keeps reporting.
                    if !result.errors.isEmpty {
                        self?.report(result.errors)
                    }
                    self?.show(result, loads: 0)
                }
                await session.wake.wait(until: deadline)
            }
        }
    }

    /// Runs one engine call and reports it busy while it runs longer than `busyDelay`.
    private func run(_ call: () async -> StepResult) async -> StepResult {
        let busy = Task { [weak self] in
            try? await Task.sleep(for: PageView.busyDelay)
            if !Task.isCancelled {
                self?.onBusy(true)
            }
        }
        stepping = true
        let result = await call()
        busy.cancel()
        stepping = false
        onBusy(false)
        return result
    }

    /// Applies what a step reports. `loads` is how many of its inputs replaced the page.
    private func show(_ result: StepResult, loads: Int) {
        finishLoads(loads, outcome: result.load)
        if let state = result.state, state != lastState {
            lastState = state
            onState(state)
        }
        if let cursor = result.cursor, cursor != self.cursor {
            self.cursor = cursor
            // AppKit applies a cursor rect only while the pointer is inside it and the window is key.
            window?.invalidateCursorRects(for: self)
        }
        if let copied = result.copied {
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString(copied, forType: .string)
        }
        if let frame = result.frame {
            layer?.show(frame)
        } else if result.load?.kept == true, result.state?.url.isEmpty == true {
            // No page loaded, so nothing repaints over the load frame.
            layer?.contents = nil
        }
    }

    /// A step that keeps failing the same way prints once.
    private func report(_ errors: [EngineError]) {
        let text = errors.map { "starling: \($0)\n" }.joined()
        if text != lastReport, !text.isEmpty {
            FileHandle.standardError.write(Data(text.utf8))
        }
        lastReport = text
    }

    private func finishLoads(_ count: Int, outcome: LoadOutcome?) {
        loadsInFlight -= count
        guard loadsInFlight == 0, let outcome else {
            return
        }
        switch outcome {
        case .loaded, .stopped:
            onLoadStatus(.idle)
        case .failed(let message):
            onLoadStatus(.failed(message))
        }
    }

    private func takePending() -> [Input] {
        defer { pending.removeAll() }
        return pending
    }

    /// Merges an input into the newest pending one of the same kind, so a burst costs one engine call.
    private func enqueue(_ input: Input) {
        defer { startPump() }
        switch (pending.last, input) {
        case (.pointerMove, .pointerMove), (.resize, .resize), (.deviceScale, .deviceScale):
            pending[pending.count - 1] = input
        case (.scroll(_, let oldX, let oldY), .scroll(let point, let deltaX, let deltaY)):
            pending[pending.count - 1] = .scroll(at: point, deltaX: oldX + deltaX, deltaY: oldY + deltaY)
        default:
            pending.append(input)
        }
    }

    override func setFrameSize(_ newSize: NSSize) {
        super.setFrameSize(newSize)
        let width = Int(newSize.width)
        let height = Int(newSize.height)
        if width > 0, height > 0 {
            enqueue(.resize(width: width, height: height))
        }
    }

    override func resetCursorRects() {
        addCursorRect(visibleRect, cursor: PageView.appKitCursor(cursor))
    }

    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        sendDeviceScale()
    }

    override func viewDidChangeBackingProperties() {
        super.viewDidChangeBackingProperties()
        sendDeviceScale()
    }

    private func sendDeviceScale() {
        if let window {
            enqueue(.deviceScale(window.backingScaleFactor))
        }
    }

    override func mouseDown(with event: NSEvent) {
        window?.makeFirstResponder(self)
        enqueue(.pointerDown(enginePoint(event), .primary, Modifiers(event.modifierFlags)))
    }

    override func mouseUp(with event: NSEvent) {
        enqueue(.pointerUp(enginePoint(event), .primary, Modifiers(event.modifierFlags)))
    }

    override func rightMouseDown(with event: NSEvent) {
        enqueue(.pointerDown(enginePoint(event), .secondary, Modifiers(event.modifierFlags)))
    }

    override func rightMouseUp(with event: NSEvent) {
        enqueue(.pointerUp(enginePoint(event), .secondary, Modifiers(event.modifierFlags)))
    }

    override func otherMouseDown(with event: NSEvent) {
        if event.buttonNumber == PageView.middleButtonNumber {
            enqueue(.pointerDown(enginePoint(event), .middle, Modifiers(event.modifierFlags)))
        }
    }

    override func otherMouseUp(with event: NSEvent) {
        if event.buttonNumber == PageView.middleButtonNumber {
            enqueue(.pointerUp(enginePoint(event), .middle, Modifiers(event.modifierFlags)))
        }
    }

    override func mouseMoved(with event: NSEvent) {
        enqueue(.pointerMove(enginePoint(event)))
    }

    override func mouseDragged(with event: NSEvent) {
        enqueue(.pointerMove(enginePoint(event)))
    }

    override func rightMouseDragged(with event: NSEvent) {
        enqueue(.pointerMove(enginePoint(event)))
    }

    override func otherMouseDragged(with event: NSEvent) {
        enqueue(.pointerMove(enginePoint(event)))
    }

    // The Edit menu sends these, so Command with C, X, V or A arrives here, not in keyDown.
    @objc func copy(_ sender: Any?) {
        enqueue(.copy)
    }

    @objc func cut(_ sender: Any?) {
        enqueue(.cut)
    }

    @objc func paste(_ sender: Any?) {
        // Read now, so the page pastes what the clipboard held when the user asked.
        enqueue(.paste(NSPasteboard.general.string(forType: .string)))
    }

    override func selectAll(_ sender: Any?) {
        enqueue(.key("a", .meta))
    }

    override func scrollWheel(with event: NSEvent) {
        // AppKit deltas say how far the content moves. DOM deltas say how far the scroll offset moves.
        let scale = event.hasPreciseScrollingDeltas ? 1 : PageView.wheelLinePixels
        enqueue(.scroll(
            at: enginePoint(event),
            deltaX: -event.scrollingDeltaX * scale,
            deltaY: -event.scrollingDeltaY * scale))
    }

    override func keyDown(with event: NSEvent) {
        let flags = event.modifierFlags
        let shortcut = !flags.isDisjoint(with: [.command, .control])
        // With Command or Control held, `characters` is a control code or empty, not the key's character.
        let characters = (shortcut ? event.charactersIgnoringModifiers : event.characters) ?? ""
        if let name = PageView.domKeyNames[event.keyCode] {
            enqueue(.key(name, Modifiers(flags)))
            return
        }
        let text = String(String.UnicodeScalarView(characters.unicodeScalars.filter(PageView.isText)))
        if text.isEmpty {
            return
        }
        // The engine inserts no text for a key pressed with Alt held, and Option composes characters on a Mac.
        let composed = !shortcut && flags.contains(.option)
        enqueue(text.count == 1 && !composed ? .key(text, Modifiers(flags)) : .text(text))
    }

    private static let middleButtonNumber = 2

    // An empty image hides the pointer without NSCursor.hide(), which needs a matching unhide().
    private static let hiddenCursor = NSCursor(image: NSImage(size: NSSize(width: 1, height: 1)), hotSpot: .zero)

    /// macOS 14 has no zoom, diagonal-resize, move or busy cursor, so the engine's other cursors show the arrow.
    private static func appKitCursor(_ cursor: PageCursor) -> NSCursor {
        switch cursor {
        case .arrow: .arrow
        case .hidden: hiddenCursor
        case .pointer: .pointingHand
        case .text: .iBeam
        case .verticalText: .iBeamCursorForVerticalLayout
        case .crosshair: .crosshair
        case .grab: .openHand
        case .grabbing: .closedHand
        case .notAllowed: .operationNotAllowed
        case .copy: .dragCopy
        case .alias: .dragLink
        case .contextMenu: .contextualMenu
        case .columnResize: .resizeLeftRight
        case .rowResize: .resizeUpDown
        case .resizeUp: .resizeUp
        case .resizeDown: .resizeDown
        case .resizeLeft: .resizeLeft
        case .resizeRight: .resizeRight
        }
    }

    private static let domKeyNames: [UInt16: String] = [
        36: "Enter", 76: "Enter", 48: "Tab", 51: "Backspace", 117: "Delete",
        123: "ArrowLeft", 124: "ArrowRight", 125: "ArrowDown", 126: "ArrowUp",
    ]

    // AppKit reports function keys as private-use scalars.
    private static func isText(_ scalar: Unicode.Scalar) -> Bool {
        scalar.value >= 0x20 && scalar.value != 0x7F && !(0xF700...0xF8FF).contains(scalar.value)
    }

    /// A view point is a CSS pixel, whatever the device scale.
    private func enginePoint(_ event: NSEvent) -> CGPoint {
        convert(event.locationInWindow, from: nil)
    }
}

private extension Modifiers {
    init(_ flags: NSEvent.ModifierFlags) {
        self = []
        if flags.contains(.shift) { insert(.shift) }
        if flags.contains(.control) { insert(.control) }
        if flags.contains(.option) { insert(.alt) }
        if flags.contains(.command) { insert(.meta) }
    }
}
