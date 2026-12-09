// SPDX-License-Identifier: Apache-2.0
import AppKit

/// The token the server serves and where it came from.
struct MCPToken {
    enum Source {
        case environment
        case generated
        case rolled(Date)
    }

    let value: String
    let source: Source

    /// 32 random bytes as unpadded base64url text, which is an RFC 6750 b64token.
    static func generate(source: Source) -> MCPToken {
        var generator = SystemRandomNumberGenerator()
        let bytes = (0..<32).map { _ in UInt8.random(in: .min ... .max, using: &generator) }
        let value = Data(bytes).base64EncodedString()
            .replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_")
            .replacingOccurrences(of: "=", with: "")
        return MCPToken(value: value, source: source)
    }
}

/// The Model Context Protocol sidebar: the server switch, endpoint, access, clients, activity and tools.
@MainActor
final class MCPPanel: NSView {
    static let width: CGFloat = 340

    /// Called with true once the server runs and false once it stops.
    var onRunning: (Bool) -> Void = { _ in }
    /// A failed start or stop, or nil after one succeeds.
    var onError: (String?) -> Void = { _ in }
    var onClose: () -> Void = {}

    private enum Copied {
        case endpoint
        case token
        case config
    }

    private let session: EngineSession
    private let url: String
    private let tools = MCPToolGroup.all()
    private var token: MCPToken
    private var anonymous = false
    private(set) var running = false
    private var changing = false
    private var confirmingRoll = false
    private var status: MCPStatus?
    private var copied: Copied?
    private var copyReset: Task<Void, Never>?
    private var poll: Timer?

    private let logo = IconView(icon: .mcp(size: 20), color: Theme.text2)
    private let toggle = ToggleSwitch(label: "MCP server")
    private let close = IconButton(icon: .close, label: "Close", side: 32)
    private let endpoint = Panel.text("", Theme.mono(12), Panel.label)
    private let copyEndpoint = IconButton(icon: .copy, label: "Copy endpoint", side: 32)
    private let protocolVersion = Panel.text("", Theme.mono(12), Theme.text)
    private let tokenTab = TextButton(title: "Token", icon: nil, look: MCPPanel.segment(selected: false, danger: false), height: 28)
    private let anonymousTab = TextButton(
        title: "Anonymous", icon: nil, look: MCPPanel.segment(selected: false, danger: true), height: 28)
    private let accessCard = Column([], spacing: 0, insets: NSEdgeInsetsZero)
    private let maskedToken = NSTextField(labelWithString: "")
    private let copyToken = IconButton(icon: .copy, label: "Copy token", side: 32)
    private let roll = IconButton(icon: .reload, label: "Roll token", side: 32)
    private let source = Panel.text("", Theme.sans(12), Theme.text)
    private let refused = Panel.text("", Theme.mono(12), Theme.text)
    private let oldToken = NSTextField(labelWithString: "")
    private let affected = Panel.text("", Theme.mono(12), Theme.text)
    private let rollDetails = Column([], spacing: 0, insets: NSEdgeInsetsZero)
    private var rollDetailsContent: NSView?
    private lazy var tokenCard = makeTokenCard()
    private lazy var anonymousCard = Card.around(
        Panel.rows([("Clients", Panel.text("Any process on this Mac", Theme.sans(12), Theme.text))]),
        fill: Panel.dangerFill, border: Panel.dangerEdge, radius: 10, padding: NSEdgeInsets(top: 12, left: 12, bottom: 12, right: 12))
    private let clientCount = Panel.text("0", Theme.sans(12), Panel.label)
    private let clientRows = Column([], spacing: 10, insets: NSEdgeInsetsZero)
    private let activityRows = Column([], spacing: 10, insets: NSEdgeInsetsZero)
    private let toolRows = Column([], spacing: 0, insets: NSEdgeInsetsZero)
    private let copyConfig = TextButton(
        title: "Copy client config", icon: .copy,
        look: TextButton.Look(
            fill: Theme.surface, hoverFill: Theme.surface.blended(withFraction: 0.08, of: .white) ?? Theme.surface,
            border: Panel.outline, text: Theme.text, font: Theme.sans(13, weight: .medium)),
        height: 34)

