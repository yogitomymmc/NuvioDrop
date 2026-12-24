import AppKit
import ImageIO
import QuartzCore

private func unit(_ value: Double) -> Double { max(0, min(1, value)) }

private func ease(_ value: Double) -> Double {
    let t = unit(value)
    return t * t * (3 - 2 * t)
}

private func color(_ argb: UInt32) -> CGColor {
    CGColor(red: CGFloat((argb >> 16) & 255) / 255, green: CGFloat((argb >> 8) & 255) / 255,
            blue: CGFloat(argb & 255) / 255, alpha: CGFloat(argb >> 24) / 255)
}

@MainActor
final class TransferOverlay {
    private static let intro = 4.8
    private static let slideStart = 5.7
    private static let slideDuration = 0.95

    private var shade: NSPanel?
    private var effect: NSPanel?
    private var progress: NSPanel?
    private var card: ProgressCard?
    private var timeline: Task<Void, Never>?
    private var dismissal: Task<Void, Never>?
    private let art = TransferArt()
    private var started = 0.0
    private var result: String?
    private var count = 0
    private var total: Int64 = 0
    private var bytes: Int64 = 0
    private var speed = 0.0
    private var demo = false
    private var outgoing = false
    private var reduced = false
    private(set) var saved = 0

    func prepare() {
        if let screen = NSScreen.main { art.prepare(size: screen.frame.size) }
    }

    func start(count: Int, total: Int64, demo: Bool = false, outgoing: Bool = false) {
        close()
        guard let screen = NSScreen.screens.first(where: { $0.frame.contains(NSEvent.mouseLocation) })
                ?? NSScreen.main else { return }
        self.count = count
        self.total = total
        self.demo = demo
        self.outgoing = outgoing
        bytes = 0
        speed = 0
        saved = 0
        result = nil
        reduced = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion || UserDefaults.standard.bool(forKey: "reduceTransferMotion")

        let frame = screen.frame
        art.prepare(size: frame.size)
        let shade = overlayPanel(frame: screen.frame)
        shade.backgroundColor = .black
        shade.isOpaque = true
        shade.alphaValue = 0
        self.shade = shade

        let height = TransferArt.height(for: frame.size)
        let box = NSRect(x: frame.minX, y: frame.maxY - height, width: frame.width, height: height)
        let effect = overlayPanel(frame: box)
        let view = NSView(frame: NSRect(origin: .zero, size: box.size))
        let layer = CALayer()
        layer.frame = view.bounds
        layer.masksToBounds = true
        view.layer = layer
        view.wantsLayer = true
        effect.contentView = view
        self.effect = effect

        started = ProcessInfo.processInfo.systemUptime
        shade.orderFrontRegardless()
        effect.orderFrontRegardless()
        art.play(in: layer, screen: frame.size, duration: Self.intro, reduced: reduced, outgoing: outgoing)
        animate(duration: 0.42) { shade.animator().alphaValue = 0.32 }

        timeline = Task { @MainActor [weak self] in
            do {
                try await Self.sleep(Self.intro)
                guard let self else { return }
                self.effect?.orderOut(nil)
                self.effect = nil
                self.showProgress(in: screen.visibleFrame)
                try await Self.sleep(Self.slideStart - Self.intro)
                self.moveProgress(in: screen.visibleFrame)
                try await Self.sleep(Self.slideDuration)
                self.shade?.orderOut(nil)
                self.shade = nil

                // Only the demo needs a clock. Real progress is event-driven.
                guard self.demo else { return }
                while self.result == nil {
                    if self.elapsed >= 10.4 {
                        self.finish(saved: self.count, result: "complete")
                        break
                    }
                    self.refreshProgress()
                    try await Self.sleep(0.25)
                }
            } catch {
                // A new transfer or quitting cancels this timeline.
            }
        }
    }

    func update(saved: Int, bytes: Int64, speed: Double) {
        self.saved = saved
        self.bytes = bytes
        self.speed = speed
        refreshProgress()
    }

