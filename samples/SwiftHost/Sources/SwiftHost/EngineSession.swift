// SPDX-License-Identifier: Apache-2.0
import CStarling
import Foundation
import os

struct Frame: Sendable {
    /// Device pixels.
    let width: Int
    let height: Int
    /// Device pixels per CSS pixel.
    let scale: Double
    /// Top-down, straight-alpha RGBA, `width * 4` bytes per row.
    let pixels: Data
}

struct EngineError: Error, CustomStringConvertible {
    enum Code {
        case stopped
        case noPage
        case noTextFocus
        case other
    }

    let code: Code
    let description: String
}

struct Modifiers: OptionSet, Sendable {
    let rawValue: UInt32

    static let shift = Modifiers(rawValue: starling_modifier_shift)
    static let control = Modifiers(rawValue: starling_modifier_control)
    static let alt = Modifiers(rawValue: starling_modifier_alt)
    static let meta = Modifiers(rawValue: starling_modifier_meta)
}

enum PointerButton: Sendable {
    case primary
    case middle
    case secondary

    fileprivate var code: Int32 {
        switch self {
        case .primary: STARLING_BUTTON_PRIMARY
        case .middle: STARLING_BUTTON_MIDDLE
        case .secondary: STARLING_BUTTON_SECONDARY
        }
    }
}

/// One host event for the page. Points and sizes are in viewport CSS pixels, y down.
enum Input: Sendable {
    case navigate(String)
    case back
    case forward
    case reload
    case resize(width: Int, height: Int)
    /// Device pixels per CSS pixel.
    case deviceScale(Double)
    case pointerDown(CGPoint, PointerButton, Modifiers)
    case pointerUp(CGPoint, PointerButton, Modifiers)
    case pointerMove(CGPoint)
    /// Positive deltas move the content up and left, as DOM wheel deltas do.
    case scroll(at: CGPoint, deltaX: Double, deltaY: Double)
    case text(String)
    /// A DOM key name such as `Enter`, or one character.
    case key(String, Modifiers)
    /// Meta+C. The step reports the text when the page writes some to the session clipboard.
    case copy
    /// Meta+X, reported as `copy` is.
    case cut
    /// Meta+V, after the session clipboard takes the system text. Nil empties the session clipboard.
    case paste(String?)

    /// Whether the input replaces the page, so a failure belongs in the window, not the log.
    var isLoad: Bool {
        switch self {
        case .navigate, .back, .forward, .reload: true
        default: false
        }
    }

    var copies: Bool {
        switch self {
        case .copy, .cut: true
        default: false
        }
    }
}

struct PageState: Sendable, Equatable {
    /// Empty before the first load.
    let url: String
    let title: String
    let canGoBack: Bool
    let canGoForward: Bool
    /// True until the shown page fires load or its load stops. Each step runs part of that load.
    let loading: Bool

    static let noPage = PageState(url: "", title: "", canGoBack: false, canGoForward: false, loading: false)
}

/// The cursor the page asks for, folded to the cursors the host can show apart.
enum PageCursor: Sendable, Equatable {
    case arrow
    case hidden
    case pointer
    case text
    case verticalText
    case crosshair
    case grab
    case grabbing
    case notAllowed
    case copy
    case alias
    case contextMenu
    case columnResize
    case rowResize
    case resizeUp
    case resizeDown
    case resizeLeft
    case resizeRight

