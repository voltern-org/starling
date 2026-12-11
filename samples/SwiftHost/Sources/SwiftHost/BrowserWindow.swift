// SPDX-License-Identifier: Apache-2.0
import AppKit

/// What the sidebar left of the page shows.
enum Plugin {
    /// A web page in its own engine session.
    case page(EngineSession, url: String)
    /// A WebAssembly module that returns draw operations or widgets.
    case module(PluginSession)
}

/// The browser window: a toolbar, an error row that shows only after a failed load, and the page.
@MainActor
final class BrowserWindow {
    static let toolbarHeight: CGFloat = 58
    static let pluginWidth: CGFloat = 300

    let window: NSWindow
    private let back = IconButton(icon: .back, label: "Back", side: IconButton.toolbarSide)
    private let forward = IconButton(icon: .forward, label: "Forward", side: IconButton.toolbarSide)
    private let reload = IconButton(icon: .reload, label: "Reload", side: IconButton.toolbarSide)
    private let mcpButton = IconButton(icon: .mcp(size: 20), label: "MCP server", side: IconButton.toolbarSide)
    private let mcpPanel: MCPPanel
    private let address = AddressBar()
    private let error = NSTextField(labelWithString: "")
    private let errorRow = NSView()
    private let page: PageView
    private let loadingBar = LoadingBar()
    private let sidebar: NSView?
    private let session: EngineSession
    private var loadError: String?
    private var mcpError: String?
    private var state = PageState.noPage
    private var loading = false
    private var activity = StepActivity.none
    private var pageBelowToolbar = NSLayoutConstraint()
    private var pageBelowError = NSLayoutConstraint()
    private var pageToEdge: [NSLayoutConstraint] = []
    private var pageToPanel: [NSLayoutConstraint] = []

