// SPDX-License-Identifier: Apache-2.0
import AppKit

/// A square chrome button with hover and press fills and a dimmed disabled state.
@MainActor
final class IconButton: NSView {
    static let side: CGFloat = 34

    var icon: Icon {
        didSet { needsDisplay = true }
    }

    var isEnabled = true {
        didSet {
            alphaValue = isEnabled ? 1 : 0.35
            needsDisplay = true
        }
    }

    /// A toggle that is on draws in the accent color.
    var isOn = false {
        didSet {
            setAccessibilityValue(isOn)
            needsDisplay = true
        }
    }

    var onClick: () -> Void = {}

    private var hovered = false
    private var pressed = false

    init(icon: Icon, label: String) {
        self.icon = icon
        super.init(frame: NSRect(x: 0, y: 0, width: IconButton.side, height: IconButton.side))
        translatesAutoresizingMaskIntoConstraints = false
        widthAnchor.constraint(equalToConstant: IconButton.side).isActive = true
        heightAnchor.constraint(equalToConstant: IconButton.side).isActive = true
        addTrackingArea(NSTrackingArea(
            rect: .zero, options: [.mouseEnteredAndExited, .activeInKeyWindow, .inVisibleRect], owner: self))
        setAccessibilityElement(true)
        setAccessibilityRole(.button)
        setAccessibilityLabel(label)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    override var isFlipped: Bool { true }

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func draw(_ dirtyRect: NSRect) {
        guard let context = NSGraphicsContext.current?.cgContext else {
            return
        }
        if isOn {
            Theme.accentBg.setFill()
            NSBezierPath(roundedRect: bounds, xRadius: 9, yRadius: 9).fill()
        }
        if isEnabled, pressed || hovered {
            (pressed ? Theme.press : Theme.hover).setFill()
            NSBezierPath(roundedRect: bounds, xRadius: 9, yRadius: 9).fill()
        }
        icon.stroke(in: bounds, color: isOn ? Theme.accent : Theme.text2, context: context)
    }

    override func mouseEntered(with event: NSEvent) {
        hovered = true
        needsDisplay = true
    }

    override func mouseExited(with event: NSEvent) {
        hovered = false
        needsDisplay = true
    }

    override func mouseDown(with event: NSEvent) {
        pressed = true
        needsDisplay = true
    }

    override func mouseUp(with event: NSEvent) {
        pressed = false
        needsDisplay = true
        if isEnabled, bounds.contains(convert(event.locationInWindow, from: nil)) {
            onClick()
        }
    }
}