    fileprivate init(_ code: Int32) {
        self = switch code {
        case STARLING_CURSOR_NONE: .hidden
        case STARLING_CURSOR_POINTER: .pointer
        case STARLING_CURSOR_TEXT: .text
        case STARLING_CURSOR_VERTICAL_TEXT: .verticalText
        case STARLING_CURSOR_CROSSHAIR: .crosshair
        case STARLING_CURSOR_GRAB: .grab
        case STARLING_CURSOR_GRABBING: .grabbing
        case STARLING_CURSOR_NOT_ALLOWED, STARLING_CURSOR_NO_DROP: .notAllowed
        case STARLING_CURSOR_COPY: .copy
        case STARLING_CURSOR_ALIAS: .alias
        case STARLING_CURSOR_CONTEXT_MENU: .contextMenu
        case STARLING_CURSOR_COL_RESIZE, STARLING_CURSOR_EW_RESIZE: .columnResize
        case STARLING_CURSOR_ROW_RESIZE, STARLING_CURSOR_NS_RESIZE: .rowResize
        case STARLING_CURSOR_N_RESIZE: .resizeUp
        case STARLING_CURSOR_S_RESIZE: .resizeDown
        case STARLING_CURSOR_W_RESIZE: .resizeLeft
        case STARLING_CURSOR_E_RESIZE: .resizeRight
        default: .arrow
        }
    }
}

enum LoadOutcome: Sendable {
    case loaded
    case stopped
    case failed(String)

    /// Whether the page from before the load stayed.
    var kept: Bool {
        switch self {
        case .loaded: false
        case .stopped, .failed: true
        }
    }
}

struct StepResult: Sendable {
    /// Nil when the frame on screen is still current.
    let frame: Frame?
    /// Nil when the engine could not report it.
    let state: PageState?
    /// The cursor at the last pointer position. Nil when the engine could not report it.
    let cursor: PageCursor?
    /// The outcome of the last load in the step. Nil when the step had no load.
    let load: LoadOutcome?
    /// The text the last copy or cut in the step put on the session clipboard. Nil when none put text there.
    let copied: String?
    let errors: [EngineError]
}

/// One Starling page. Every engine call blocks, so the actor runs on its own queue, not the main thread.
/// The clients a Model Context Protocol server serves.
enum MCPAccess: Sendable {
    /// Only requests with the header `Authorization: Bearer <token>`.
    case bearer(String)
    /// Any process on the machine.
    case anonymous
}

/// What a running Model Context Protocol server has served: `starling_mcp_status` decoded.
struct MCPStatus: Decodable, Equatable, Sendable {
    struct Client: Decodable, Equatable, Sendable {
        /// What the client reported about itself. Nil when it sent nothing.
        let name: String?
        let version: String?
        let calls: Int
        /// Unix milliseconds.
        let lastSeen: Double
    }

    enum Entry: Decodable, Equatable, Sendable {
        case call(time: Double, client: String?, tool: String, summary: String?, failed: Bool, milliseconds: Int)
        case refusal(time: Double, userAgent: String?, wrongToken: Bool, count: Int)

        private enum Key: String, CodingKey {
            case time, kind, client, tool, summary, failed, ms, userAgent, reason, count
        }

        init(from decoder: Decoder) throws {
            let values = try decoder.container(keyedBy: Key.self)
            let time = try values.decode(Double.self, forKey: .time)
            switch try values.decode(String.self, forKey: .kind) {
            case "call":
                self = .call(
                    time: time,
                    client: try values.decodeIfPresent(String.self, forKey: .client),
                    tool: try values.decode(String.self, forKey: .tool),
                    summary: try values.decodeIfPresent(String.self, forKey: .summary),
                    failed: try values.decode(Bool.self, forKey: .failed),
                    milliseconds: try values.decode(Int.self, forKey: .ms))
            case "refusal":
                self = .refusal(
                    time: time,
                    userAgent: try values.decodeIfPresent(String.self, forKey: .userAgent),
                    wrongToken: try values.decodeIfPresent(String.self, forKey: .reason) == "wrongToken",
                    count: try values.decode(Int.self, forKey: .count))
            case let kind:
                throw DecodingError.dataCorruptedError(
                    forKey: .kind, in: values, debugDescription: "Unknown activity kind \(kind)")
            }
        }
    }

    let protocolVersion: String
    let refused: Int
    /// The most recently seen first.
    let clients: [Client]
    /// The newest first.
    let activity: [Entry]
}

/// Browser tools that do one kind of thing, such as navigation: `starling_mcp_tools` decoded.
struct MCPToolGroup: Decodable, Sendable {
    let group: String
    let names: [String]