    /// `mcpURL` is where the Model Context Protocol server listens once the user, or `startsMCP`, turns it on.
    /// A client sends `mcpToken` unless the user allows anonymous clients.
    init(session: EngineSession, plugin: Plugin?, pageSize: NSSize, mcpURL: String, mcpToken: MCPToken, startsMCP: Bool) {
        self.session = session
        mcpPanel = MCPPanel(session: session, url: mcpURL, token: mcpToken)
        page = PageView(frame: NSRect(origin: .zero, size: pageSize), session: session)
        let sidebarFrame = NSRect(x: 0, y: 0, width: BrowserWindow.pluginWidth, height: pageSize.height)
        var pluginPage: PageView?
        var pluginView: PluginView?
        switch plugin {
        case .page(let pluginSession, _):
            pluginPage = PageView(frame: sidebarFrame, session: pluginSession)
            sidebar = pluginPage
        case .module(let pluginSession):
            pluginView = PluginView(frame: sidebarFrame, session: pluginSession)
            sidebar = pluginView
        case nil:
            sidebar = nil
        }
        let sidebarWidth = sidebar == nil ? 0 : BrowserWindow.pluginWidth + 1
        window = NSWindow(
            contentRect: NSRect(
                x: 0, y: 0, width: pageSize.width + sidebarWidth, height: pageSize.height + BrowserWindow.toolbarHeight),
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false)
        window.title = "Starling"
        window.appearance = NSAppearance(named: .darkAqua)
        window.titlebarAppearsTransparent = true
        window.backgroundColor = Theme.bg
        window.contentMinSize = NSSize(width: 360, height: 240)

        for button in [back, forward, reload] {
            button.isEnabled = false
        }

        let content = NSView()
        let toolbar = makeToolbar()
        makeErrorRow()
        var pageLeading = content.leadingAnchor
        if let sidebar {
            let divider = NSView()
            divider.wantsLayer = true
            divider.layer?.backgroundColor = NSColor.separatorColor.cgColor
            for view in [sidebar, divider] {
                view.translatesAutoresizingMaskIntoConstraints = false
                content.addSubview(view)
                NSLayoutConstraint.activate([
                    view.topAnchor.constraint(equalTo: content.topAnchor, constant: BrowserWindow.toolbarHeight),
                    view.bottomAnchor.constraint(equalTo: content.bottomAnchor),
                ])
            }
            NSLayoutConstraint.activate([
                sidebar.leadingAnchor.constraint(equalTo: content.leadingAnchor),
                sidebar.widthAnchor.constraint(equalToConstant: BrowserWindow.pluginWidth),
                divider.leadingAnchor.constraint(equalTo: sidebar.trailingAnchor),
                divider.widthAnchor.constraint(equalToConstant: 1),
            ])
            pageLeading = divider.trailingAnchor
        }
        for view in [toolbar, errorRow, page] {
            view.translatesAutoresizingMaskIntoConstraints = false
            content.addSubview(view)
            view.leadingAnchor.constraint(equalTo: view === toolbar ? content.leadingAnchor : pageLeading).isActive = true
        }
        toolbar.trailingAnchor.constraint(equalTo: content.trailingAnchor).isActive = true
        mcpPanel.isHidden = true
        content.addSubview(mcpPanel)
        NSLayoutConstraint.activate([
            mcpPanel.topAnchor.constraint(equalTo: toolbar.bottomAnchor),
            mcpPanel.bottomAnchor.constraint(equalTo: content.bottomAnchor),
            mcpPanel.trailingAnchor.constraint(equalTo: content.trailingAnchor),
        ])
        pageToEdge = [errorRow, page].map { $0.trailingAnchor.constraint(equalTo: content.trailingAnchor) }
        pageToPanel = [errorRow, page].map { $0.trailingAnchor.constraint(equalTo: mcpPanel.leadingAnchor) }
        NSLayoutConstraint.activate(pageToEdge)
        // Over the page's top edge, so showing it never moves the page.
        loadingBar.translatesAutoresizingMaskIntoConstraints = false
        content.addSubview(loadingBar)
        NSLayoutConstraint.activate([
            loadingBar.leadingAnchor.constraint(equalTo: page.leadingAnchor),
            loadingBar.trailingAnchor.constraint(equalTo: page.trailingAnchor),
            loadingBar.topAnchor.constraint(equalTo: page.topAnchor),
            loadingBar.heightAnchor.constraint(equalToConstant: LoadingBar.height),
        ])
        pageBelowToolbar = page.topAnchor.constraint(equalTo: toolbar.bottomAnchor)
        pageBelowError = page.topAnchor.constraint(equalTo: errorRow.bottomAnchor)
        NSLayoutConstraint.activate([
            toolbar.topAnchor.constraint(equalTo: content.topAnchor),
            errorRow.topAnchor.constraint(equalTo: toolbar.bottomAnchor),
            page.bottomAnchor.constraint(equalTo: content.bottomAnchor),
        ])
        showError()
        window.contentView = content

        address.onSubmit = { [unowned self] text in
            open(BrowserWindow.toURL(text))
        }
        address.onCancel = { [unowned self] in
            window.makeFirstResponder(page)
        }
        page.onLoadStatus = { [unowned self] status in
            show(status)
        }
        page.onActivity = { [unowned self] newActivity in
            activity = newActivity
            showLoadControls()
        }
        page.onState = { [unowned self] newState in
            state = newState
            showState()
        }
        pluginPage?.onState = { [unowned self] pluginState in
            if let url = BrowserWindow.openRequest(in: pluginState.url) {
                open(url)
            }
        }
        pluginView?.onOpenRequest = { [unowned self] request in
            if let url = BrowserWindow.webAddress(request) {
                open(url)
            }
        }
        back.onClick = { [unowned self] in page.goBack() }
        forward.onClick = { [unowned self] in page.goForward() }
        reload.onClick = { [unowned self] in
            if pageLoading {
                page.stop()
            } else {
                page.reload()
            }
        }
        mcpButton.toolTip = "MCP server"
        mcpButton.setAccessibilityExpanded(false)
        mcpButton.onClick = { [unowned self] in showMCPPanel(mcpPanel.isHidden) }
        mcpPanel.onClose = { [unowned self] in showMCPPanel(false) }
        mcpPanel.onRunning = { [unowned self] running in
            mcpButton.tint = running ? Theme.accent : nil
        }
        mcpPanel.onError = { [unowned self] message in
            mcpError = message
            showError()
        }
        if case .page(_, let url) = plugin {
            pluginPage?.load(url)
        }
        if startsMCP {
            mcpPanel.setServer(true)
        }
    }

    // The panel takes its width from the page.
    private func showMCPPanel(_ show: Bool) {
        mcpPanel.isHidden = !show
        mcpButton.isSelected = show
        mcpButton.setAccessibilityExpanded(show)
        NSLayoutConstraint.deactivate(show ? pageToEdge : pageToPanel)
        NSLayoutConstraint.activate(show ? pageToPanel : pageToEdge)
    }

    func open(_ url: String) {
        window.makeFirstResponder(page)
        address.setURL(url)
        page.load(url)
    }

    func editAddress() {
        address.beginEdit()
    }

