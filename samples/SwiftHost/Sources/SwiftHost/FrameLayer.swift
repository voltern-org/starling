// SPDX-License-Identifier: Apache-2.0
import QuartzCore

extension Frame {
    /// Nil when Core Graphics rejects the pixels.
    var image: CGImage? {
        guard let provider = CGDataProvider(data: pixels as CFData) else {
            return nil
        }
        return CGImage(
            width: width,
            height: height,
            bitsPerComponent: 8,
            bitsPerPixel: 32,
            bytesPerRow: width * 4,
            space: CGColorSpace(name: CGColorSpace.sRGB)!,
            bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.last.rawValue),
            provider: provider,
            decode: nil,
            shouldInterpolate: true,
            intent: .defaultIntent)
    }
}

extension CALayer {
    func show(_ frame: Frame) {
        guard let image = frame.image else {
            return
        }
        contentsScale = frame.scale
        contents = image
    }
}