    /// Every tool the server serves, in groups. Empty if the engine's answer does not decode.
    static func all() -> [MCPToolGroup] {
        var length = 0
        _ = starling_mcp_tools(nil, 0, &length)
        var buffer = [CChar](repeating: 0, count: length + 1)
        guard starling_mcp_tools(&buffer, buffer.count, &length) == 0 else {
            return []
        }
        let json = Data(buffer.prefix(length).map { UInt8(bitPattern: $0) })
        return (try? JSONDecoder().decode([MCPToolGroup].self, from: json)) ?? []
    }
}

actor EngineSession {
    private let queue = DispatchSerialQueue(label: "starling.session")
    private nonisolated(unsafe) let handle: OpaquePointer
    private let loadFrameSink: LoadFrameSink
    private var scale = 1.0

    /// The first frame of each load that has scripts, delivered while `step` still runs that load.
    nonisolated let loadFrames: AsyncStream<Frame>

    /// Set when the page has work that `runTasks` would run.
    nonisolated let wake = PageWake()

    nonisolated var unownedExecutor: UnownedSerialExecutor { queue.asUnownedSerialExecutor() }

    init(width: Int, height: Int) throws {
        guard let handle = starling_session_create(Int32(width), Int32(height)) else {
            // No session exists to hold the failure, so the engine keeps it for this thread.
            throw EngineError(
                code: .other,
                description: starling_last_error().map { String(cString: $0) } ?? "unknown engine failure")
        }
        let (frames, continuation) = AsyncStream.makeStream(of: Frame.self, bufferingPolicy: .bufferingNewest(1))
        let sink = LoadFrameSink(continuation)
        let receive: starling_load_frame_callback = { context, rgba, width, height in
            guard let context, let rgba else {
                return
            }
            Unmanaged<LoadFrameSink>.fromOpaque(context).takeUnretainedValue().receive(rgba, width, height)
        }
        // The session holds the sink strongly and destroys the engine session before releasing it.
        guard starling_set_load_frame_callback(handle, receive, Unmanaged.passUnretained(sink).toOpaque()) == 0 else {
            let failure = starling_last_error().map { String(cString: $0) } ?? "unknown engine failure"
            starling_session_destroy(handle)
            throw EngineError(code: .other, description: failure)
        }
        let signal: starling_work_queued_callback = { context in
            guard let context else {
                return
            }
            Unmanaged<PageWake>.fromOpaque(context).takeUnretainedValue().signal()
        }
        // The session holds the wake strongly and destroys the engine session before releasing it.
        guard starling_set_work_queued_callback(handle, signal, Unmanaged.passUnretained(wake).toOpaque()) == 0 else {
            let failure = starling_last_error().map { String(cString: $0) } ?? "unknown engine failure"
            starling_session_destroy(handle)
            throw EngineError(code: .other, description: failure)
        }
        self.handle = handle
        loadFrameSink = sink
        loadFrames = frames
    }

    deinit {
        starling_session_destroy(handle)
        loadFrameSink.continuation.finish()
    }

    /// Applies the inputs in order, runs due page work and paints if the frame is stale. A failed input does not stop the rest.
    func step(_ inputs: [Input]) -> StepResult {
        var errors: [EngineError] = []
        var load: LoadOutcome?
        var copied: String?
        for input in inputs {
            var changeCount: Int64?
            if input.copies {
                do throws(EngineError) {
                    changeCount = try clipboardChangeCount()
                } catch {
                    errors.append(error)
                }
            }
            let failure = apply(input) == 0 ? nil : lastFailure()
            if input.isLoad {
                load = switch failure?.code {
                case nil: .loaded
                case .stopped: .stopped
                default: .failed(failure?.description ?? "")
                }
            } else if let failure, !EngineSession.isRoutine(failure, of: input) {
                errors.append(EngineError(code: failure.code, description: "\(input): \(failure)"))
            }
            if let changeCount {
                // A page that cancels the copy and writes nothing leaves the count, so the system clipboard keeps its text.
                do throws(EngineError) {
                    if try clipboardChangeCount() != changeCount, let text = try clipboardText() {
                        copied = text
                    }
                } catch {
                    errors.append(error)
                }
            }
        }
        if starling_advance(handle) != 0 {
            let failure = lastFailure()
            if failure.code != .noPage {
                errors.append(EngineError(code: failure.code, description: "advance: \(failure)"))
            }
        }
        var cursor: PageCursor?
        var cursorCode: Int32 = 0
        if starling_cursor(handle, &cursorCode) == 0 {
            cursor = PageCursor(cursorCode)
        } else {
            let failure = lastFailure()
            errors.append(EngineError(code: failure.code, description: "cursor: \(failure)"))
        }
        var state: PageState?
        var frame: Frame?
        do throws(EngineError) {
            state = try readState()
            switch starling_needs_render(handle) {
            case 0: break
            case 1: frame = try render()
            default: throw lastFailure()
            }
        } catch {
            errors.append(error)
        }
        return StepResult(frame: frame, state: state, cursor: cursor, load: load, copied: copied, errors: errors)
    }

    /// Runs the work queued for the page without a frame. It paints nothing; the next `step` renders.
    func runTasks() -> StepResult {
        var errors: [EngineError] = []
        if starling_run_tasks(handle) != 0 {
            let failure = lastFailure()
            if failure.code != .noPage {
                errors.append(EngineError(code: failure.code, description: "run tasks: \(failure)"))
            }
        }
        var state: PageState?
        do throws(EngineError) {
            state = try readState()
        } catch {
            errors.append(error)
        }
        return StepResult(frame: nil, state: state, cursor: nil, load: nil, copied: nil, errors: errors)
    }

    /// Lets an agent drive this page over the Model Context Protocol at `url`, an http URL on a loopback host.
    /// The engine serves it on its own threads, for the clients `access` names.
    func startMCP(at url: String, access: MCPAccess) throws(EngineError) {
        let status = switch access {
        case .bearer(let token): starling_mcp_start(handle, url, token)
        case .anonymous: starling_mcp_start_anonymous(handle, url)
        }
        guard status == 0 else {
            throw lastFailure()
        }
    }

    /// Stops the Model Context Protocol server after its tool calls in flight end.
    func stopMCP() throws(EngineError) {
        guard starling_mcp_stop(handle) == 0 else {
            throw lastFailure()
        }
    }

    /// Changes the clients the running server serves from its next request on. The engine allows this call from
    /// any thread, so it does not wait for a load.
    nonisolated func setMCPAccess(_ access: MCPAccess) throws(EngineError) {
        let status = switch access {
        case .bearer(let token): starling_mcp_set_token(handle, token)
        case .anonymous: starling_mcp_set_anonymous(handle)
        }
        guard status == 0 else {
            throw EngineSession.threadFailure()
        }
    }

    /// The running server's clients, latest calls and refusals. Nil when the server is not running. The engine
    /// allows this call from any thread.
    nonisolated func mcpStatus() -> MCPStatus? {
        var length = 0
        var buffer = [CChar](repeating: 0, count: 16 * 1024)
        // The status can grow between the sizing call and the read, so a second short buffer sizes again.
        for _ in 0..<3 {
            if starling_mcp_status(handle, &buffer, buffer.count, &length) == 0 {
                let json = Data(buffer.prefix(length).map { UInt8(bitPattern: $0) })
                return try? JSONDecoder().decode(MCPStatus.self, from: json)
            }
            guard length >= buffer.count else {
                return nil
            }
            buffer = [CChar](repeating: 0, count: length + 1024)
        }
        return nil
    }

    /// The failure of a call that sets only this thread's error.
    private nonisolated static func threadFailure() -> EngineError {
        EngineError(code: .other, description: starling_last_error().map { String(cString: $0) } ?? "unknown engine failure")
    }

    /// Cancels the load in flight. The engine allows this call from another thread while a load blocks.
    nonisolated func stop() {
        starling_stop(handle)
    }

    /// Whether a failed input is expected in normal use, so it stays out of the log.
    private static func isRoutine(_ failure: EngineError, of input: Input) -> Bool {
        switch (failure.code, input) {
        // The engine does not record a failed pointer up, so the code read after one is from an earlier call.
        case (_, .pointerUp): false
        case (.noPage, _), (.noTextFocus, .text): true
        default: false
        }
    }

    private func readState() throws(EngineError) -> PageState {
        let back = starling_can_go_back(handle)
        let forward = starling_can_go_forward(handle)
        let loading = starling_loading(handle)
        guard back >= 0, forward >= 0, loading >= 0, let url = readText(starling_url), let title = readText(starling_title) else {
            throw lastFailure()
        }
        return PageState(url: url, title: title, canGoBack: back == 1, canGoForward: forward == 1, loading: loading == 1)
    }

    /// Nil when the engine call fails with a buffer that is large enough.
    private func readText(
        _ read: (OpaquePointer?, UnsafeMutablePointer<CChar>?, Int, UnsafeMutablePointer<Int>?) -> Int32
    ) -> String? {
        var length = 0
        var buffer = [CChar](repeating: 0, count: 1024)
        if read(handle, &buffer, buffer.count, &length) != 0 {
            // A failed call still reports the length, so one larger buffer is enough.
            guard length >= buffer.count else {
                return nil
            }
            buffer = [CChar](repeating: 0, count: length + 1)
            guard read(handle, &buffer, buffer.count, &length) == 0 else {
                return nil
            }
        }
        return String(decoding: buffer.prefix(length).map { UInt8(bitPattern: $0) }, as: UTF8.self)
    }

    private func clipboardChangeCount() throws(EngineError) -> Int64 {
        var count: Int64 = 0
        guard starling_clipboard_change_count(handle, &count) == 0 else {
            throw lastFailure()
        }
        return count
    }

    /// Nil when the session clipboard holds no plain text.
    private func clipboardText() throws(EngineError) -> String? {
        var length = 0
        var buffer = [CChar](repeating: 0, count: 1024)
        var status = starling_clipboard_text(handle, &buffer, buffer.count, &length)
        if status < 0, length >= buffer.count {
            buffer = [CChar](repeating: 0, count: length + 1)
            status = starling_clipboard_text(handle, &buffer, buffer.count, &length)
        }
        switch status {
        case 0:
            return nil
        case 1:
            return String(decoding: buffer.prefix(length).map { UInt8(bitPattern: $0) }, as: UTF8.self)
        default:
            throw lastFailure()
        }
    }

    private func apply(_ input: Input) -> Int32 {
        switch input {
        case .navigate(let url):
            return starling_navigate(handle, url)
        case .back:
            return starling_back(handle)
        case .forward:
            return starling_forward(handle)
        case .reload:
            return starling_reload(handle)
        case .resize(let width, let height):
            return starling_resize(handle, Int32(width), Int32(height))
        case .deviceScale(let newScale):
            let status = starling_set_device_scale(handle, newScale)
            if status == 0 {
                scale = newScale
                loadFrameSink.scale.withLock { $0 = newScale }
            }
            return status
        case .pointerDown(let point, let button, let modifiers):
            return starling_pointer_down(handle, point.x, point.y, button.code, modifiers.rawValue)
        case .pointerUp(let point, let button, let modifiers):
            return starling_pointer_up(handle, point.x, point.y, button.code, modifiers.rawValue)
        case .pointerMove(let point):
            return starling_pointer_move(handle, point.x, point.y)
        case .scroll(let point, let deltaX, let deltaY):
            return starling_scroll(handle, point.x, point.y, deltaX, deltaY)
        case .text(let text):
            return starling_type_text(handle, text)
        case .key(let name, let modifiers):
            return starling_press_key_with_modifiers(handle, name, modifiers.rawValue)
        case .copy:
            return starling_press_key_with_modifiers(handle, "c", Modifiers.meta.rawValue)
        case .cut:
            return starling_press_key_with_modifiers(handle, "x", Modifiers.meta.rawValue)
        case .paste(let text):
            guard starling_set_clipboard_text(handle, text) == 0 else {
                return -1
            }
            return starling_press_key_with_modifiers(handle, "v", Modifiers.meta.rawValue)
        }
    }

    private func render() throws(EngineError) -> Frame {
        var width: Int32 = 0
        var height: Int32 = 0
        guard starling_frame_size(handle, &width, &height) == 0 else {
            throw lastFailure()
        }
        var pixels = Data(count: Int(width) * Int(height) * 4)
        let status = pixels.withUnsafeMutableBytes { buffer in
            starling_render(handle, buffer.bindMemory(to: UInt8.self).baseAddress, buffer.count, &width, &height)
        }
        guard status == 0 else {
            throw lastFailure()
        }
        return Frame(width: Int(width), height: Int(height), scale: scale, pixels: pixels)
    }

    /// The session's last failure. The next failed call replaces it, so read it straight after a call returns -1.
    private func lastFailure() -> EngineError {
        let code: EngineError.Code = switch starling_session_error_code(handle) {
        case STARLING_ERROR_STOPPED: .stopped
        case STARLING_ERROR_NO_PAGE: .noPage
        case STARLING_ERROR_NO_TEXT_FOCUS: .noTextFocus
        default: .other
        }
        let text = readText(starling_session_error) ?? ""
        return EngineError(code: code, description: text.isEmpty ? "unknown engine failure" : text)
    }
}

