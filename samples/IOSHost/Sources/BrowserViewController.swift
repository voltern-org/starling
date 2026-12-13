// SPDX-License-Identifier: Apache-2.0
import UIKit

@MainActor
final class BrowserViewController: UIViewController, UITextFieldDelegate {
    private let page: PageView
    private let address = UITextField()
    private let back = BrowserViewController.button("chevron.backward", label: "Back")
    private let forward = BrowserViewController.button("chevron.forward", label: "Forward")
    private let reload = BrowserViewController.button("arrow.clockwise", label: "Reload")
    private let keyboard = BrowserViewController.button("keyboard", label: "Keyboard")
    private let progress = UIActivityIndicatorView(style: .medium)
    private let error = UILabel()
    private let errorRow = UIStackView()

    private var state = PageState.noPage
    private var loading = false
    private var networkActive = false

    init(session: EngineSession) {
        page = PageView(session: session)
        super.init(nibName: nil, bundle: nil)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = .secondarySystemBackground

        address.borderStyle = .roundedRect
        address.keyboardType = .URL
        address.returnKeyType = .go
        address.autocorrectionType = .no
        address.autocapitalizationType = .none
        address.spellCheckingType = .no
        address.clearButtonMode = .whileEditing
        address.placeholder = "Address"
        address.accessibilityLabel = "Address"
        address.delegate = self
        address.rightView = progress
        address.rightViewMode = .unlessEditing
        address.setContentHuggingPriority(.defaultLow, for: .horizontal)

        back.addAction(UIAction { [weak self] _ in self?.page.goBack() }, for: .primaryActionTriggered)
        forward.addAction(UIAction { [weak self] _ in self?.page.goForward() }, for: .primaryActionTriggered)
        reload.addAction(UIAction { [weak self] _ in self?.reloadOrStop() }, for: .primaryActionTriggered)
        keyboard.addAction(UIAction { [weak self] _ in self?.toggleKeyboard() }, for: .primaryActionTriggered)

        let toolbar = UIStackView(arrangedSubviews: [back, forward, address, reload, keyboard])
        toolbar.spacing = 4
        toolbar.alignment = .center
        // Layout margins include the safe area, so the controls clear a sensor housing in landscape.
        toolbar.isLayoutMarginsRelativeArrangement = true
        toolbar.directionalLayoutMargins = NSDirectionalEdgeInsets(top: 0, leading: 8, bottom: 0, trailing: 8)

        error.font = .preferredFont(forTextStyle: .footnote)
        error.textColor = .systemRed
        error.numberOfLines = 0
        errorRow.addArrangedSubview(error)
        errorRow.isLayoutMarginsRelativeArrangement = true
        errorRow.directionalLayoutMargins = NSDirectionalEdgeInsets(top: 0, leading: 12, bottom: 0, trailing: 12)
        errorRow.isHidden = true

        let column = UIStackView(arrangedSubviews: [page, errorRow, toolbar])
        column.axis = .vertical
        column.spacing = 6
        column.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(column)

        NSLayoutConstraint.activate([
            column.topAnchor.constraint(equalTo: view.safeAreaLayoutGuide.topAnchor),
            column.leadingAnchor.constraint(equalTo: view.leadingAnchor),
            column.trailingAnchor.constraint(equalTo: view.trailingAnchor),
            // The toolbar stays above the keyboard, so the viewport is the part of the page the user sees.
            column.bottomAnchor.constraint(equalTo: view.keyboardLayoutGuide.topAnchor, constant: -6),
        ])

        page.onLoadStatus = { [weak self] in self?.show($0) }
        page.onState = { [weak self] in
            self?.state = $0
            self?.showState()
        }
        page.onNetworkActivity = { [weak self] in
            self?.networkActive = $0
            self?.showLoadControls()
        }
        page.onKeyboard = { [weak self] in self?.keyboard.isSelected = $0 }
        showState()
    }

    func open(_ text: String) {
        let url = BrowserViewController.toURL(text)
        address.resignFirstResponder()
        address.text = url
        page.load(url)
    }

    func editAddress() {
        address.becomeFirstResponder()
    }

    func textFieldShouldReturn(_ textField: UITextField) -> Bool {
        let text = (textField.text ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if !text.isEmpty {
            open(text)
        }
        return false
    }

    func textFieldDidBeginEditing(_ textField: UITextField) {
        textField.selectAll(nil)
    }

    func textFieldDidEndEditing(_ textField: UITextField) {
        // An address the user left without opening gives way to the page's own.
        if !loading, !state.url.isEmpty {
            textField.text = state.url
        }
    }

    private func reloadOrStop() {
        if pageLoading {
            page.stop()
        } else {
            page.reload()
        }
    }

    private func toggleKeyboard() {
        if page.isFirstResponder {
            page.resignFirstResponder()
        } else {
            page.becomeFirstResponder()
        }
    }

    private func show(_ status: LoadStatus) {
        switch status {
        case .idle:
            loading = false
            errorRow.isHidden = true
            // A stopped first load has no page to go back to, so the typed address stays.
            if !state.url.isEmpty, !address.isEditing {
                address.text = state.url
            }
        case .loading:
            loading = true
            errorRow.isHidden = true
        case .failed(let message):
            loading = false
            error.text = message
            errorRow.isHidden = false
        }
        showLoadControls()
    }

    /// True while a load call runs or the shown page has not fired load.
    private var pageLoading: Bool { loading || state.loading }

    private func showLoadControls() {
        if pageLoading || networkActive {
            progress.startAnimating()
        } else {
            progress.stopAnimating()
        }
        reload.setImage(UIImage(systemName: pageLoading ? "xmark" : "arrow.clockwise"), for: .normal)
        reload.accessibilityLabel = pageLoading ? "Stop" : "Reload"
        reload.isEnabled = pageLoading || !state.url.isEmpty
    }

    private func showState() {
        back.isEnabled = state.canGoBack
        forward.isEnabled = state.canGoForward
        showLoadControls()
        // During a load the field keeps the address the user asked for.
        if !loading, !address.isEditing {
            address.text = state.url
        }
    }

    private static func button(_ symbol: String, label: String) -> UIButton {
        let button = UIButton(type: .system)
        button.setImage(UIImage(systemName: symbol), for: .normal)
        button.accessibilityLabel = label
        button.widthAnchor.constraint(equalToConstant: 36).isActive = true
        button.heightAnchor.constraint(equalToConstant: 36).isActive = true
        return button
    }

    // Text without a scheme is taken as an https address.
    private static func toURL(_ text: String) -> String {
        let lower = text.lowercased()
        if lower.hasPrefix("http://") || lower.hasPrefix("https://") {
            return text
        }
        return "https://" + text
    }
}