    func finish(saved: Int, result: String) {
        guard shade != nil || progress != nil, self.result == nil else { return }
        self.saved = saved
        self.result = result
        refreshProgress()
        let delay = max(1.25, Self.slideStart + Self.slideDuration + 0.75 - elapsed)
        dismissal = Task { @MainActor [weak self] in
            do {
                try await Self.sleep(delay)
                guard let self, let progress = self.progress else { return }
                self.animate(duration: 0.55) { progress.animator().alphaValue = 0 }
                try await Self.sleep(0.55)
                self.close()
            } catch {}
        }
    }

    func close() {
        timeline?.cancel()
        timeline = nil
        dismissal?.cancel()
        dismissal = nil
        shade?.orderOut(nil)
        effect?.orderOut(nil)
        progress?.orderOut(nil)
        shade = nil
        effect = nil
        progress = nil
        card = nil
    }

    private static func sleep(_ duration: Double) async throws {
        try await Task.sleep(nanoseconds: UInt64(duration * 1_000_000_000))
        try Task.checkCancellation()
    }

    private var elapsed: Double { ProcessInfo.processInfo.systemUptime - started }

    private func animate(duration: Double, _ changes: () -> Void) {
        NSAnimationContext.runAnimationGroup { context in
            context.duration = duration
            context.timingFunction = CAMediaTimingFunction(name: .easeInEaseOut)
            changes()
        }
    }

    private func progressBox(in area: NSRect, atCorner: Bool) -> NSRect {
        let width = min(area.width - 36, 328)
        let height: CGFloat = 66
        return NSRect(x: atCorner ? area.maxX - width - 18 : area.midX - width / 2,
                      y: atCorner ? (outgoing ? area.maxY - height - 12 : area.minY + 18) : area.midY - height / 2,
                      width: width, height: height)
    }

    private func showProgress(in area: NSRect) {
        let box = progressBox(in: area, atCorner: reduced)
        let window = overlayPanel(frame: box)
        let card = ProgressCard(frame: NSRect(origin: .zero, size: box.size))
        card.wantsLayer = true
        card.layerContentsRedrawPolicy = .onSetNeedsDisplay
        window.contentView = card
        window.alphaValue = 0
        self.progress = window
        self.card = card
        refreshProgress()
        window.orderFrontRegardless()
        animate(duration: 0.3) { window.animator().alphaValue = 1 }
    }

    private func moveProgress(in area: NSRect) {
        let destination = progressBox(in: area, atCorner: true)
        animate(duration: Self.slideDuration) {
            if !reduced { progress?.animator().setFrame(destination, display: false) }
            shade?.animator().alphaValue = 0
        }
    }

    private func refreshProgress() {
        guard let card else { return }
        let fraction: Double
        if result == "complete" { fraction = 1 }
        else if demo { fraction = unit((elapsed - Self.intro) / 5.6) }
        else { fraction = total > 0 ? min(0.999, Double(bytes) / Double(total)) : 0 }

        let title: String
        if result == "complete" {
            title = demo ? "Демо завершено" : outgoing ? "Отправлено файлов: \(saved)" : "Сохранено файлов: \(saved)"
        } else if result != nil {
            title = outgoing ? "Остановлено · отправлено \(saved)" : "Остановлено · сохранено \(saved)"
        } else if demo {
            title = "NuvioDrop · Демо приёма"
        } else {
            title = String(format: outgoing ? "Отправка %d/%d · %.1f МБ/с" : "Приём %d/%d · %.1f МБ/с",
                           min(saved + 1, count), count, speed / 1_048_576)
        }
        guard card.title != title || card.fraction != fraction else { return }
        card.title = title
        card.fraction = fraction
        card.needsDisplay = true
    }

    private func overlayPanel(frame: NSRect) -> NSPanel {
        let panel = NSPanel(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel],
                            backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false
        panel.ignoresMouseEvents = true
        panel.isOpaque = false
        panel.hasShadow = false
        panel.hidesOnDeactivate = false
        panel.backgroundColor = .clear
        panel.level = .popUpMenu
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .ignoresCycle]
        return panel
    }
}

private final class ProgressCard: NSView {
    var title = ""
    var fraction = 0.0

