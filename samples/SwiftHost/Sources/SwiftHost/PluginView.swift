// SPDX-License-Identifier: Apache-2.0
import AppKit

/// Shows a WebAssembly plugin. The plugin changes only in response to input, so the view has no frame timer.
@MainActor
final class PluginView: NSView {
    private let session: PluginSession
    private var pending: [PluginInput] = []
    private var stepping = false
    /// Receives each address the plugin asks the host to open, unchecked.
    var onOpenRequest: ((String) -> Void)?

    init(frame: NSRect, session: PluginSession) {
        self.session = session
        super.init(frame: frame)
        wantsLayer = true
        // The view is flipped, so the layer's bottom is the top of the plugin.
        layer?.contentsGravity = .bottomLeft
        layer?.masksToBounds = true
        layer?.backgroundColor = Theme.bg.cgColor
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    // A flipped view has its origin at the top left, like the plugin's CSS pixels.
    override var isFlipped: Bool { true }

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func setFrameSize(_ newSize: NSSize) {
        super.setFrameSize(newSize)
        let width = Int(newSize.width)
        let height = Int(newSize.height)
        if width > 0, height > 0 {
            enqueue(.resize(width: width, height: height))
        }
    }

    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        sendDeviceScale()
    }

    override func viewDidChangeBackingProperties() {
        super.viewDidChangeBackingProperties()
        sendDeviceScale()
    }

    override func mouseDown(with event: NSEvent) {
        enqueue(.pointerDown(convert(event.locationInWindow, from: nil)))
    }

    private func sendDeviceScale() {
        if let window {
            enqueue(.deviceScale(window.backingScaleFactor))
        }
    }

    /// One plugin call runs at a time. Inputs that arrive during a step go to the plugin together in the next one.
    private func enqueue(_ input: PluginInput) {
        pending.append(input)
        guard !stepping else {
            return
        }
        stepping = true
        Task {
            while !pending.isEmpty {
                let inputs = pending
                pending.removeAll()
                let result = await session.step(inputs)
                for error in result.errors {
                    FileHandle.standardError.write(Data("starling plugin: \(error)\n".utf8))
                }
                if let frame = result.frame {
                    layer?.show(frame)
                }
                if let url = result.openRequest {
                    onOpenRequest?(url)
                }
            }
            stepping = false
        }
    }
}
