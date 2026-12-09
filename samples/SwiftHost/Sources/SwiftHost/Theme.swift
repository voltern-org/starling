// SPDX-License-Identifier: Apache-2.0
import AppKit
import CoreText

/// The dark chrome tokens shared with the MAUI and Uno browser samples.
@MainActor
enum Theme {
    static let bg = rgb(0x18171a)
    static let surface = rgb(0x232225)
    static let hover = white(alpha: 10)
    static let press = white(alpha: 18)
    static let hair = white(alpha: 26)
    static let strong = white(alpha: 56)
    static let text = rgb(0xececec)
    static let text2 = rgb(0xb8b6b3)
    static let muted = rgb(0x82807c)
    static let faint = rgb(0x58565a)
    static let accent = rgb(0x7ec59e)
    static let accentBg = rgb(0x7ec59e, alpha: 36)
    static let err = rgb(0xef6f7a)

    static func mono(_ size: CGFloat) -> NSFont {
        font(monoDescriptor, size) ?? .monospacedSystemFont(ofSize: size, weight: .regular)
    }

    /// Registers the fonts that the MAUI sample ships. The files stay in that sample's folder.
    static func registerFonts() {
        for name in ["Geist-Variable.ttf", "GeistMono-Variable.ttf"] {
            CTFontManagerRegisterFontsForURL(fontFolder.appendingPathComponent(name) as CFURL, .process, nil)
        }
    }

    // The path is fixed at build time, so the app finds the fonts only in the checkout that built it.
    private static let fontFolder = URL(fileURLWithPath: #filePath)
        .appendingPathComponent("../../../../MauiBrowser/Resources/Fonts").standardizedFileURL

    // The file holds one descriptor per named weight, and the first is Thin.
    private static let monoDescriptor: CTFontDescriptor? = {
        let url = fontFolder.appendingPathComponent("GeistMono-Variable.ttf") as CFURL
        let all = CTFontManagerCreateFontDescriptorsFromURL(url) as? [CTFontDescriptor] ?? []
        return all.first { CTFontDescriptorCopyAttribute($0, kCTFontStyleNameAttribute) as? String == "Regular" }
            ?? all.first
    }()

    private static func font(_ descriptor: CTFontDescriptor?, _ size: CGFloat) -> NSFont? {
        descriptor.map { CTFontCreateWithFontDescriptor($0, size, nil) as NSFont }
    }

    private static func rgb(_ hex: UInt32, alpha: Int = 255) -> NSColor {
        NSColor(
            srgbRed: CGFloat((hex >> 16) & 0xFF) / 255,
            green: CGFloat((hex >> 8) & 0xFF) / 255,
            blue: CGFloat(hex & 0xFF) / 255,
            alpha: CGFloat(alpha) / 255)
    }

    private static func white(alpha: Int) -> NSColor {
        rgb(0xFFFFFF, alpha: alpha)
    }
}

/// A chrome icon on a 16 x 16 grid, y down, stroked at 1.5.
struct Icon: Equatable {
    let pathData: String

    static let back = Icon(pathData: "M9.5 3.5 5 8l4.5 4.5")
    static let forward = Icon(pathData: "M6.5 3.5 11 8l-4.5 4.5")
    static let reload = Icon(pathData: "M13 8a5 5 0 1 1-1.5-3.5M13 3v2h-2")
    static let stop = Icon(pathData: "M4.5 4.5h7v7h-7z")
    static let lock = Icon(pathData: "M4.5 7V5.5a3.5 3.5 0 0 1 7 0V7M3.5 7h9v6h-9z")
    static let shield = Icon(pathData: "M8 1.5 13 3v5c0 3-2.5 5.5-5 6.5C5.5 13.5 3 11 3 8V3l5-1.5Z")
    static let agent = Icon(pathData: "M4 2.5 12.5 7 8.8 8.3 7.5 12Z")
    static let copy = Icon(pathData: "M5.5 5.5h7v7h-7zM10.5 3.5h-7v7")

    static let size: CGFloat = 16

    /// Strokes the icon centered in `rect`. The context must have y pointing down.
    func stroke(in rect: CGRect, color: NSColor, context: CGContext) {
        context.saveGState()
        context.translateBy(x: rect.midX - Icon.size / 2, y: rect.midY - Icon.size / 2)
        context.addPath(SVGPath.parse(pathData))
        context.setStrokeColor(color.cgColor)
        context.setLineWidth(1.5)
        context.setLineCap(.round)
        context.setLineJoin(.round)
        context.strokePath()
        context.restoreGState()
    }
}
