// SPDX-License-Identifier: Apache-2.0
import AppKit

/// The MCP sidebar's colors beyond the shared chrome tokens, and its text and row builders.
@MainActor
enum Panel {
    static let bg = rgb(0x1c1b1e)
    static let rule = NSColor(white: 1, alpha: 0.08)
    static let edge = NSColor(white: 1, alpha: 0.10)
    static let outline = NSColor(white: 1, alpha: 0.14)
    /// Small labels. `Theme.muted` is below 4.5:1 on the sidebar.
    static let label = rgb(0x9a9894)
    static let value = rgb(0xd6d4d1)
    static let mask = rgb(0x8d8b90)
    static let selected = rgb(0x3a393e)
    static let switchOn = rgb(0x5fa37d)
    static let switchOff = rgb(0x3d3c41)
    static let knob = rgb(0xf4f3f1)
    static let chip = rgb(0xa6dbbd)
    static let onAccent = rgb(0x10241a)
    static let danger = rgb(0xf29aa2)
    static let dangerText = rgb(0xef8a93)
    static let dangerFill = NSColor(srgbRed: 239 / 255, green: 111 / 255, blue: 122 / 255, alpha: 0.10)
    static let dangerSelected = NSColor(srgbRed: 239 / 255, green: 111 / 255, blue: 122 / 255, alpha: 0.18)
    static let dangerEdge = NSColor(srgbRed: 239 / 255, green: 111 / 255, blue: 122 / 255, alpha: 0.35)

    private static func rgb(_ hex: UInt32) -> NSColor {
        NSColor(
            srgbRed: CGFloat((hex >> 16) & 0xFF) / 255,
            green: CGFloat((hex >> 8) & 0xFF) / 255,
            blue: CGFloat(hex & 0xFF) / 255,
            alpha: 1)
    }

    static func text(_ string: String, _ font: NSFont, _ color: NSColor) -> NSTextField {
        let field = NSTextField(labelWithString: string)
        field.font = font
        field.textColor = color
        field.lineBreakMode = .byTruncatingTail
        field.translatesAutoresizingMaskIntoConstraints = false
        field.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        return field
    }

    /// Views left to right. The view with the lowest horizontal hugging priority takes the spare width.
    static func row(_ views: [NSView], spacing: CGFloat) -> NSStackView {
        let row = NSStackView(views: views)
        row.translatesAutoresizingMaskIntoConstraints = false
        row.distribution = .fill
        row.spacing = spacing
        return row
    }

    /// Empty space that takes a row's spare width.
    static func spacer() -> NSView {
        let view = NSView()
        view.translatesAutoresizingMaskIntoConstraints = false
        view.setContentHuggingPriority(.init(1), for: .horizontal)
        view.setContentCompressionResistancePriority(.init(1), for: .horizontal)
        return view
    }

    /// Label and value rows, as in a description list.
    static func rows(_ rows: [(String, NSView)]) -> NSGridView {
        let grid = NSGridView(views: rows.map { row in
            let name = text(row.0, Theme.sans(12), label)
            name.setContentHuggingPriority(.required, for: .horizontal)
            name.setContentCompressionResistancePriority(.required, for: .horizontal)
            row.1.setContentHuggingPriority(.init(1), for: .horizontal)
            return [name, row.1]
        })
        grid.translatesAutoresizingMaskIntoConstraints = false
        grid.columnSpacing = 16
        grid.rowSpacing = 4
        grid.column(at: 0).xPlacement = .leading
        grid.column(at: 1).xPlacement = .fill
        grid.rowAlignment = .firstBaseline
        return grid
    }
}

/// Views top to bottom, each as wide as the column less its insets.
@MainActor
final class Column: NSStackView {
    init(_ views: [NSView], spacing: CGFloat, insets: NSEdgeInsets) {
        super.init(frame: .zero)
        orientation = .vertical
        alignment = .leading
        self.spacing = spacing
        edgeInsets = insets
        translatesAutoresizingMaskIntoConstraints = false
        setHuggingPriority(.required, for: .vertical)
        replace(with: views)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    func replace(with views: [NSView]) {
        for view in arrangedSubviews {
            removeArrangedSubview(view)
            view.removeFromSuperview()
        }
        for view in views {
            addArrangedSubview(view)
            view.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -edgeInsets.right).isActive = true
        }
    }
}