    override func draw(_ dirtyRect: NSRect) {
        let card = NSBezierPath(roundedRect: bounds.insetBy(dx: 0.5, dy: 0.5), xRadius: 18, yRadius: 18)
        NSColor(srgbRed: 0.10, green: 0.11, blue: 0.14, alpha: 0.96).setFill()
        card.fill()
        NSColor.white.withAlphaComponent(0.25).setStroke()
        card.stroke()

        let percent = "\(Int(fraction * 100))%" as NSString
        let attributes: [NSAttributedString.Key: Any] = [
            .font: NSFont.monospacedDigitSystemFont(ofSize: 13, weight: .semibold), .foregroundColor: NSColor.white
        ]
        let right = bounds.width - 19 - percent.size(withAttributes: attributes).width
        percent.draw(at: NSPoint(x: right, y: 38), withAttributes: attributes)
        let paragraph = NSMutableParagraphStyle()
        paragraph.lineBreakMode = .byTruncatingTail
        (title as NSString).draw(in: NSRect(x: 19, y: 35, width: max(0, right - 29), height: 20), withAttributes: [
            .font: NSFont.systemFont(ofSize: 13, weight: .medium), .foregroundColor: NSColor.white,
            .paragraphStyle: paragraph
        ])

        let track = NSRect(x: 19, y: 19, width: max(0, bounds.width - 38), height: 5)
        NSColor.white.withAlphaComponent(0.20).setFill()
        NSBezierPath(roundedRect: track, xRadius: 2.5, yRadius: 2.5).fill()
        if fraction > 0 {
            let filled = NSRect(x: track.minX, y: track.minY, width: track.width * CGFloat(fraction), height: track.height)
            let fill = NSBezierPath(roundedRect: filled, xRadius: 2.5, yRadius: 2.5)
            NSGradient(starting: NSColor(srgbRed: 0, green: 0.71, blue: 1, alpha: 1),
                       ending: NSColor(srgbRed: 0.50, green: 1, blue: 0.82, alpha: 1))?.draw(in: fill, angle: 0)
        }
    }
}

@MainActor
private final class TransferArt {
    private var preparedSize: CGSize = .zero
    private var glow: CGImage?
    private static let tiles: [CGImage] = {
        guard let url = Bundle.main.url(forResource: "TransferIcons", withExtension: "png"),
              let source = CGImageSourceCreateWithURL(url as CFURL, nil),
              let strip = CGImageSourceCreateImageAtIndex(source, 0, [kCGImageSourceShouldCacheImmediately: true] as CFDictionary),
              strip.width == 4 * strip.height else { return [] }
        let edge = CGFloat(strip.height)
        return (0..<4).compactMap { strip.cropping(to: CGRect(x: CGFloat($0) * edge, y: 0, width: edge, height: edge)) }
    }()

    private static let bloomColors: [UInt32] = [
        0x80390C0D, 0xB9D73B0A, 0xEDFF770D, 0xFFFFDA68, 0xFFFFFFFF, 0xFFFFF5B6
    ]
    private static let arcStrokes: [(CGFloat, UInt32)] = [(18, 0x0BFF4D19), (7, 0x19FF5D17), (2, 0xC5FF602F)]
    private static let gradients: [UInt32: CGGradient] = Dictionary(uniqueKeysWithValues: bloomColors.compactMap { hex in
        let center = color(hex)
        guard let gradient = CGGradient(colorsSpace: CGColorSpaceCreateDeviceRGB(),
                                        colors: [center, center.copy(alpha: center.alpha * 0.42) ?? center,
                                                 center.copy(alpha: 0) ?? center] as CFArray,
                                        locations: [0, 0.44, 1]) else { return nil }
        return (hex, gradient)
    })

    private func bloom(_ q: CGContext, at point: CGPoint, x: CGFloat, y: CGFloat, ink: UInt32) {
        guard let gradient = Self.gradients[ink] else { return }
        q.saveGState()
        q.translateBy(x: point.x, y: point.y)
        q.scaleBy(x: x, y: y)
        q.drawRadialGradient(gradient, startCenter: .zero, startRadius: 0,
                             endCenter: .zero, endRadius: 1, options: [])
        q.restoreGState()
    }

