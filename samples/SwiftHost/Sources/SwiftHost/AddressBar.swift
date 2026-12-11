// SPDX-License-Identifier: Apache-2.0
import AppKit

/// The URL well. At rest it shows the address in segments: faint scheme, full host, muted path.
/// A click swaps in an editor.
@MainActor
final class AddressBar: NSView, NSTextFieldDelegate {
    private static let halo: CGFloat = 3
    private static let wellHeight: CGFloat = 38
    private static let securitySlot: CGFloat = 38

    /// Called with the trimmed editor text when the user presses Return.
    var onSubmit: (String) -> Void = { _ in }
    /// Called when the user leaves the editor with Escape.
    var onCancel: () -> Void = {}

    private let display = NSTextField(labelWithString: "")
    private let editor = EditorField()
    private let spinner = NSProgressIndicator()
    private var url = ""
    private var hovered = false
    private var editing = false

    init() {
        super.init(frame: .zero)
        translatesAutoresizingMaskIntoConstraints = false
        heightAnchor.constraint(equalToConstant: AddressBar.wellHeight + 2 * AddressBar.halo).isActive = true

        display.font = Theme.mono(13)
        display.lineBreakMode = .byTruncatingTail
        display.maximumNumberOfLines = 1

        editor.font = Theme.mono(13)
        editor.textColor = Theme.text
        editor.isBordered = false
        editor.drawsBackground = false
        editor.focusRingType = .none
        editor.cell?.isScrollable = true
        editor.cell?.usesSingleLineMode = true
        editor.delegate = self
        editor.onFocus = { [unowned self] in
            editing = true
            showText()
            needsDisplay = true
        }
        editor.setAccessibilityLabel("Address")

        spinner.style = .spinning
        spinner.controlSize = .small
        spinner.isIndeterminate = true
        spinner.isDisplayedWhenStopped = false
        spinner.translatesAutoresizingMaskIntoConstraints = false
        spinner.setAccessibilityLabel("Working")
        addSubview(spinner)
        NSLayoutConstraint.activate([
            spinner.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -(AddressBar.halo + 10)),
            spinner.centerYAnchor.constraint(equalTo: centerYAnchor),
        ])

        let textLeading = AddressBar.halo + AddressBar.securitySlot + 4
        for field in [display, editor] {
            field.translatesAutoresizingMaskIntoConstraints = false
            // A long address must truncate, not widen the window.
            field.setContentCompressionResistancePriority(.init(1), for: .horizontal)
            field.setContentHuggingPriority(.init(1), for: .horizontal)
            addSubview(field)
            NSLayoutConstraint.activate([
                field.leadingAnchor.constraint(equalTo: leadingAnchor, constant: textLeading),
                field.trailingAnchor.constraint(equalTo: spinner.leadingAnchor, constant: -6),
                field.centerYAnchor.constraint(equalTo: centerYAnchor),
            ])
        }
        addTrackingArea(NSTrackingArea(
            rect: .zero, options: [.mouseEnteredAndExited, .activeInKeyWindow, .inVisibleRect], owner: self))
        showText()
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    override var isFlipped: Bool { true }

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    func beginEdit() {
        // A hidden field cannot take focus.
        editor.isHidden = false
        window?.makeFirstResponder(editor)
        editor.currentEditor()?.selectAll(nil)
    }

    /// Shows the committed address. Leaves the editor alone while the user is typing.
    func setURL(_ newValue: String) {
        guard newValue != url else {
            return
        }
        url = newValue
        display.attributedStringValue = AddressBar.segments(newValue)
        if !editing {
            editor.stringValue = newValue
            showText()
        }
        needsDisplay = true
    }

    /// Spins while the page works on input, script or paint with no load in progress.
    func setWorking(_ working: Bool) {
        if working {
            spinner.startAnimation(nil)
        } else {
            spinner.stopAnimation(nil)
        }
    }

    private func showText() {
        editor.isHidden = !editing && !url.isEmpty
        display.isHidden = !editor.isHidden
    }

    private static func segments(_ url: String) -> NSAttributedString {
        // A label ignores its own line break mode for attributed text.
        let paragraph = NSMutableParagraphStyle()
        paragraph.lineBreakMode = .byTruncatingTail
        func run(_ text: String, _ color: NSColor) -> NSAttributedString {
            NSAttributedString(
                string: text,
                attributes: [.foregroundColor: color, .font: Theme.mono(13), .paragraphStyle: paragraph])
        }
        guard let schemeEnd = url.range(of: "://")?.upperBound, !url.lowercased().hasPrefix("file:") else {
            return run(url, Theme.text)
        }
        let authorityEnd = url[schemeEnd...].firstIndex { "/?#".contains($0) } ?? url.endIndex
        let path = String(url[authorityEnd...])
        let text = NSMutableAttributedString()
        text.append(run(String(url[..<schemeEnd]), Theme.faint))
        text.append(run(String(url[schemeEnd..<authorityEnd]), Theme.text))
        text.append(run(path == "/" ? "" : path, Theme.muted))
        return text
    }

    override func draw(_ dirtyRect: NSRect) {
        guard let context = NSGraphicsContext.current?.cgContext else {
            return
        }
        if editing {
            Theme.accentBg.setFill()
            NSBezierPath(roundedRect: bounds, xRadius: 13, yRadius: 13).fill()
        }
        let well = bounds.insetBy(dx: AddressBar.halo, dy: AddressBar.halo)
        Theme.surface.setFill()
        NSBezierPath(roundedRect: well, xRadius: 10, yRadius: 10).fill()
        (editing ? Theme.accent : hovered ? Theme.strong : Theme.hair).setStroke()
        NSBezierPath(roundedRect: well.insetBy(dx: 0.5, dy: 0.5), xRadius: 9.5, yRadius: 9.5).stroke()

        if !url.isEmpty {
            let secure = url.lowercased().hasPrefix("https://")
            let slot = CGRect(x: well.minX, y: well.minY, width: AddressBar.securitySlot, height: well.height)
            (secure ? Icon.lock : Icon.shield).stroke(
                in: slot, color: secure ? Theme.accent : Theme.muted, context: context)
        }
    }

    // At rest the whole well is one click target, so a click never lands in the hidden editor.
    override func hitTest(_ point: NSPoint) -> NSView? {
        let hit = super.hitTest(point)
        return hit != nil && !editing ? self : hit
    }

    override func mouseDown(with event: NSEvent) {
        beginEdit()
    }

    override func mouseEntered(with event: NSEvent) {
        hovered = true
        needsDisplay = true
    }

    override func mouseExited(with event: NSEvent) {
        hovered = false
        needsDisplay = true
    }

    func controlTextDidEndEditing(_ notification: Notification) {
        editing = false
        editor.stringValue = url
        showText()
        needsDisplay = true
    }

    func control(_ control: NSControl, textView: NSTextView, doCommandBy selector: Selector) -> Bool {
        if selector == #selector(NSResponder.insertNewline(_:)) {
            let text = textView.string.trimmingCharacters(in: .whitespacesAndNewlines)
            if !text.isEmpty {
                onSubmit(text)
            }
            return true
        }
        if selector == #selector(NSResponder.cancelOperation(_:)) {
            onCancel()
            return true
        }
        return false
    }
}

/// Reports focus however it arrives: a click, the Tab key, or the window's first key view.
private final class EditorField: NSTextField {
    var onFocus: () -> Void = {}

    override func becomeFirstResponder() -> Bool {
        let focused = super.becomeFirstResponder()
        if focused {
            onFocus()
        }
        return focused
    }
}