/// Copies each load frame out of the engine's buffer. The engine calls `receive` on its own thread.
private final class LoadFrameSink: Sendable {
    let continuation: AsyncStream<Frame>.Continuation
    /// Device pixels per CSS pixel of the frames the engine paints.
    let scale = OSAllocatedUnfairLock(initialState: 1.0)

    init(_ continuation: AsyncStream<Frame>.Continuation) {
        self.continuation = continuation
    }

    func receive(_ rgba: UnsafePointer<UInt8>, _ width: Int32, _ height: Int32) {
        let pixels = Data(bytes: rgba, count: Int(width) * Int(height) * 4)
        continuation.yield(Frame(
            width: Int(width), height: Int(height), scale: scale.withLock { $0 }, pixels: pixels))
    }
}

/// Wakes the pump when the engine has queued work for the page. The engine signals from any of its threads.
final class PageWake: Sendable {
    private struct State {
        var pending = false
        var waiter: (id: Int, continuation: CheckedContinuation<Bool, Never>)?
        var lastID = 0
        var lastExpired = 0
    }

    private let state = OSAllocatedUnfairLock(initialState: State())

    /// Resumes the waiting pump, or keeps the wake for its next wait.
    func signal() {
        let waiter = state.withLock { state in
            guard let waiter = state.waiter else {
                state.pending = true
                return nil as CheckedContinuation<Bool, Never>?
            }
            state.waiter = nil
            return waiter.continuation
        }
        waiter?.resume(returning: true)
    }

