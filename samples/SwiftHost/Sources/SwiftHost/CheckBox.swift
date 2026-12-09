// SPDX-License-Identifier: Apache-2.0
import AppKit

/// A checkbox that reports each click by the user. Setting `state` in code reports nothing.
final class CheckBox: NSButton {
    var onToggle: () -> Void = {}

    init(title: String) {
        super.init(frame: .zero)
        setButtonType(.switch)
        attributedTitle = NSAttributedString(
            string: title,
            attributes: [.font: NSFont.systemFont(ofSize: 12), .foregroundColor: Theme.text2])
        target = self
        action = #selector(toggled)
        translatesAutoresizingMaskIntoConstraints = false
    }

    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    var isChecked: Bool {
        get { state == .on }
        set { state = newValue ? .on : .off }
    }

    @objc private func toggled() {
        onToggle()
    }
}
