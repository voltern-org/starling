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

    static func sans(_ size: CGFloat, weight: NSFont.Weight = .regular) -> NSFont {
        let descriptor = NSFontDescriptor(fontAttributes: [
            .family: "Geist",
            .traits: [NSFontDescriptor.TraitKey.weight: weight],
        ])
        return NSFont(descriptor: descriptor, size: size) ?? .systemFont(ofSize: size, weight: weight)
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

/// A stroked icon, y down, drawn `size` points square.
struct Icon: Equatable {
    let pathData: String
    /// The side of the square that the path data uses.
    let grid: CGFloat
    /// In path units.
    let lineWidth: CGFloat
    let size: CGFloat

    /// A chrome icon on a 16 x 16 grid, stroked at 1.5.
    init(_ pathData: String) {
        self.init(pathData: pathData, grid: 16, lineWidth: 1.5, size: 16)
    }

    init(pathData: String, grid: CGFloat, lineWidth: CGFloat, size: CGFloat) {
        self.pathData = pathData
        self.grid = grid
        self.lineWidth = lineWidth
        self.size = size
    }

    static let back = Icon("M9.5 3.5 5 8l4.5 4.5")
    static let forward = Icon("M6.5 3.5 11 8l-4.5 4.5")
    static let reload = Icon("M13 8a5 5 0 1 1-1.5-3.5M13 3v2h-2")
    static let stop = Icon("M4.5 4.5h7v7h-7z")
    static let lock = Icon("M4.5 7V5.5a3.5 3.5 0 0 1 7 0V7M3.5 7h9v6h-9z")
    static let shield = Icon("M8 1.5 13 3v5c0 3-2.5 5.5-5 6.5C5.5 13.5 3 11 3 8V3l5-1.5Z")
    static let copy = Icon("M5.5 5.5h7v7h-7zM10.5 3.5h-7v7")
    static let check = Icon("M3.5 8.5 6.5 11.5 12.5 4.5")
    static let close = Icon("M4.5 4.5l7 7M11.5 4.5l-7 7")
    static let chevronRight = Icon("M6 3.5 10.5 8 6 12.5")
    static let chevronDown = Icon("M3.5 6 8 10.5 12.5 6")

    /// The Model Context Protocol logo, from the modelcontextprotocol repository (MIT).
    static func mcp(size: CGFloat) -> Icon {
        Icon(
            pathData: "M25 97.8528L92.8823 29.9706C102.255 20.598 117.451 20.598 126.823 29.9706V29.9706C136.196 39.3431 "
                + "136.196 54.5391 126.823 63.9117L75.5581 115.177"
                + "M76.2653 114.47L126.823 63.9117C136.196 54.5391 151.392 54.5391 160.765 63.9117L161.118 64.2652C170.491 "
                + "73.6378 170.491 88.8338 161.118 98.2063L99.7248 159.6C96.6006 162.724 96.6006 167.789 99.7248 170.913"
                + "L112.331 183.52"
                + "M109.853 46.9411L59.6482 97.1457C50.2757 106.518 50.2757 121.714 59.6482 131.087V131.087C69.0208 140.459 "
                + "84.2168 140.459 93.5894 131.087L143.794 80.8822",
            grid: 195, lineWidth: 15, size: size)
    }

    /// Strokes the icon centered in `rect`. The context must have y pointing down.
    func stroke(in rect: CGRect, color: NSColor, context: CGContext) {
        context.saveGState()
        context.translateBy(x: rect.midX - size / 2, y: rect.midY - size / 2)
        context.scaleBy(x: size / grid, y: size / grid)
        context.addPath(SVGPath.parse(pathData))
        context.setStrokeColor(color.cgColor)
        context.setLineWidth(lineWidth)
        context.setLineCap(.round)
        context.setLineJoin(.round)
        context.strokePath()
        context.restoreGState()
    }
}