/// A section under a hairline, as in the sidebar.
@MainActor
final class RuledColumn: NSView {
    let column: Column

    init(_ views: [NSView], spacing: CGFloat, insets: NSEdgeInsets) {
        column = Column(views, spacing: spacing, insets: insets)
        super.init(frame: .zero)
        translatesAutoresizingMaskIntoConstraints = false
        addSubview(column)
        NSLayoutConstraint.activate([
            column.topAnchor.constraint(equalTo: topAnchor),
            column.bottomAnchor.constraint(equalTo: bottomAnchor),
            column.leadingAnchor.constraint(equalTo: leadingAnchor),
            column.trailingAnchor.constraint(equalTo: trailingAnchor),
        ])
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    override var isFlipped: Bool { true }

    override func draw(_ dirtyRect: NSRect) {
        Panel.rule.setFill()
        NSRect(x: 0, y: 0, width: bounds.width, height: 1).fill()
    }
}

/// A view that draws a fill, an optional border and a corner radius behind its subviews.
@MainActor
final class Card: NSView {
    init(fill: NSColor, border: NSColor?, radius: CGFloat) {
        super.init(frame: .zero)
        translatesAutoresizingMaskIntoConstraints = false
        wantsLayer = true
        layer?.backgroundColor = fill.cgColor
        layer?.cornerRadius = radius
        if let border {
            layer?.borderColor = border.cgColor
            layer?.borderWidth = 1
        }
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    /// Wraps `content` with `padding` on each side.
    static func around(_ content: NSView, fill: NSColor, border: NSColor?, radius: CGFloat, padding: NSEdgeInsets) -> Card {
        let card = Card(fill: fill, border: border, radius: radius)
        content.translatesAutoresizingMaskIntoConstraints = false
        card.addSubview(content)
        NSLayoutConstraint.activate([
            content.topAnchor.constraint(equalTo: card.topAnchor, constant: padding.top),
            content.bottomAnchor.constraint(equalTo: card.bottomAnchor, constant: -padding.bottom),
            content.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: padding.left),
            content.trailingAnchor.constraint(equalTo: card.trailingAnchor, constant: -padding.right),
        ])
        return card
    }
}

/// A small rounded label, such as a URL scheme or a tool name.
@MainActor
func chip(_ text: String, color: NSColor, fill: NSColor) -> NSView {
    let label = Panel.text(text, Theme.mono(11), color)
    label.setContentCompressionResistancePriority(.required, for: .horizontal)
    return Card.around(label, fill: fill, border: nil, radius: 5, padding: NSEdgeInsets(top: 2, left: 7, bottom: 2, right: 7))
}

/// Subviews left to right, wrapping to new rows at the view's width.
@MainActor
final class FlowView: NSView {
    private let spacing: CGFloat
    private var height: CGFloat = 0

    init(_ views: [NSView], spacing: CGFloat) {
        self.spacing = spacing
        super.init(frame: .zero)
        translatesAutoresizingMaskIntoConstraints = false
        for view in views {
            view.translatesAutoresizingMaskIntoConstraints = true
            addSubview(view)
        }
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    override var isFlipped: Bool { true }

    override var intrinsicContentSize: NSSize { NSSize(width: NSView.noIntrinsicMetric, height: height) }

    override func layout() {
        super.layout()
        var x: CGFloat = 0
        var y: CGFloat = 0
        var line: CGFloat = 0
        for view in subviews {
            let size = view.fittingSize
            if x > 0, x + size.width > bounds.width {
                x = 0
                y += line + spacing
                line = 0
            }
            view.frame = NSRect(x: x, y: y, width: size.width, height: size.height)
            x += size.width + spacing
            line = max(line, size.height)
        }
        let fitted = subviews.isEmpty ? 0 : y + line
        if fitted != height {
            height = fitted
            invalidateIntrinsicContentSize()
        }
    }
}

/// A clickable view with hover feedback that VoiceOver can press.
@MainActor
class PressableView: NSView {
    var onClick: () -> Void = {}
    var isEnabled = true {
        didSet {
            alphaValue = isEnabled ? 1 : 0.5
            setAccessibilityEnabled(isEnabled)
        }
    }

