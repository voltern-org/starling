// SPDX-License-Identifier: Apache-2.0
import AppKit

/// An indeterminate bar along the top edge of the page. The engine reports no load progress,
/// so a segment sweeps across rather than filling to a percentage.
@MainActor
final class LoadingBar: NSView {
    static let height: CGFloat = 2

    private static let sweepSeconds = 1.1
    private static let segmentFraction: CGFloat = 0.3
    // Busy spells that end and restart within this window keep one sweep running instead of flickering.
    private static let hideDelay = Duration.milliseconds(180)

    private let segment = CALayer()
    private var hide: Task<Void, Never>?
    private var active = false

    init() {
        super.init(frame: .zero)
        wantsLayer = true
        layer?.masksToBounds = true
        segment.backgroundColor = Theme.accent.cgColor
        layer?.addSublayer(segment)
        isHidden = true
        setAccessibilityElement(true)
        setAccessibilityRole(.progressIndicator)
        setAccessibilityLabel("Loading")
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    override func hitTest(_ point: NSPoint) -> NSView? { nil }

    func setActive(_ newValue: Bool) {
        if newValue {
            hide?.cancel()
            hide = nil
            if !active {
                active = true
                isHidden = false
                startSweep()
            }
        } else if active, hide == nil {
            hide = Task { [weak self] in
                try? await Task.sleep(for: LoadingBar.hideDelay)
                guard !Task.isCancelled, let self else {
                    return
                }
                active = false
                hide = nil
                isHidden = true
                segment.removeAllAnimations()
            }
        }
    }

    override func layout() {
        super.layout()
        if active {
            startSweep()
        }
    }

    private func startSweep() {
        let width = bounds.width
        let segmentWidth = width * LoadingBar.segmentFraction
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        segment.removeAllAnimations()
        if NSWorkspace.shared.accessibilityDisplayShouldReduceMotion {
            segment.frame = bounds
            segment.opacity = 0.6
            CATransaction.commit()
            return
        }
        segment.opacity = 1
        segment.frame = CGRect(x: -segmentWidth, y: 0, width: segmentWidth, height: bounds.height)
        CATransaction.commit()
        let sweep = CABasicAnimation(keyPath: "position.x")
        sweep.fromValue = -segmentWidth / 2
        sweep.toValue = width + segmentWidth / 2
        sweep.duration = LoadingBar.sweepSeconds
        sweep.timingFunction = CAMediaTimingFunction(name: .easeInEaseOut)
        sweep.repeatCount = .infinity
        segment.add(sweep, forKey: "sweep")
    }
}