    static func height(for size: CGSize) -> CGFloat {
        min(size.height, ceil(size.height * 0.68 + 36))
    }

    func prepare(size: CGSize) {
        guard size != preparedSize || glow == nil else { return }
        preparedSize = size
        _ = Self.tiles
        glow = makeGlow(size: size)
    }

    // Rasterize the soft gradients once per display size, at a resolution suited to a glow.
    private func makeGlow(size: CGSize) -> CGImage? {
        let w = size.width, h = size.height, cx = w / 2
        guard w > 0, h > 0 else { return nil }
        let height = Self.height(for: size)
        let scale = min(1, 720 / w, 420 / height)
        let pixelsWide = max(1, Int(ceil(w * scale)))
        let pixelsHigh = max(1, Int(ceil(height * scale)))
        let space = CGColorSpaceCreateDeviceRGB()
        guard let q = CGContext(data: nil, width: pixelsWide, height: pixelsHigh, bitsPerComponent: 8,
                                bytesPerRow: 0, space: space,
                                bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return nil }
        q.translateBy(x: 0, y: CGFloat(pixelsHigh))
        q.scaleBy(x: CGFloat(pixelsWide) / w, y: -CGFloat(pixelsHigh) / height)
        let u = min(w / 1280, h / 720)
        let top = CGPoint(x: cx, y: 0)
        bloom(q, at: top, x: w * 0.55, y: h * 0.59, ink: 0x80390C0D)
        let radius = max(w * 0.53, h * 0.8)
        for side in [-1, 1] {
            let center = cx + CGFloat(side) * radius * 0.94
            let arc = CGRect(x: center - radius, y: -radius * 1.31, width: radius * 2, height: radius * 2)
            for (width, ink) in Self.arcStrokes {
                q.setLineWidth(width * u)
                q.setStrokeColor(color(ink))
                q.strokeEllipse(in: arc)
            }
        }
        bloom(q, at: top, x: w * 0.41, y: h * 0.43, ink: 0xB9D73B0A)
        bloom(q, at: top, x: w * 0.27, y: h * 0.26, ink: 0xEDFF770D)
        bloom(q, at: top, x: w * 0.17, y: h * 0.13, ink: 0xFFFFDA68)
        bloom(q, at: top, x: w * 0.12, y: h * 0.085, ink: 0xFFFFFFFF)
        bloom(q, at: top, x: w * 0.39, y: h * 0.013, ink: 0xFFFFF5B6)

        if let fade = CGGradient(colorsSpace: space, colors: [color(0xFFFFFFFF), color(0x00FFFFFF)] as CFArray,
                                 locations: [0, 1]) {
            q.setBlendMode(.destinationIn)
            q.drawLinearGradient(fade, start: CGPoint(x: 0, y: height * 0.80),
                                 end: CGPoint(x: 0, y: height * 0.98),
                                 options: [.drawsBeforeStartLocation, .drawsAfterEndLocation])
        }
        return q.makeImage()
    }

    private struct Sample {
        let time: Double
        let scene: Double
        let light: Double
    }