    private(set) var hovered = false

    override init(frame: NSRect) {
        super.init(frame: frame)
        translatesAutoresizingMaskIntoConstraints = false
        addTrackingArea(NSTrackingArea(
            rect: .zero, options: [.mouseEnteredAndExited, .activeInKeyWindow, .inVisibleRect], owner: self))
        setAccessibilityElement(true)
        setAccessibilityRole(.button)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    override var isFlipped: Bool { true }

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func mouseEntered(with event: NSEvent) {
        hovered = true
        needsDisplay = true
    }

    override func mouseExited(with event: NSEvent) {
        hovered = false
        needsDisplay = true
    }

    override func mouseUp(with event: NSEvent) {
        if isEnabled, bounds.contains(convert(event.locationInWindow, from: nil)) {
            onClick()
        }
    }

    override func accessibilityPerformPress() -> Bool {
        guard isEnabled else {
            return false
        }
        onClick()
        return true
    }
}

/// The server's on and off switch.
@MainActor
final class ToggleSwitch: PressableView {
    var isOn = false {
        didSet {
            setAccessibilityValue(isOn ? 1 : 0)
            needsDisplay = true
        }
    }

    init(label: String) {
        super.init(frame: NSRect(x: 0, y: 0, width: 40, height: 24))
        widthAnchor.constraint(equalToConstant: 40).isActive = true
        heightAnchor.constraint(equalToConstant: 24).isActive = true
        setAccessibilityRole(.checkBox)
        setAccessibilitySubrole(.switch)
        setAccessibilityLabel(label)
        setAccessibilityValue(0)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    override func draw(_ dirtyRect: NSRect) {
        (isOn ? Panel.switchOn : Panel.switchOff).setFill()
        NSBezierPath(roundedRect: bounds, xRadius: 12, yRadius: 12).fill()
        Panel.knob.setFill()
        NSBezierPath(ovalIn: NSRect(x: isOn ? 19 : 3, y: 3, width: 18, height: 18)).fill()
    }
}

/// A button with a title and an optional icon before it.
@MainActor
final class TextButton: PressableView {
    struct Look {
        let fill: NSColor
        let hoverFill: NSColor
        let border: NSColor?
        let text: NSColor
        let font: NSFont
    }

    var title: String {
        didSet {
            setAccessibilityLabel(title)
            invalidateIntrinsicContentSize()
            needsDisplay = true
        }
    }

    var look: Look {
        didSet { needsDisplay = true }
    }

    private let icon: Icon?
    private let height: CGFloat

