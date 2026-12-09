// SPDX-License-Identifier: Apache-2.0
import AppKit

/// A square chrome button with hover and press fills and a dimmed disabled state.
@MainActor
final class IconButton: NSView {
    static let toolbarSide: CGFloat = 34

    var icon: Icon {
        didSet { needsDisplay = true }
    }

    var isEnabled = true {
        didSet {
            alphaValue = isEnabled ? 1 : 0.35
            needsDisplay = true
        }
    }

    /// Draws the accent fill, as for a button whose panel is open.
    var isSelected = false {
        didSet { needsDisplay = true }
    }

    /// The icon's color. Nil draws `Theme.text2`.
    var tint: NSColor? {
        didSet { needsDisplay = true }
    }

    var onClick: () -> Void = {}

    private var hovered = false
    private var pressed = false

    init(icon: Icon, label: String, side: CGFloat) {
        self.icon = icon
        super.init(frame: NSRect(x: 0, y: 0, width: side, height: side))
        translatesAutoresizingMaskIntoConstraints = false
        widthAnchor.constraint(equalToConstant: side).isActive = true
        heightAnchor.constraint(equalToConstant: side).isActive = true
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
        let radius = bounds.width > 32 ? 9.0 : 6.0
        if isSelected {
            Theme.accentBg.setFill()
            NSBezierPath(roundedRect: bounds, xRadius: radius, yRadius: radius).fill()
        }
        if isEnabled, pressed || hovered {
            (pressed ? Theme.press : Theme.hover).setFill()
            NSBezierPath(roundedRect: bounds, xRadius: radius, yRadius: radius).fill()
        }
        icon.stroke(in: bounds, color: tint ?? Theme.text2, context: context)
    }

    override func accessibilityPerformPress() -> Bool {
        guard isEnabled else {
            return false
        }
        onClick()
        return true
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
