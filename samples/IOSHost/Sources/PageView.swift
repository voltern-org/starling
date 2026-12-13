// SPDX-License-Identifier: Apache-2.0
import UIKit

enum LoadStatus {
    case idle
    case loading
    case failed(String)
}

@MainActor
final class PageView: UIView, UIKeyInput {
    private static let frameInterval = Duration.milliseconds(33)
    // A load that a step waits for this long shows as network activity.
    private static let networkDelay = Duration.milliseconds(150)
    private static let activityPoll = Duration.milliseconds(50)
    // The share of its speed a coasting scroll keeps each millisecond, as UIScrollView's normal rate.
    private static let coastRate = 0.998
    private static let coastStopSpeed = 20.0

    private let session: EngineSession
    private var pending: [Input] = []
    private var pump: Task<Void, Never>?
    private var lastReport = ""
    private var loadsInFlight = 0
    private var stepping = false
    private var loadFrames: Task<Void, Never>?
    // Starts equal to what the controller shows, so a failed first load leaves the typed address in place.
    private var lastState = PageState.noPage
    private var networkActive = false
    private var lastSize = CGSize.zero
    private var lastScale = 0.0

    private var coast: CADisplayLink?
    /// Points per second, in the direction the finger moved.
    private var coastVelocity = CGPoint.zero
    private var coastPoint = CGPoint.zero

    var onLoadStatus: (LoadStatus) -> Void = { _ in }
    var onState: (PageState) -> Void = { _ in }
    /// True while a step in progress waits for a load, by the host or by the page such as a link click.
    var onNetworkActivity: (Bool) -> Void = { _ in }
    var onKeyboard: (Bool) -> Void = { _ in }