    init(title: String, icon: Icon?, look: Look, height: CGFloat) {
        self.title = title
        self.icon = icon
        self.look = look
        self.height = height
        super.init(frame: .zero)
        heightAnchor.constraint(equalToConstant: height).isActive = true
        setAccessibilityLabel(title)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    override var intrinsicContentSize: NSSize {
        let textWidth = (title as NSString).size(withAttributes: [.font: look.font]).width
        return NSSize(width: ceil(textWidth) + 24 + (icon == nil ? 0 : 24), height: height)
    }

    override func draw(_ dirtyRect: NSRect) {
        guard let context = NSGraphicsContext.current?.cgContext else {
            return
        }
        let shape = NSBezierPath(roundedRect: bounds.insetBy(dx: 0.5, dy: 0.5), xRadius: 7.5, yRadius: 7.5)
        (hovered && isEnabled ? look.hoverFill : look.fill).setFill()
        shape.fill()
        if let border = look.border {
            border.setStroke()
            shape.lineWidth = 1
            shape.stroke()
        }
        let attributes: [NSAttributedString.Key: Any] = [.font: look.font, .foregroundColor: look.text]
        let size = (title as NSString).size(withAttributes: attributes)
        let iconWidth: CGFloat = icon == nil ? 0 : 24
        var x = (bounds.width - size.width - iconWidth) / 2
        if let icon {
            icon.stroke(in: CGRect(x: x, y: (bounds.height - 16) / 2, width: 16, height: 16), color: look.text, context: context)
            x += iconWidth
        }
        (title as NSString).draw(at: NSPoint(x: x, y: (bounds.height - size.height) / 2), withAttributes: attributes)
    }
}

/// A row that shows or hides the view below it: a chevron, a name and a count.
@MainActor
final class DisclosureRow: PressableView {
    var isExpanded = false {
        didSet {
            setAccessibilityExpanded(isExpanded)
            needsDisplay = true
        }
    }

    private let name: String
    private let count: String

    init(name: String, count: String) {
        self.name = name
        self.count = count
        super.init(frame: .zero)
        heightAnchor.constraint(equalToConstant: 28).isActive = true
        setAccessibilityRole(.disclosureTriangle)
        setAccessibilityLabel("\(name), \(count)")
        setAccessibilityExpanded(false)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    override func draw(_ dirtyRect: NSRect) {
        guard let context = NSGraphicsContext.current?.cgContext else {
            return
        }
        if hovered {
            Theme.hover.setFill()
            NSBezierPath(roundedRect: bounds, xRadius: 6, yRadius: 6).fill()
        }
        let chevron = Icon(pathData: (isExpanded ? Icon.chevronDown : Icon.chevronRight).pathData, grid: 16, lineWidth: 1.8, size: 12)
        chevron.stroke(in: CGRect(x: 0, y: (bounds.height - 12) / 2, width: 12, height: 12), color: Panel.label, context: context)
        let nameAttributes: [NSAttributedString.Key: Any] = [.font: Theme.sans(13), .foregroundColor: Theme.text]
        let nameSize = (name as NSString).size(withAttributes: nameAttributes)
        (name as NSString).draw(at: NSPoint(x: 18, y: (bounds.height - nameSize.height) / 2), withAttributes: nameAttributes)
        let countAttributes: [NSAttributedString.Key: Any] = [.font: Theme.mono(12), .foregroundColor: Panel.label]
        let countSize = (count as NSString).size(withAttributes: countAttributes)
        (count as NSString).draw(
            at: NSPoint(x: bounds.width - countSize.width, y: (bounds.height - countSize.height) / 2),
            withAttributes: countAttributes)
    }
}

/// A filled circle that marks a client's state.
@MainActor
final class Dot: NSView {
    init(color: NSColor) {
        super.init(frame: .zero)
        translatesAutoresizingMaskIntoConstraints = false
        wantsLayer = true
        layer?.backgroundColor = color.cgColor
        layer?.cornerRadius = 4
        widthAnchor.constraint(equalToConstant: 8).isActive = true
        heightAnchor.constraint(equalToConstant: 8).isActive = true
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }
}

/// An icon that does not take clicks, such as the sidebar's logo.
@MainActor
final class IconView: NSView {
    var color: NSColor {
        didSet { needsDisplay = true }
    }

    private let icon: Icon

    init(icon: Icon, color: NSColor) {
        self.icon = icon
        self.color = color
        super.init(frame: .zero)
        translatesAutoresizingMaskIntoConstraints = false
        widthAnchor.constraint(equalToConstant: icon.size).isActive = true
        heightAnchor.constraint(equalToConstant: icon.size).isActive = true
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    override var isFlipped: Bool { true }

    override func draw(_ dirtyRect: NSRect) {
        guard let context = NSGraphicsContext.current?.cgContext else {
            return
        }
        icon.stroke(in: bounds, color: color, context: context)
    }
}