    init(session: EngineSession, url: String, token: MCPToken) {
        self.session = session
        self.url = url
        self.token = token
        super.init(frame: NSRect(x: 0, y: 0, width: MCPPanel.width, height: 600))
        translatesAutoresizingMaskIntoConstraints = false
        setAccessibilityElement(true)
        setAccessibilityRole(.group)
        setAccessibilityLabel("MCP server")
        build()
        wire()
        render()
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    override var isFlipped: Bool { true }

    override func draw(_ dirtyRect: NSRect) {
        Panel.bg.setFill()
        bounds.fill()
        Panel.edge.setFill()
        NSRect(x: 0, y: 0, width: 1, height: bounds.height).fill()
    }

    override func viewDidUnhide() {
        super.viewDidUnhide()
        refresh()
        updatePolling()
    }

    override func viewDidHide() {
        super.viewDidHide()
        updatePolling()
    }

    /// Starts or stops the server. The controls stay off until the session's turn comes and the change ends.
    func setServer(_ on: Bool) {
        guard !changing, on != running else {
            return
        }
        changing = true
        toggle.isEnabled = false
        Task {
            do throws(EngineError) {
                if on {
                    try await session.startMCP(at: url, access: access)
                    running = true
                    // The user can change the access while the server starts.
                    try session.setMCPAccess(access)
                } else {
                    try await session.stopMCP()
                    running = false
                }
                onError(nil)
            } catch {
                onError("MCP server: \(error.description)")
            }
            changing = false
            toggle.isEnabled = true
            onRunning(running)
            refresh()
            updatePolling()
        }
    }

    // MARK: Building

    private func build() {
        let title = Panel.text("MCP server", Theme.sans(14, weight: .semibold), Theme.text)
        title.setContentHuggingPriority(.init(1), for: .horizontal)
        let header = Panel.row([logo, title, toggle, close], spacing: 10)
        header.setCustomSpacing(8, after: toggle)

        endpoint.setContentHuggingPriority(.init(1), for: .horizontal)
        let endpointRow = Panel.row([endpoint, copyEndpoint], spacing: 6)
        let endpointCard = Card.around(
            endpointRow, fill: Theme.surface, border: nil, radius: 8, padding: NSEdgeInsets(top: 3, left: 10, bottom: 3, right: 3))
        let facts = Panel.rows([
            ("Protocol", protocolVersion),
            ("Transport", Panel.text("Streamable HTTP", Theme.sans(12), Theme.text)),
            ("Server", Panel.text("starling", Theme.mono(12), Theme.text)),
        ])

        let tabs = Panel.row([tokenTab, anonymousTab], spacing: 2)
        tabs.distribution = .fillEqually
        let tabBar = Card.around(tabs, fill: Theme.surface, border: nil, radius: 8, padding: NSEdgeInsets(top: 2, left: 2, bottom: 2, right: 2))
        tokenTab.setAccessibilityRole(.radioButton)
        anonymousTab.setAccessibilityRole(.radioButton)

        let loadsLabel = Panel.text("Loads", Theme.sans(12), Panel.label)
        loadsLabel.widthAnchor.constraint(equalToConstant: 56).isActive = true
        let schemes = FlowView(
            ["http", "https", "data", "about:blank"].map { chip($0, color: Panel.chip, fill: Theme.accentBg) }, spacing: 6)
        schemes.setContentHuggingPriority(.init(1), for: .horizontal)
        schemes.setContentCompressionResistancePriority(.init(1), for: .horizontal)
        let loads = Panel.row([loadsLabel, schemes], spacing: 6)
        loads.alignment = .top

        let toolCount = tools.reduce(0) { $0 + $1.names.count }

        let sections: [NSView] = [
            Column([header], spacing: 0, insets: NSEdgeInsets(top: 14, left: 20, bottom: 10, right: 12)),
            Column([endpointCard, facts], spacing: 10, insets: NSEdgeInsets(top: 4, left: 20, bottom: 16, right: 20)),
            RuledColumn([heading("Access"), tabBar, accessCard], spacing: 10, insets: MCPPanel.sectionInsets),
            RuledColumn([heading("Navigation"), loads], spacing: 8, insets: MCPPanel.sectionInsets),
            RuledColumn([headingRow("Clients", clientCount), clientRows], spacing: 10, insets: MCPPanel.sectionInsets),
            RuledColumn([heading("Activity"), activityRows], spacing: 10, insets: MCPPanel.sectionInsets),
            RuledColumn(
                [headingRow("Tools", Panel.text("\(toolCount)", Theme.sans(12), Panel.label)), toolRows],
                spacing: 4, insets: MCPPanel.sectionInsets),
            RuledColumn([copyConfig], spacing: 0, insets: NSEdgeInsets(top: 12, left: 20, bottom: 20, right: 20)),
        ]
        let content = Column(sections, spacing: 0, insets: NSEdgeInsets(top: 0, left: 1, bottom: 0, right: 0))

        let document = FlippedView()
        document.translatesAutoresizingMaskIntoConstraints = false
        document.addSubview(content)
        let scroll = NSScrollView()
        scroll.translatesAutoresizingMaskIntoConstraints = false
        scroll.drawsBackground = false
        scroll.hasVerticalScroller = true
        scroll.autohidesScrollers = true
        scroll.scrollerStyle = .overlay
        scroll.documentView = document
        addSubview(scroll)
        NSLayoutConstraint.activate([
            scroll.topAnchor.constraint(equalTo: topAnchor),
            scroll.bottomAnchor.constraint(equalTo: bottomAnchor),
            scroll.leadingAnchor.constraint(equalTo: leadingAnchor),
            scroll.trailingAnchor.constraint(equalTo: trailingAnchor),
            widthAnchor.constraint(equalToConstant: MCPPanel.width),
            document.topAnchor.constraint(equalTo: scroll.contentView.topAnchor),
            document.leadingAnchor.constraint(equalTo: scroll.contentView.leadingAnchor),
            document.widthAnchor.constraint(equalTo: scroll.contentView.widthAnchor),
            content.topAnchor.constraint(equalTo: document.topAnchor),
            content.bottomAnchor.constraint(equalTo: document.bottomAnchor),
            content.leadingAnchor.constraint(equalTo: document.leadingAnchor),
            content.trailingAnchor.constraint(equalTo: document.trailingAnchor),
        ])

        toolRows.replace(with: tools.map(makeToolGroup))
    }

    private func makeTokenCard() -> NSView {
        maskedToken.translatesAutoresizingMaskIntoConstraints = false
        maskedToken.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        maskedToken.setContentHuggingPriority(.init(1), for: .horizontal)
        let tokenRow = Panel.row([maskedToken, copyToken, roll], spacing: 2)

        oldToken.translatesAutoresizingMaskIntoConstraints = false
        let cancel = TextButton(title: "Cancel", icon: nil, look: MCPPanel.outlineLook, height: 30)
        cancel.onClick = { [unowned self] in
            confirmingRoll = false
            render()
        }
        let confirm = TextButton(
            title: "Roll token", icon: nil,
            look: TextButton.Look(
                fill: Theme.accent, hoverFill: Theme.accent.blended(withFraction: 0.1, of: .white) ?? Theme.accent,
                border: nil, text: Panel.onAccent, font: Theme.sans(12, weight: .semibold)),
            height: 30)
        confirm.onClick = { [unowned self] in rollToken() }
        let buttons = Panel.row([Panel.spacer(), cancel, confirm], spacing: 8)
        let rule = RuledColumn(
            [Panel.rows([("Old token", oldToken), ("Clients affected", affected)]), buttons],
            spacing: 10, insets: NSEdgeInsets(top: 10, left: 0, bottom: 0, right: 0))

        let column = Column(
            [tokenRow, Panel.rows([("Source", source), ("Refused", refused)]), rollDetails],
            spacing: 8, insets: NSEdgeInsetsZero)
        rollDetailsContent = rule
        return Card.around(column, fill: Theme.surface, border: nil, radius: 10, padding: NSEdgeInsets(top: 12, left: 12, bottom: 12, right: 12))
    }

    private func makeToolGroup(_ group: MCPToolGroup) -> NSView {
        let row = DisclosureRow(name: group.group, count: "\(group.names.count)")
        let names = FlowView(
            group.names.map { chip(MCPPanel.shortName($0), color: Panel.value, fill: Theme.surface) }, spacing: 4)
        let body = Column([names], spacing: 0, insets: NSEdgeInsets(top: 2, left: 0, bottom: 8, right: 0))
        let column = Column([row], spacing: 0, insets: NSEdgeInsetsZero)
        row.onClick = { [unowned row, unowned column] in
            row.isExpanded.toggle()
            column.replace(with: row.isExpanded ? [row, body] : [row])
        }
        return column
    }

    private func heading(_ title: String) -> NSTextField {
        let field = Panel.text(title.uppercased(), Theme.sans(11, weight: .semibold), Panel.label)
        field.attributedStringValue = NSAttributedString(
            string: title.uppercased(),
            attributes: [.font: Theme.sans(11, weight: .semibold), .foregroundColor: Panel.label, .kern: 0.66])
        field.setAccessibilityRole(.staticText)
        field.setAccessibilityLabel(title)
        return field
    }

    private func headingRow(_ title: String, _ trailing: NSView) -> NSView {
        Panel.row([heading(title), Panel.spacer(), trailing], spacing: 8)
    }

    private func wire() {
        toggle.onClick = { [unowned self] in setServer(!running) }
        close.onClick = { [unowned self] in onClose() }
        copyEndpoint.onClick = { [unowned self] in copy(url, as: .endpoint) }
        copyToken.onClick = { [unowned self] in copy(token.value, as: .token) }
        copyConfig.onClick = { [unowned self] in copy(clientConfig(), as: .config) }
        tokenTab.onClick = { [unowned self] in pickToken() }
        anonymousTab.onClick = { [unowned self] in pickAnonymous() }
        roll.onClick = { [unowned self] in
            confirmingRoll = true
            render()
        }
    }

    // MARK: Actions

    private func pickToken() {
        guard anonymous else {
            return
        }
        apply(anonymous: false, token: token)
    }

    private func pickAnonymous() {
        guard !anonymous, let window else {
            return
        }
        let alert = NSAlert()
        alert.alertStyle = .critical
        alert.messageText = "Allow anonymous MCP clients?"
        alert.accessoryView = MCPPanel.anonymousScope()
        // The first button is the default.
        alert.addButton(withTitle: "Cancel")
        alert.addButton(withTitle: "Allow anonymous").hasDestructiveAction = true
        Task {
            guard await alert.beginSheetModal(for: window) == .alertSecondButtonReturn else {
                return
            }
            apply(anonymous: true, token: token)
        }
    }

    private func rollToken() {
        confirmingRoll = false
        apply(anonymous: false, token: MCPToken.generate(source: .rolled(Date())))
    }

    private var access: MCPAccess {
        anonymous ? .anonymous : .bearer(token.value)
    }

    // A running server changes access in place, so its clients and activity stay. While the server starts or
    // stops, the change waits for its next start.
    private func apply(anonymous: Bool, token: MCPToken) {
        if running, !changing {
            do throws(EngineError) {
                try session.setMCPAccess(anonymous ? .anonymous : .bearer(token.value))
            } catch {
                onError("MCP server: \(error.description)")
                return
            }
        }
        self.anonymous = anonymous
        self.token = token
        render()
    }

    private func copy(_ text: String, as what: Copied) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(text, forType: .string)
        copied = what
        render()
        copyReset?.cancel()
        copyReset = Task {
            try? await Task.sleep(for: .milliseconds(1200))
            guard !Task.isCancelled else {
                return
            }
            copied = nil
            render()
        }
    }