    func play(in root: CALayer, screen: CGSize, duration: Double, reduced: Bool, outgoing: Bool) {
        let w = screen.width, h = screen.height, cx = w / 2
        let localHeight = root.bounds.height
        let u = min(w / 1280, h / 720)
        let samples = (0...96).map { frame -> Sample in
            let seconds = duration * Double(frame) / 96
            // Reverse the outgoing trajectory so the files fall onto the desktop.
            let t = outgoing ? 0.6 + seconds * 1.21 : max(0, 6.4 - seconds - max(0, seconds - 3.2))
            let scene = ease(seconds / 0.42) * (1 - ease((seconds - 4.25) / 0.55))
            let light = ease((t - 0.85) / 1.1) * (1 - ease((t - 5.48) / 0.7))
            return Sample(time: t, scene: scene, light: light)
        }

        CATransaction.begin()
        CATransaction.setDisableActions(true)
        defer { CATransaction.commit() }
        if let glow {
            let light = CALayer()
            light.bounds = root.bounds
            light.anchorPoint = CGPoint(x: 0.5, y: 1)
            light.position = CGPoint(x: cx, y: localHeight)
            light.contents = glow
            light.opacity = 0
            root.addSublayer(light)
            animate(light, "opacity", values: samples.map { $0.light * $0.scene }, duration: duration)
            if !reduced {
                let scales = samples.map { sample -> Double in
                    let pulse = (0..<4).reduce(0.0) { sum, index in
                        sum + exp(-pow((sample.time - 3.32 - Double(index) * 0.66) / 0.16, 2))
                    }
                    return 1 + 0.13 * pulse
                }
                animate(light, "transform.scale.y", values: scales, duration: duration)
            }
        }

        if !reduced {
            for i in 0..<12 {
                let spark = CALayer()
                let width = max(1, u * CGFloat(1 + i % 3))
                spark.bounds.size = CGSize(width: width, height: width * 1.6)
                spark.cornerRadius = width / 2
                spark.backgroundColor = color(0xFFFFE4A9)
                spark.opacity = 0
                root.addSublayer(spark)
                let phases = samples.map { (Double(i) * 0.618 + $0.time * 0.19).truncatingRemainder(dividingBy: 1) }
                let positions = phases.map { p in
                    NSValue(point: NSPoint(x: cx + w * CGFloat(sin(Double(i) * 716.1) * 0.30 * pow(1 - p, 1.65)),
                                            y: localHeight - h * CGFloat((1 - p) * 0.49)))
                }
                animate(spark, "position", values: positions, duration: duration)
                let opacity = zip(samples, phases).map { pair in
                    max(0, sin(.pi * pair.1) * 0.48 * pair.0.light * pair.0.scene)
                }
                animate(spark, "opacity", values: opacity, duration: duration)
            }
        }

        let order = [2, 0, 1, 3]
        for (i, image) in Self.tiles.enumerated() {
            let tile = CALayer()
            tile.bounds.size = CGSize(width: u * 96, height: u * 96)
            tile.contents = image
            tile.opacity = 0
            let dx = (CGFloat(i) - 1.5) * 155 * u
            tile.position = CGPoint(x: cx + dx, y: localHeight - h * 0.56)
            root.addSublayer(tile)
            var positions: [NSValue] = []
            var opacity: [Double] = []
            var scales: [Double] = []
            var rotations: [Double] = []
            for sample in samples {
                let t = sample.time
                let appear = ease((t - 0.25 - 0.09 * Double(i)) / 0.58)
                let p = unit((t - 1.85 - Double(order[i]) * 0.66) / 1.52)
                opacity.append(appear * (1 - ease((p - 0.87) / 0.13)) * sample.scene)
                if reduced { continue }
                let fly = pow(p, 2.4)
                let x = cx + dx * CGFloat(1 - ease(pow(p, 1.7)))
                let drift = u * CGFloat(sin(t * 2.7 + Double(i)) * 5 + 32 * (1 - appear) + 18 * sin(.pi * p))
                let y = h * 0.56 + drift - h * CGFloat(0.59 * fly)
                positions.append(NSValue(point: NSPoint(x: x, y: localHeight - y)))
                scales.append((0.78 + 0.22 * appear) * (1 - 0.83 * fly))
                rotations.append(-(Double(i) - 1.5) * (3 + 12 * sin(p * .pi)) * .pi / 180)
            }
            animate(tile, "opacity", values: opacity, duration: duration)
            if !reduced {
                animate(tile, "position", values: positions, duration: duration)
                animate(tile, "transform.scale", values: scales, duration: duration)
                animate(tile, "transform.rotation.z", values: rotations, duration: duration)
            }
        }
    }

    private func animate(_ layer: CALayer, _ key: String, values: [Any], duration: Double) {
        let animation = CAKeyframeAnimation(keyPath: key)
        animation.values = values
        animation.duration = duration
        animation.calculationMode = .linear
        layer.add(animation, forKey: key)
    }
}
