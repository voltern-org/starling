// SPDX-License-Identifier: Apache-2.0
import CStarling
import Foundation

/// One host event for a WebAssembly plugin. Points and sizes are in CSS pixels, y down.
enum PluginInput: Sendable {
    case resize(width: Int, height: Int)
    /// Device pixels per CSS pixel.
    case deviceScale(Double)
    case pointerDown(CGPoint)
}

struct PluginStep: Sendable {
    /// Nil when the frame on screen is still current.
    let frame: Frame?
    /// The address the plugin asked the host to open during the step, unchecked. Nil when it asked for none.
    let openRequest: String?
    let errors: [EngineError]
}

/// One WebAssembly plugin that Starling paints from draw operations. Calls block, so the actor runs on its own queue.
actor PluginSession {
    private let queue = DispatchSerialQueue(label: "starling.plugin")
    private nonisolated(unsafe) let handle: OpaquePointer
    private var scale = 1.0

    nonisolated var unownedExecutor: UnownedSerialExecutor { queue.asUnownedSerialExecutor() }

    init(path: String, width: Int, height: Int) throws {
        guard let handle = starling_plugin_create(path, Int32(width), Int32(height)) else {
            throw PluginSession.lastError()
        }
        self.handle = handle
    }

    deinit {
        starling_plugin_destroy(handle)
    }

    func step(_ inputs: [PluginInput]) -> PluginStep {
        var errors: [EngineError] = []
        for input in inputs {
            let status: Int32
            switch input {
            case .resize(let width, let height):
                status = starling_plugin_resize(handle, Int32(width), Int32(height))
            case .deviceScale(let newScale):
                status = starling_plugin_set_device_scale(handle, newScale)
                if status == 0 {
                    scale = newScale
                }
            case .pointerDown(let point):
                status = starling_plugin_pointer_down(handle, point.x, point.y)
            }
            if status != 0 {
                errors.append(PluginSession.lastError())
            }
        }
        var openRequest: String?
        do {
            openRequest = try takeOpenRequest()
        } catch {
            errors.append(error)
        }
        do {
            return PluginStep(frame: try render(), openRequest: openRequest, errors: errors)
        } catch {
            return PluginStep(frame: nil, openRequest: openRequest, errors: errors + [error])
        }
    }

    private func takeOpenRequest() throws(EngineError) -> String? {
        var length = 0
        var buffer = [CChar](repeating: 0, count: 1024)
        if starling_plugin_take_open_request(handle, &buffer, buffer.count, &length) != 0 {
            // A failed call keeps the request and reports its length, so one larger buffer is enough.
            guard length >= buffer.count else {
                throw PluginSession.lastError()
            }
            buffer = [CChar](repeating: 0, count: length + 1)
            guard starling_plugin_take_open_request(handle, &buffer, buffer.count, &length) == 0 else {
                throw PluginSession.lastError()
            }
        }
        guard length > 0 else {
            return nil
        }
        return String(decoding: buffer.prefix(length).map { UInt8(bitPattern: $0) }, as: UTF8.self)
    }

    private func render() throws(EngineError) -> Frame? {
        let needed = starling_plugin_needs_render(handle)
        guard needed >= 0 else {
            throw PluginSession.lastError()
        }
        guard needed == 1 else {
            return nil
        }
        var width: Int32 = 0
        var height: Int32 = 0
        guard starling_plugin_frame_size(handle, &width, &height) == 0 else {
            throw PluginSession.lastError()
        }
        var pixels = Data(count: Int(width) * Int(height) * 4)
        let status = pixels.withUnsafeMutableBytes { buffer in
            starling_plugin_render(
                handle, buffer.bindMemory(to: UInt8.self).baseAddress, buffer.count, &width, &height)
        }
        guard status == 0 else {
            throw PluginSession.lastError()
        }
        return Frame(width: Int(width), height: Int(height), scale: scale, pixels: pixels)
    }

    private static func lastError() -> EngineError {
        EngineError(
            code: .other,
            description: starling_last_error().map { String(cString: $0) } ?? "unknown plugin failure")
    }
}