    private func show(_ status: LoadStatus) {
        switch status {
        case .idle:
            loading = false
            loadError = nil
            // A stopped first load has no page to go back to, so the typed address stays.
            if !state.url.isEmpty {
                address.setURL(state.url)
            }
        case .loading:
            loading = true
            loadError = nil
        case .failed(let message):
            loading = false
            loadError = message
        }
        showError()
        showLoadControls()
    }

    /// True while a load call runs or the shown page has not fired load.
    private var pageLoading: Bool { loading || state.loading }

    private func showLoadControls() {
        let network = pageLoading || activity == .network
        loadingBar.setActive(network)
        // One indicator at a time: the bar already says the page is not ready.
        address.setWorking(activity == .work && !network)
        reload.icon = pageLoading ? .stop : .reload
        reload.setAccessibilityLabel(pageLoading ? "Stop" : "Reload")
        reload.isEnabled = pageLoading || !state.url.isEmpty
    }

    private func showState() {
        back.isEnabled = state.canGoBack
        forward.isEnabled = state.canGoForward
        showLoadControls()
        // During a load the bar keeps the address the user asked for.
        if !loading {
            address.setURL(state.url)
        }
        let title = state.title.trimmingCharacters(in: .whitespacesAndNewlines)
        window.title = title.isEmpty ? state.url : title
    }

    private func showError() {
        let message = mcpError ?? loadError
        error.stringValue = message ?? ""
        errorRow.isHidden = message == nil
        pageBelowError.isActive = false
        pageBelowToolbar.isActive = false
        (message == nil ? pageBelowToolbar : pageBelowError).isActive = true
    }

    private func makeToolbar() -> NSView {
        let toolbar = NSView()
        var leading = toolbar.leadingAnchor
        var gap: CGFloat = 16
        for view in [back, forward, reload, address] {
            toolbar.addSubview(view)
            NSLayoutConstraint.activate([
                view.leadingAnchor.constraint(equalTo: leading, constant: view === address ? 14 : gap),
                view.centerYAnchor.constraint(equalTo: toolbar.centerYAnchor),
            ])
            leading = view.trailingAnchor
            gap = 2
        }
        toolbar.addSubview(mcpButton)
        NSLayoutConstraint.activate([
            mcpButton.centerYAnchor.constraint(equalTo: toolbar.centerYAnchor),
            mcpButton.leadingAnchor.constraint(equalTo: address.trailingAnchor, constant: 14),
            mcpButton.trailingAnchor.constraint(equalTo: toolbar.trailingAnchor, constant: -16),
            toolbar.heightAnchor.constraint(equalToConstant: BrowserWindow.toolbarHeight),
        ])
        return toolbar
    }

    private func makeErrorRow() {
        error.font = Theme.mono(12)
        error.textColor = Theme.err
        error.lineBreakMode = .byTruncatingTail
        error.translatesAutoresizingMaskIntoConstraints = false
        error.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        errorRow.addSubview(error)
        NSLayoutConstraint.activate([
            error.leadingAnchor.constraint(equalTo: errorRow.leadingAnchor, constant: 16),
            error.trailingAnchor.constraint(equalTo: errorRow.trailingAnchor, constant: -16),
            error.topAnchor.constraint(equalTo: errorRow.topAnchor, constant: 8),
            error.bottomAnchor.constraint(equalTo: errorRow.bottomAnchor, constant: -8),
        ])
    }

    /// The address a plugin asks the host to open. The plugin sets its fragment to
    /// `open=<count>:<percent-encoded address>`, and the count makes each request a new plugin URL.
    private static func openRequest(in pluginURL: String) -> String? {
        guard let fragment = URL(string: pluginURL)?.fragment(percentEncoded: true),
              fragment.hasPrefix("open="),
              let colon = fragment.firstIndex(of: ":")
        else {
            return nil
        }
        guard let target = fragment[fragment.index(after: colon)...].removingPercentEncoding else {
            return nil
        }
        return webAddress(target)
    }

    /// The address when a plugin may send the main page to it: a web address only, never a local file.
    private static func webAddress(_ request: String) -> String? {
        guard let parsed = URL(string: request),
              let scheme = parsed.scheme?.lowercased(),
              scheme == "http" || scheme == "https",
              parsed.host() != nil
        else {
            return nil
        }
        return request
    }

    // Text without a scheme is taken as an https address. Absolute file paths become file URLs.
    private static func toURL(_ text: String) -> String {
        let lower = text.lowercased()
        if lower.hasPrefix("http://") || lower.hasPrefix("https://") || lower.hasPrefix("file://") {
            return text
        }
        if text.hasPrefix("/") {
            return URL(fileURLWithPath: text).absoluteString
        }
        return "https://" + text
    }
}