    init(session: EngineSession) {
        self.session = session
        super.init(frame: .zero)
        // A frame of the old size stays unscaled at the top left while the view resizes.
        layer.contentsGravity = .topLeft
        // UIKit layers have their origin at the top left, as frames do.
        layer.isGeometryFlipped = false
        layer.masksToBounds = true
        backgroundColor = .systemBackground
        addGestureRecognizer(UITapGestureRecognizer(target: self, action: #selector(tapped)))
        addGestureRecognizer(UIPanGestureRecognizer(target: self, action: #selector(panned)))
        loadFrames = Task { [weak self, session] in
            for await frame in session.loadFrames {
                // A frame that arrives after its step returned would cover the step's own frame.
                guard let self, stepping else {
                    continue
                }
                layer.show(frame)
            }
        }
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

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
        stopCoast()
        loadsInFlight += 1
        onLoadStatus(.loading)
        enqueue(input)
    }

    /// One engine call runs at a time. Inputs that arrive during a slow step wait in `pending`
    /// and frames are skipped, so nothing queues behind a blocking call.
    private func startPump() {
        guard pump == nil else {
            return
        }
        pump = Task { [weak self, session] in
            let clock = ContinuousClock()
            while !Task.isCancelled {
                let started = clock.now
                guard let inputs = self?.takePending() else {
                    return
                }
                // The step holds the session, so the watch reads the load through the any-thread call.
                let watch = Task { [weak self, session] in
                    try? await clock.sleep(until: started + PageView.networkDelay)
                    while !Task.isCancelled {
                        self?.show(network: session.navigating)
                        try? await Task.sleep(for: PageView.activityPoll)
                    }
                }
                self?.stepping = true
                let result = await session.step(inputs)
                watch.cancel()
                guard let self else {
                    return
                }
                self.stepping = false
                self.show(network: false)
                self.report(result.errors)
                self.finishLoads(inputs.count(where: \.isLoad), outcome: result.load)
                if let state = result.state, state != self.lastState {
                    self.lastState = state
                    self.onState(state)
                }
                if let frame = result.frame {
                    self.layer.show(frame)
                } else if result.load?.kept == true, result.state?.url.isEmpty == true {
                    // No page loaded, so nothing repaints over the load frame.
                    self.layer.contents = nil
                }
                try? await clock.sleep(until: started + PageView.frameInterval)
            }
        }
    }

    private func show(network: Bool) {
        if network != networkActive {
            networkActive = network
            onNetworkActivity(network)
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

    override func layoutSubviews() {
        super.layoutSubviews()
        if let scale = window?.screen.scale, scale != lastScale {
            lastScale = scale
            enqueue(.deviceScale(scale))
        }
        // A view point is a CSS pixel, whatever the device scale.
        let size = CGSize(width: bounds.width.rounded(.down), height: bounds.height.rounded(.down))
        if size != lastSize, size.width > 0, size.height > 0 {
            lastSize = size
            enqueue(.resize(width: Int(size.width), height: Int(size.height)))
        }
    }

    // MARK: Touch

    override func touchesBegan(_ touches: Set<UITouch>, with event: UIEvent?) {
        stopCoast()
        super.touchesBegan(touches, with: event)
    }

    /// The engine takes mouse input, so a tap is a move, a press and a release at one point.
    @objc private func tapped(_ tap: UITapGestureRecognizer) {
        let point = tap.location(in: self)
        enqueue(.pointerMove(point))
        enqueue(.pointerDown(point, .primary, []))
        enqueue(.pointerUp(point, .primary, []))
    }

    @objc private func panned(_ pan: UIPanGestureRecognizer) {
        let point = pan.location(in: self)
        switch pan.state {
        case .changed:
            // The content follows the finger. DOM deltas say how far the scroll offset moves.
            let moved = pan.translation(in: self)
            pan.setTranslation(.zero, in: self)
            enqueue(.scroll(at: point, deltaX: -moved.x, deltaY: -moved.y))
        case .ended:
            startCoast(at: point, velocity: pan.velocity(in: self))
        default:
            break
        }
    }

    private func startCoast(at point: CGPoint, velocity: CGPoint) {
        guard hypot(velocity.x, velocity.y) >= PageView.coastStopSpeed else {
            return
        }
        coastPoint = point
        coastVelocity = velocity
        let link = CADisplayLink(target: self, selector: #selector(coastStep))
        link.add(to: .main, forMode: .common)
        coast = link
    }

    private func stopCoast() {
        coast?.invalidate()
        coast = nil
    }

    @objc private func coastStep(_ link: CADisplayLink) {
        let seconds = link.targetTimestamp - link.timestamp
        enqueue(.scroll(at: coastPoint, deltaX: -coastVelocity.x * seconds, deltaY: -coastVelocity.y * seconds))
        let kept = pow(PageView.coastRate, seconds * 1000)
        coastVelocity = CGPoint(x: coastVelocity.x * kept, y: coastVelocity.y * kept)
        if hypot(coastVelocity.x, coastVelocity.y) < PageView.coastStopSpeed {
            stopCoast()
        }
    }

    // MARK: Keyboard

    override var canBecomeFirstResponder: Bool { true }

    @discardableResult
    override func becomeFirstResponder() -> Bool {
        let became = super.becomeFirstResponder()
        if became {
            onKeyboard(true)
        }
        return became
    }

    @discardableResult
    override func resignFirstResponder() -> Bool {
        let resigned = super.resignFirstResponder()
        if resigned {
            onKeyboard(false)
        }
        return resigned
    }

    // The engine does not report which element has focus, so the delete key always stays enabled.
    var hasText: Bool { true }

    // The page's own script decides what a field holds, so the keyboard must not rewrite what was typed.
    var autocorrectionType: UITextAutocorrectionType {
        get { .no }
        set {}
    }

    var autocapitalizationType: UITextAutocapitalizationType {
        get { .none }
        set {}
    }

    var spellCheckingType: UITextSpellCheckingType {
        get { .no }
        set {}
    }

    var smartQuotesType: UITextSmartQuotesType {
        get { .no }
        set {}
    }

    var smartDashesType: UITextSmartDashesType {
        get { .no }
        set {}
    }

    var smartInsertDeleteType: UITextSmartInsertDeleteType {
        get { .no }
        set {}
    }

    func insertText(_ text: String) {
        // The Return key sends a line feed, and a hardware keyboard sends a tab for Tab.
        var run = ""
        func flush() {
            if !run.isEmpty {
                enqueue(.text(run))
                run = ""
            }
        }
        for character in text {
            switch character {
            case "\n", "\r":
                flush()
                enqueue(.key("Enter", []))
            case "\t":
                flush()
                enqueue(.key("Tab", []))
            default:
                run.append(character)
            }
        }
        flush()
    }

    func deleteBackward() {
        enqueue(.key("Backspace", []))
    }
}
