// SPDX-License-Identifier: Apache-2.0
import AppKit

let pageSize = NSSize(width: 1024, height: 768)

let environment = ProcessInfo.processInfo.environment
let pluginWidth = Int(BrowserWindow.pluginWidth)

let session: EngineSession
let plugin: Plugin?
do {
    session = try EngineSession(width: Int(pageSize.width), height: Int(pageSize.height))
    switch (environment["STARLING_PLUGIN_URL"], environment["STARLING_PLUGIN_WASM"]) {
    case (let url?, nil):
        plugin = .page(try EngineSession(width: pluginWidth, height: Int(pageSize.height)), url: url)
    case (nil, let path?):
        plugin = .module(try PluginSession(path: path, width: pluginWidth, height: Int(pageSize.height)))
    case (nil, nil):
        plugin = nil
    case (_?, _?):
        throw EngineError(code: .other, description: "Set STARLING_PLUGIN_URL or STARLING_PLUGIN_WASM, not both.")
    }
} catch {
    FileHandle.standardError.write(Data("starling: \(error)\n".utf8))
    exit(1)
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }
}

/// AppKit routes Command shortcuts through the main menu, so text fields need its Edit items to copy and paste.
@MainActor
func mainMenu() -> NSMenu {
    func menu(_ title: String, _ items: [(String, Selector, String)]) -> NSMenuItem {
        let submenu = NSMenu(title: title)
        for (itemTitle, action, key) in items {
            submenu.addItem(withTitle: itemTitle, action: action, keyEquivalent: key)
        }
        let item = NSMenuItem(title: title, action: nil, keyEquivalent: "")
        item.submenu = submenu
        return item
    }
    let bar = NSMenu()
    bar.addItem(menu("SwiftHost", [("Quit SwiftHost", #selector(NSApplication.terminate(_:)), "q")]))
    bar.addItem(menu("File", [("Close", #selector(NSWindow.performClose(_:)), "w")]))
    bar.addItem(menu("Edit", [
        ("Cut", #selector(NSText.cut(_:)), "x"),
        ("Copy", #selector(NSText.copy(_:)), "c"),
        ("Paste", #selector(NSText.paste(_:)), "v"),
        ("Select All", #selector(NSText.selectAll(_:)), "a"),
    ]))
    return bar
}

let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.setActivationPolicy(.regular)
app.mainMenu = mainMenu()

Theme.registerFonts()
/// 32 random bytes as unpadded base64url text, which is an RFC 6750 b64token.
func newMCPToken() -> String {
    var generator = SystemRandomNumberGenerator()
    let bytes = (0..<32).map { _ in UInt8.random(in: .min ... .max, using: &generator) }
    return Data(bytes).base64EncodedString()
        .replacingOccurrences(of: "+", with: "-")
        .replacingOccurrences(of: "/", with: "_")
        .replacingOccurrences(of: "=", with: "")
}

let requestedMCP = environment["STARLING_MCP_URL"].flatMap { $0.isEmpty ? nil : $0 }
let browser = BrowserWindow(
    session: session,
    plugin: plugin,
    pageSize: pageSize,
    mcpURL: requestedMCP ?? "http://127.0.0.1:3078/mcp",
    mcpToken: environment["STARLING_MCP_TOKEN"].flatMap { $0.isEmpty ? nil : $0 } ?? newMCPToken(),
    startsMCP: requestedMCP != nil)
browser.window.center()
browser.window.makeKeyAndOrderFront(nil)
if CommandLine.arguments.count > 1 {
    browser.open(CommandLine.arguments[1])
} else {
    browser.editAddress()
}

app.activate()
app.run()
