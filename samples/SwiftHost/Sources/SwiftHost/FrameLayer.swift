// SPDX-License-Identifier: Apache-2.0
import QuartzCore

extension CALayer {
    func show(_ frame: Frame) {
        guard
            let provider = CGDataProvider(data: frame.pixels as CFData),
            let image = CGImage(
                width: frame.width,
                height: frame.height,
                bitsPerComponent: 8,
                bitsPerPixel: 32,
                bytesPerRow: frame.width * 4,
                space: CGColorSpace(name: CGColorSpace.sRGB)!,
                bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.last.rawValue),
                provider: provider,
                decode: nil,
                shouldInterpolate: true,
                intent: .defaultIntent)
        else {
            return
        }
        contentsScale = frame.scale
        contents = image
    }
}