    private func clientConfig() -> String {
        var server: [String: Any] = ["url": url]
        if !anonymous {
            server["headers"] = ["Authorization": "Bearer \(token.value)"]
        }
        let config: [String: Any] = ["mcpServers": ["starling": server]]
        guard let data = try? JSONSerialization.data(withJSONObject: config, options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]) else {
            return ""
        }
        return String(decoding: data, as: UTF8.self)
    }

    // MARK: Status

    private func updatePolling() {
        let wanted = running && !isHidden && window != nil
        if wanted, poll == nil {
            poll = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in
                MainActor.assumeIsolated {
                    self?.refresh()
                }
            }
        } else if !wanted {
            poll?.invalidate()
            poll = nil
        }
    }

    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        updatePolling()
    }

    // The last snapshot stays after the server stops, so its activity stays readable.
    private func refresh() {
        if running, let next = session.mcpStatus() {
            let activityChanged = next.activity != status?.activity
            status = next
            render(activity: activityChanged)
        } else {
            render(activity: false)
        }
    }

    // MARK: Rendering

    private func render() {
        render(activity: true)
    }

    private func render(activity: Bool) {
        toggle.isOn = running
        logo.color = running ? Theme.accent : Theme.text2
        endpoint.stringValue = url
        endpoint.textColor = running ? Panel.value : Panel.label
        protocolVersion.stringValue = status?.protocolVersion ?? "2025-11-25"
        copyEndpoint.icon = copied == .endpoint ? .check : .copy
        copyEndpoint.tint = copied == .endpoint ? Theme.accent : nil

        tokenTab.look = MCPPanel.segment(selected: !anonymous, danger: false)
        anonymousTab.look = MCPPanel.segment(selected: anonymous, danger: true)
        tokenTab.setAccessibilityValue(anonymous ? 0 : 1)
        anonymousTab.setAccessibilityValue(anonymous ? 1 : 0)
        let card = anonymous ? anonymousCard : tokenCard
        if accessCard.arrangedSubviews.first !== card {
            accessCard.replace(with: [card])
        }

        // A short token shows only the mask, so the ends never reveal most of it.
        let shown = token.value.count >= 12
        let head = shown ? String(token.value.prefix(4)) : ""
        let tail = shown ? String(token.value.suffix(4)) : ""
        let masked = NSMutableAttributedString(string: head, attributes: [.font: Theme.mono(14), .foregroundColor: Theme.text])
        masked.append(NSAttributedString(string: "••••••••", attributes: [.font: Theme.mono(14), .foregroundColor: Panel.mask]))
        masked.append(NSAttributedString(string: tail, attributes: [.font: Theme.mono(14), .foregroundColor: Theme.text]))
        maskedToken.attributedStringValue = masked
        maskedToken.setAccessibilityLabel(shown ? "Token, starts \(head), ends \(tail)" : "Token")
        copyToken.icon = copied == .token ? .check : .copy
        copyToken.tint = copied == .token ? Theme.accent : nil
        copyToken.setAccessibilityLabel(copied == .token ? "Token copied" : "Copy token")
        source.stringValue = switch token.source {
        case .environment: "STARLING_MCP_TOKEN"
        case .generated: "Generated at launch"
        case .rolled(let date): "Rolled \(MCPPanel.clock.string(from: date))"
        }
        refused.stringValue = "\(status?.refused ?? 0)"

        let clients = running ? status?.clients ?? [] : []
        let old = NSMutableAttributedString(string: "\(head)…\(tail) ", attributes: [.font: Theme.mono(12), .foregroundColor: Theme.text])
        old.append(NSAttributedString(string: "→ 401", attributes: [.font: Theme.mono(12), .foregroundColor: Panel.dangerText]))
        oldToken.attributedStringValue = old
        affected.stringValue = "\(clients.count)"
        let showRoll = confirmingRoll && !anonymous
        if showRoll != !rollDetails.arrangedSubviews.isEmpty, let rollDetailsContent {
            rollDetails.replace(with: showRoll ? [rollDetailsContent] : [])
        }

        clientCount.stringValue = "\(clients.count)"
        clientRows.replace(with: clients.map(clientRow))
        if activity {
            activityRows.replace(with: (status?.activity ?? []).map(activityRow))
        }
        copyConfig.title = copied == .config ? "Copied" : "Copy client config"
    }

    private func clientRow(_ client: MCPStatus.Client) -> NSView {
        let seen = Date(timeIntervalSince1970: client.lastSeen / 1000)
        let recent = Date().timeIntervalSince(seen) < 10
        let name = Panel.text(client.name ?? "Unknown", Theme.sans(13, weight: .medium), Theme.text)
        var nameViews: [NSView] = [name]
        if let version = client.version {
            nameViews.append(Panel.text(version, Theme.mono(11), Panel.label))
        }
        let title = Panel.row(nameViews + [Panel.spacer()], spacing: 6)
        title.alignment = .firstBaseline
        let calls = client.calls == 1 ? "1 call" : "\(client.calls) calls"
        let detail = Panel.text("\(calls) · last \(MCPPanel.ago(seen))", Theme.sans(12), Panel.label)
        let text = Column([title, detail], spacing: 0, insets: NSEdgeInsetsZero)
        let dot = Dot(color: recent ? Theme.accent : Theme.faint)
        let row = NSView()
        row.translatesAutoresizingMaskIntoConstraints = false
        row.addSubview(dot)
        row.addSubview(text)
        NSLayoutConstraint.activate([
            dot.leadingAnchor.constraint(equalTo: row.leadingAnchor),
            dot.topAnchor.constraint(equalTo: row.topAnchor, constant: 6),
            text.leadingAnchor.constraint(equalTo: dot.trailingAnchor, constant: 10),
            text.trailingAnchor.constraint(equalTo: row.trailingAnchor),
            text.topAnchor.constraint(equalTo: row.topAnchor),
            text.bottomAnchor.constraint(equalTo: row.bottomAnchor),
        ])
        return row
    }

    private func activityRow(_ entry: MCPStatus.Entry) -> NSView {
        let time: Double
        let tool: NSTextField
        let detail: String?
        let result: NSTextField
        switch entry {
        case let .call(at, _, name, summary, failed, milliseconds):
            time = at
            tool = Panel.text(name, Theme.mono(12), Theme.text)
            detail = summary
            let duration = milliseconds < 1 ? "<1 ms" : "\(milliseconds) ms"
            result = Panel.text(failed ? "error" : duration, Theme.mono(11), failed ? Theme.err : Panel.label)
        case let .refusal(at, userAgent, wrongToken, count):
            time = at
            tool = Panel.text("Refused", Theme.mono(12), Theme.err)
            let reason = wrongToken ? "Wrong token" : "No token"
            let agent = userAgent.map { " · \($0)" } ?? ""
            detail = reason + agent + (count > 1 ? " ×\(count)" : "")
            result = Panel.text("401", Theme.mono(11), Theme.err)
        }
        let clock = Panel.text(
            MCPPanel.clock.string(from: Date(timeIntervalSince1970: time / 1000)), Theme.mono(11), Panel.label)
        var lines: [NSView] = [tool]
        if let detail {
            lines.append(Panel.text(detail, Theme.sans(12), Panel.label))
        }
        let middle = Column(lines, spacing: 0, insets: NSEdgeInsetsZero)
        result.setContentCompressionResistancePriority(.required, for: .horizontal)
        result.setContentHuggingPriority(.required, for: .horizontal)
        let row = NSView()
        row.translatesAutoresizingMaskIntoConstraints = false
        for view in [clock, middle, result] {
            row.addSubview(view)
        }
        NSLayoutConstraint.activate([
            clock.leadingAnchor.constraint(equalTo: row.leadingAnchor),
            clock.widthAnchor.constraint(equalToConstant: 54),
            clock.firstBaselineAnchor.constraint(equalTo: tool.firstBaselineAnchor),
            middle.leadingAnchor.constraint(equalTo: clock.trailingAnchor, constant: 8),
            middle.topAnchor.constraint(equalTo: row.topAnchor),
            middle.bottomAnchor.constraint(equalTo: row.bottomAnchor),
            result.leadingAnchor.constraint(equalTo: middle.trailingAnchor, constant: 8),
            result.trailingAnchor.constraint(equalTo: row.trailingAnchor),
            result.firstBaselineAnchor.constraint(equalTo: tool.firstBaselineAnchor),
        ])
        return row
    }

    // MARK: Shared values

    private static let sectionInsets = NSEdgeInsets(top: 16, left: 20, bottom: 16, right: 20)

    private static let clock: DateFormatter = {
        let formatter = DateFormatter()
        formatter.dateFormat = "HH:mm:ss"
        return formatter
    }()

    private static let outlineLook = TextButton.Look(
        fill: .clear, hoverFill: Theme.hover, border: Panel.outline, text: Theme.text, font: Theme.sans(12, weight: .medium))

    private static func segment(selected: Bool, danger: Bool) -> TextButton.Look {
        let fill: NSColor = selected ? (danger ? Panel.dangerSelected : Panel.selected) : .clear
        let text: NSColor = selected ? (danger ? Panel.danger : Theme.text) : Theme.text2
        return TextButton.Look(
            fill: fill, hoverFill: selected ? fill : Theme.hover, border: nil, text: text, font: Theme.sans(12, weight: .medium))
    }

    private static func shortName(_ tool: String) -> String {
        tool.hasPrefix("browser_") ? String(tool.dropFirst("browser_".count)) : tool
    }

    private static func ago(_ date: Date) -> String {
        let seconds = max(0, Int(Date().timeIntervalSince(date)))
        if seconds < 60 {
            return "\(seconds) s ago"
        }
        if seconds < 3600 {
            return "\(seconds / 60) min ago"
        }
        return "\(seconds / 3600) h ago"
    }

    /// The anonymous confirmation's scope as label and value rows.
    private static func anonymousScope() -> NSView {
        func line(_ text: String) -> NSTextField {
            let field = NSTextField(labelWithString: text)
            field.font = .systemFont(ofSize: 12)
            return field
        }
        func name(_ text: String) -> NSTextField {
            let field = line(text)
            field.textColor = .secondaryLabelColor
            return field
        }
        let scope = NSStackView(views: [
            line("• Drive the page"), line("• Read form values, including passwords"), line("• Act on signed-in sites"),
        ])
        scope.orientation = .vertical
        scope.alignment = .leading
        scope.spacing = 2
        let grid = NSGridView(views: [[name("Clients"), line("Any process on this Mac")], [name("Scope"), scope]])
        grid.columnSpacing = 12
        grid.rowSpacing = 6
        grid.rowAlignment = .firstBaseline
        grid.frame = NSRect(origin: .zero, size: grid.fittingSize)
        return grid
    }
}

/// A container whose subviews lay out from the top, as a scroll view's document.
final class FlippedView: NSView {
    override var isFlipped: Bool { true }
}
