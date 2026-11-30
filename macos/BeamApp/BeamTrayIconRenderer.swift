import AppKit
import CoreGraphics
import Foundation

// MARK: - 1:1 Shared Menu Bar / System Tray Icon Renderer (Matches Windows TrayIconRenderer.cs)
//
// Shared 0..32 top-down coordinate space identical across macOS (CoreGraphics) and Windows (GDI+):
//   - Beam mode:       horizontal Sonos Beam soundbar pill + 3 acoustic dots
//   - Headphones mode: over-ear headphones headband arc + earcups
//   - Speakers mode:   speaker cone polygon + 2 sound wave arcs
//   - Bottom live volume micro-bar reflecting the active output's volume
//   - Top-right emerald live-mix dot when Peer or Android/Pixel audio is active

enum BeamTrayOutputKind: String {
    case beam
    case headphones
    case speakers
}

enum BeamTrayIconRenderer {
    static func renderImage(
        pointSize: CGFloat = 18.0,
        scale: CGFloat = 2.0,
        outputKind: BeamTrayOutputKind,
        online: Bool,
        muted: Bool,
        pushActive: Bool,
        mixActive: Bool,
        volume: Int
    ) -> NSImage {
        let px = max(16, Int((pointSize * scale).rounded()))
        guard let rep = NSBitmapImageRep(
            bitmapDataPlanes: nil,
            pixelsWide: px,
            pixelsHigh: px,
            bitsPerSample: 8,
            samplesPerPixel: 4,
            hasAlpha: true,
            isPlanar: false,
            colorSpaceName: .deviceRGB,
            bytesPerRow: 0,
            bitsPerPixel: 0
        ) else {
            return NSImage(size: NSSize(width: pointSize, height: pointSize))
        }

        // Keep rep.size == pixel dimensions during CoreGraphics drawing so CTM is 1:1 pixels,
        // then assign logical pointSize afterward for crisp @2x Retina rendering!
        NSGraphicsContext.saveGraphicsState()
        if let ctx = NSGraphicsContext(bitmapImageRep: rep) {
            NSGraphicsContext.current = ctx
            let cg = ctx.cgContext
            cg.setAllowsAntialiasing(true)
            cg.setShouldAntialias(true)
            cg.interpolationQuality = .high

            // Flip Y so coordinate space is top-down 0..32 (identical to GDI+ TrayIconRenderer.cs)
            let s = CGFloat(px) / 32.0
            cg.translateBy(x: 0, y: CGFloat(px))
            cg.scaleBy(x: s, y: -s)

            drawIcon(
                in: cg,
                outputKind: outputKind,
                online: online,
                muted: muted,
                pushActive: pushActive,
                mixActive: mixActive,
                volume: volume
            )
        }
        NSGraphicsContext.restoreGraphicsState()

        rep.size = NSSize(width: pointSize, height: pointSize)
        let img = NSImage(size: NSSize(width: pointSize, height: pointSize))
        img.addRepresentation(rep)
        img.isTemplate = false
        return img
    }