    /// Drops a wake that the next frame makes unneeded, because a frame runs the queued work too.
    func clear() {
        state.withLock { $0.pending = false }
    }

    /// True when woken, and false at `deadline`. Takes the wake it returns for.
    @discardableResult
    func wait(until deadline: ContinuousClock.Instant) async -> Bool {
        let id = state.withLock { state in
            state.lastID += 1
            return state.lastID
        }
        let timer = Task { [self] in
            guard (try? await Task.sleep(until: deadline, clock: .continuous)) != nil else {
                return
            }
            expire(id)
        }
        defer { timer.cancel() }
        return await withCheckedContinuation { continuation in
            let now = state.withLock { state -> Bool? in
                if state.pending {
                    state.pending = false
                    return true
                }
                if state.lastExpired >= id {
                    return false
                }
                state.waiter = (id, continuation)
                return nil
            }
            if let now {
                continuation.resume(returning: now)
            }
        }
    }

    private func expire(_ id: Int) {
        let waiter = state.withLock { state in
            state.lastExpired = max(state.lastExpired, id)
            guard let waiter = state.waiter, waiter.id == id else {
                return nil as CheckedContinuation<Bool, Never>?
            }
            state.waiter = nil
            return waiter.continuation
        }
        waiter?.resume(returning: false)
    }
}