    static func savePreviewIcons(to dir: String) {
        try? FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)
        let samples: [(String, BeamTrayOutputKind, Bool, Bool, Bool, Bool, Int)] = [
            ("mac_icon_beam.png", .beam, true, false, false, false, 60),
            ("mac_icon_headphones_mix.png", .headphones, true, false, false, true, 40),
            ("mac_icon_headphones_muted.png", .headphones, true, true, false, true, 40),
            ("mac_icon_speakers.png", .speakers, true, false, false, false, 70),
        ]
        for s in samples {
            let img = renderImage(
                pointSize: 32,
                scale: 2,
                outputKind: s.1,
                online: s.2,
                muted: s.3,
                pushActive: s.4,
                mixActive: s.5,
                volume: s.6
            )
            if let rep = img.representations.first as? NSBitmapImageRep,
               let png = rep.representation(using: .png, properties: [:]) {
                try? png.write(to: URL(fileURLWithPath: (dir as NSString).appendingPathComponent(s.0)))
            }
        }
    }

    private static func rgba(_ r: CGFloat, _ g: CGFloat, _ b: CGFloat, _ a: CGFloat = 1.0) -> CGColor {
        CGColor(colorSpace: CGColorSpaceCreateDeviceRGB(), components: [r / 255.0, g / 255.0, b / 255.0, a])!
    }

    private static func drawIcon(
        in cg: CGContext,
        outputKind: BeamTrayOutputKind,
        online: Bool,
        muted: Bool,
        pushActive: Bool,
        mixActive: Bool,
        volume: Int
    ) {
        let effectiveOnline = (outputKind != .beam) || online
        let accent: CGColor
        if !effectiveOnline {
            accent = rgba(185, 190, 200)
        } else if muted {
            accent = rgba(255, 95, 95)
        } else if outputKind == .beam && pushActive {
            accent = rgba(56, 217, 245)
        } else {
            accent = rgba(96, 205, 255)
        }

        let darkFill = rgba(20, 25, 34, effectiveOnline ? (245.0 / 255.0) : (205.0 / 255.0))

        switch outputKind {
        case .headphones:
            drawHeadphonesGlyph(in: cg, accent: accent, darkFill: darkFill, muted: muted)
        case .speakers:
            drawSpeakersGlyph(in: cg, accent: accent, darkFill: darkFill, muted: muted)
        case .beam:
            drawBeamPillGlyph(in: cg, accent: accent, darkFill: darkFill, online: effectiveOnline, muted: muted)
        }

        // Bottom live volume micro-bar (exact match to Windows TrayIconRenderer.cs)
        if effectiveOnline {
            cg.setLineCap(.round)
            cg.setLineWidth(2.7)
            cg.setStrokeColor(rgba(255, 255, 255, 105.0 / 255.0))
            cg.move(to: CGPoint(x: 4.5, y: 27.5))
            cg.addLine(to: CGPoint(x: 27.5, y: 27.5))
            cg.strokePath()

            if !muted && volume > 0 {
                let fillW = CGFloat(max(0, min(100, volume))) / 100.0 * 23.0
                cg.setStrokeColor(accent)
                cg.move(to: CGPoint(x: 4.5, y: 27.5))
                cg.addLine(to: CGPoint(x: 4.5 + fillW, y: 27.5))
                cg.strokePath()
            }
        }

        // Top-right emerald live-mix dot when Peer or Pixel audio is active
        if mixActive {
            cg.setFillColor(rgba(16, 20, 28, 240.0 / 255.0))
            cg.fillEllipse(in: CGRect(x: 22.0, y: 0.8, width: 9.0, height: 9.0))
            cg.setFillColor(rgba(76, 223, 122))
            cg.fillEllipse(in: CGRect(x: 23.4, y: 2.2, width: 6.2, height: 6.2))
        }
    }

    private static func drawBeamPillGlyph(in cg: CGContext, accent: CGColor, darkFill: CGColor, online: Bool, muted: Bool) {
        let rect = CGRect(x: 1.5, y: 6.5, width: 29.0, height: 14.0)
        let pill = CGPath(roundedRect: rect, cornerWidth: 7.0, cornerHeight: 7.0, transform: nil)
        cg.setFillColor(darkFill)
        cg.addPath(pill)
        cg.fillPath()

        cg.setStrokeColor(accent)
        cg.setLineWidth(2.6)
        cg.addPath(pill)
        cg.strokePath()

        if muted && online {
            cg.setStrokeColor(accent)
            cg.setLineWidth(2.7)
            cg.setLineCap(.round)
            cg.move(to: CGPoint(x: 7.0, y: 3.8))
            cg.addLine(to: CGPoint(x: 25.0, y: 22.8))
            cg.strokePath()
        } else {
            cg.setFillColor(rgba(255, 255, 255))
            for x in [9.5, 16.0, 22.5] as [CGFloat] {
                cg.fillEllipse(in: CGRect(x: x - 1.9, y: 13.5 - 1.9, width: 3.8, height: 3.8))
            }
        }
    }

    private static func drawHeadphonesGlyph(in cg: CGContext, accent: CGColor, darkFill: CGColor, muted: Bool) {
        // Headband arc (top semicircle in flipped top-down coords: angle pi -> 0 counter-clockwise goes upward!)
        cg.setStrokeColor(accent)
        cg.setLineWidth(2.6)
        cg.setLineCap(.round)
        cg.addArc(center: CGPoint(x: 16.0, y: 13.4), radius: 9.8, startAngle: .pi, endAngle: 0, clockwise: false)
        cg.strokePath()

        // Left & right earcups
        let leftCup = CGPath(roundedRect: CGRect(x: 4.4, y: 12.2, width: 5.6, height: 10.2), cornerWidth: 2.7, cornerHeight: 2.7, transform: nil)
        let rightCup = CGPath(roundedRect: CGRect(x: 22.0, y: 12.2, width: 5.6, height: 10.2), cornerWidth: 2.7, cornerHeight: 2.7, transform: nil)

        cg.setFillColor(darkFill)
        cg.addPath(leftCup)
        cg.fillPath()
        cg.addPath(rightCup)
        cg.fillPath()

        cg.setStrokeColor(accent)
        cg.setLineWidth(2.2)
        cg.addPath(leftCup)
        cg.strokePath()
        cg.addPath(rightCup)
        cg.strokePath()

        if muted {
            cg.setStrokeColor(accent)
            cg.setLineWidth(2.7)
            cg.setLineCap(.round)
            cg.move(to: CGPoint(x: 6.5, y: 4.0))
            cg.addLine(to: CGPoint(x: 25.5, y: 22.8))
            cg.strokePath()
        }
    }

    private static func drawSpeakersGlyph(in cg: CGContext, accent: CGColor, darkFill: CGColor, muted: Bool) {
        let pts: [CGPoint] = [
            CGPoint(x: 4.5, y: 10.5),
            CGPoint(x: 9.5, y: 10.5),
            CGPoint(x: 15.2, y: 5.8),
            CGPoint(x: 15.2, y: 21.2),
            CGPoint(x: 9.5, y: 16.5),
            CGPoint(x: 4.5, y: 16.5),
        ]
        cg.beginPath()
        cg.addLines(between: pts)
        cg.closePath()
        cg.setFillColor(darkFill)
        cg.fillPath()

        cg.beginPath()
        cg.addLines(between: pts)
        cg.closePath()
        cg.setStrokeColor(accent)
        cg.setLineWidth(2.3)
        cg.setLineJoin(.round)
        cg.strokePath()

        if muted {
            cg.setStrokeColor(accent)
            cg.setLineWidth(2.5)
            cg.setLineCap(.round)
            cg.move(to: CGPoint(x: 19.5, y: 9.5))
            cg.addLine(to: CGPoint(x: 26.5, y: 17.5))
            cg.move(to: CGPoint(x: 26.5, y: 9.5))
            cg.addLine(to: CGPoint(x: 19.5, y: 17.5))
            cg.strokePath()
        } else {
            cg.setStrokeColor(accent)
            cg.setLineWidth(2.2)
            cg.setLineCap(.round)
            // Inner & outer circular acoustic wave arcs matching Windows GDI+ 1:1
            cg.addArc(center: CGPoint(x: 18.6, y: 13.5), radius: 4.5, startAngle: -50.0 * .pi / 180.0, endAngle: 50.0 * .pi / 180.0, clockwise: false)
            cg.strokePath()
            cg.addArc(center: CGPoint(x: 20.6, y: 13.5), radius: 7.2, startAngle: -52.0 * .pi / 180.0, endAngle: 52.0 * .pi / 180.0, clockwise: false)
            cg.strokePath()
        }
    }
}
