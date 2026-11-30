#!/usr/bin/env swift

import CoreGraphics
import Foundation
import ImageIO
import UniformTypeIdentifiers

// MARK: - CLI Argument Parsing

struct CLIOptions {
    var icnsOut: String = "Resources/AppIcon.icns"
    var pngOut: String? = nil
    var pngSize: Int = 512
    var skipIcns: Bool = false
}

func printUsage() {
    let usage = """
    Usage: swift scripts/generate-app-icon.swift [options]

    Options:
      --icns-out <path>   Output .icns path (default: Resources/AppIcon.icns)
      --png-out <path>    Optional standalone PNG output path
      --png-size <px>     Pixel size for --png-out (default: 512)
      --no-icns           Skip .icns generation (only write --png-out)
      -h, --help          Show this help text
    """
    print(usage)
}

func parseArgs() -> CLIOptions {
    var options = CLIOptions()
    let args = Array(CommandLine.arguments.dropFirst())
    var index = 0
    while index < args.count {
        let arg = args[index]
        switch arg {
        case "--icns-out":
            index += 1
            guard index < args.count else {
                fputs("Error: --icns-out requires a path\n", stderr)
                exit(1)
            }
            options.icnsOut = args[index]
        case "--png-out":
            index += 1
            guard index < args.count else {
                fputs("Error: --png-out requires a path\n", stderr)
                exit(1)
            }
            options.pngOut = args[index]
        case "--png-size":
            index += 1
            guard index < args.count, let size = Int(args[index]), size >= 16, size <= 4096 else {
                fputs("Error: --png-size requires an integer between 16 and 4096\n", stderr)
                exit(1)
            }
            options.pngSize = size
        case "--no-icns":
            options.skipIcns = true
        case "-h", "--help":
            printUsage()
            exit(0)
        default:
            fputs("Error: Unknown argument '\(arg)'\n", stderr)
            printUsage()
            exit(1)
        }
        index += 1
    }
    return options
}

// MARK: - Squircle Path

/// Builds a smooth continuous macOS-style squircle (superellipse n ≈ 5.4) inside `rect`.
func makeSquirclePath(in rect: CGRect, samples: Int = 320) -> CGPath {
    let path = CGMutablePath()
    let cx = rect.midX
    let cy = rect.midY
    let rx = rect.width * 0.5
    let ry = rect.height * 0.5
    let exponent: CGFloat = 2.0 / 5.4

    for i in 0...samples {
        let theta = (CGFloat(i) / CGFloat(samples)) * (.pi * 2.0)
        let cosT = cos(theta)
        let sinT = sin(theta)
        let x = cx + (cosT >= 0 ? 1 : -1) * pow(abs(cosT), exponent) * rx
        let y = cy + (sinT >= 0 ? 1 : -1) * pow(abs(sinT), exponent) * ry
        if i == 0 {
            path.move(to: CGPoint(x: x, y: y))
        } else {
            path.addLine(to: CGPoint(x: x, y: y))
        }
    }
    path.closeSubpath()
    return path
}

func makeColor(_ r: CGFloat, _ g: CGFloat, _ b: CGFloat, _ a: CGFloat = 1.0, space: CGColorSpace) -> CGColor {
    CGColor(colorSpace: space, components: [r, g, b, a])!
}

// MARK: - Icon Renderer

func renderIcon(pixelSize: Int) -> CGImage {
    let size = CGFloat(pixelSize)
    let colorSpace = CGColorSpace(name: CGColorSpace.sRGB)!
    let bitmapInfo = CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedLast.rawValue)

    guard let ctx = CGContext(
        data: nil,
        width: pixelSize,
        height: pixelSize,
        bitsPerComponent: 8,
        bytesPerRow: 0,
        space: colorSpace,
        bitmapInfo: bitmapInfo.rawValue
    ) else {
        fputs("Error: Failed to allocate CGContext for size \(pixelSize)\n", stderr)
        exit(1)
    }

    ctx.setAllowsAntialiasing(true)
    ctx.setShouldAntialias(true)
    ctx.interpolationQuality = .high

    // Clear transparent canvas
    ctx.clear(CGRect(x: 0, y: 0, width: size, height: size))

    // macOS standard icon grid: ~82.4% squircle centered in canvas
    let inset = size * 0.088
    let iconRect = CGRect(x: inset, y: inset, width: size - inset * 2.0, height: size - inset * 2.0)
    let squircle = makeSquirclePath(in: iconRect)

    // 1. Soft macOS elevation drop shadow behind squircle
    ctx.saveGState()
    ctx.setShadow(
        offset: CGSize(width: 0, height: -size * 0.016),
        blur: size * 0.032,
        color: makeColor(0, 0, 0, 0.45, space: colorSpace)
    )
    ctx.addPath(squircle)
    ctx.setFillColor(makeColor(0.05, 0.07, 0.10, 1.0, space: colorSpace))
    ctx.fillPath()
    ctx.restoreGState()

    // 2. Clip to squircle for all interior layers
    ctx.saveGState()
    ctx.addPath(squircle)
    ctx.clip()

    // 2a. Deep obsidian dark-glass base gradient (top-to-bottom in CoreGraphics bottom-up coords)
    let bgColors = [
        makeColor(0.118, 0.149, 0.196, 1.0, space: colorSpace), // #1E2632 top slate-obsidian
        makeColor(0.059, 0.078, 0.110, 1.0, space: colorSpace), // #0F141C mid obsidian
        makeColor(0.031, 0.043, 0.063, 1.0, space: colorSpace), // #080B10 deep void
    ] as CFArray
    let bgLocations: [CGFloat] = [0.0, 0.52, 1.0]
    if let bgGradient = CGGradient(colorsSpace: colorSpace, colors: bgColors, locations: bgLocations) {
        ctx.drawLinearGradient(
            bgGradient,
            start: CGPoint(x: iconRect.midX, y: iconRect.maxY),
            end: CGPoint(x: iconRect.midX, y: iconRect.minY),
            options: [.drawsBeforeStartLocation, .drawsAfterEndLocation]
        )
    }

    // 2b. Ambient internal emerald/teal glass glow
    let auraCenter = CGPoint(x: iconRect.midX - iconRect.width * 0.04, y: iconRect.midY + iconRect.height * 0.04)
    let auraColors = [
        makeColor(0.082, 0.780, 0.569, 0.26, space: colorSpace), // #15C791
        makeColor(0.047, 0.560, 0.540, 0.12, space: colorSpace), // #0C8F8A
        makeColor(0.031, 0.043, 0.063, 0.00, space: colorSpace),
    ] as CFArray
    if let auraGradient = CGGradient(colorsSpace: colorSpace, colors: auraColors, locations: [0.0, 0.45, 1.0]) {
        ctx.drawRadialGradient(
            auraGradient,
            startCenter: auraCenter,
            startRadius: 0,
            endCenter: auraCenter,
            endRadius: iconRect.width * 0.58,
            options: [.drawsAfterEndLocation]
        )
    }

    // 2c. Secondary subtle cyan bottom-right reflection
    let accentCenter = CGPoint(x: iconRect.maxX - iconRect.width * 0.16, y: iconRect.minY + iconRect.height * 0.18)
    let accentColors = [
        makeColor(0.055, 0.647, 0.780, 0.16, space: colorSpace),
        makeColor(0.055, 0.647, 0.780, 0.00, space: colorSpace),
    ] as CFArray
    if let accentGradient = CGGradient(colorsSpace: colorSpace, colors: accentColors, locations: [0.0, 1.0]) {
        ctx.drawRadialGradient(
            accentGradient,
            startCenter: accentCenter,
            startRadius: 0,
            endCenter: accentCenter,
            endRadius: iconRect.width * 0.42,
            options: [.drawsAfterEndLocation]
        )
    }

    // 2d. Soft top glass specular illumination (no hard cutoff edge)
    let topGlowCenter = CGPoint(x: iconRect.midX, y: iconRect.maxY + iconRect.height * 0.08)
    let sheenColors = [
        makeColor(1.0, 1.0, 1.0, 0.13, space: colorSpace),
        makeColor(0.85, 0.98, 0.95, 0.04, space: colorSpace),
        makeColor(1.0, 1.0, 1.0, 0.00, space: colorSpace),
    ] as CFArray
    if let sheenGradient = CGGradient(colorsSpace: colorSpace, colors: sheenColors, locations: [0.0, 0.45, 1.0]) {
        ctx.drawRadialGradient(
            sheenGradient,
            startCenter: topGlowCenter,
            startRadius: 0,
            endCenter: topGlowCenter,
            endRadius: iconRect.width * 0.62,
            options: []
        )
    }

    // 3. Concentric Acoustic Cue Emblem
    let center = CGPoint(x: iconRect.midX, y: iconRect.midY)
    let unit = iconRect.width

    // 3a. Outer subtle concentric acoustic halo ring (faint emerald-teal)
    if pixelSize >= 32 {
        ctx.saveGState()
        let outerRadius = unit * 0.375
        let outerArc = CGMutablePath()
        outerArc.addArc(
            center: center,
            radius: outerRadius,
            startAngle: 0.72,
            endAngle: (.pi * 2.0) - 0.72,
            clockwise: false
        )
        ctx.addPath(outerArc)
        ctx.setLineWidth(max(1.2, unit * 0.018))
        ctx.setLineCap(.round)
        ctx.setStrokeColor(makeColor(0.204, 0.827, 0.600, 0.24, space: colorSpace))
        ctx.strokePath()
        ctx.restoreGState()
    }

    // 3b. Primary glowing "C" concentric cue ring
    let primaryRadius = unit * 0.285
    let primaryStrokeWidth = pixelSize <= 32 ? unit * 0.072 : unit * 0.060
    let arcOpening: CGFloat = 0.74 // ~42 degrees above and below +X axis
    let cueArc = CGMutablePath()
    cueArc.addArc(
        center: center,
        radius: primaryRadius,
        startAngle: arcOpening,
        endAngle: (.pi * 2.0) - arcOpening,
        clockwise: false
    )
    let strokedCueArc = cueArc.copy(
        strokingWithWidth: primaryStrokeWidth,
        lineCap: .round,
        lineJoin: .round,
        miterLimit: 4
    )

    // Soft emerald outer bloom for primary arc
    ctx.saveGState()
    ctx.setShadow(
        offset: .zero,
        blur: unit * 0.065,
        color: makeColor(0.110, 0.840, 0.590, 0.52, space: colorSpace)
    )
    ctx.addPath(strokedCueArc)
    ctx.setFillColor(makeColor(0.12, 0.78, 0.58, 0.9, space: colorSpace))
    ctx.fillPath()
    ctx.restoreGState()

    // Luminous emerald -> teal gradient fill for primary arc
    ctx.saveGState()
    ctx.addPath(strokedCueArc)
    ctx.clip()
    let emblemColors = [
        makeColor(0.431, 0.961, 0.753, 1.0, space: colorSpace), // #6EF5C0 bright mint-emerald
        makeColor(0.094, 0.784, 0.553, 1.0, space: colorSpace), // #18C88D emerald
        makeColor(0.055, 0.659, 0.737, 1.0, space: colorSpace), // #0EA8BC teal-cyan
    ] as CFArray
    if let emblemGradient = CGGradient(colorsSpace: colorSpace, colors: emblemColors, locations: [0.0, 0.52, 1.0]) {
        ctx.drawLinearGradient(
            emblemGradient,
            start: CGPoint(x: center.x - primaryRadius, y: center.y + primaryRadius),
            end: CGPoint(x: center.x + primaryRadius, y: center.y - primaryRadius),
            options: [.drawsBeforeStartLocation, .drawsAfterEndLocation]
        )
    }
    ctx.restoreGState()

    // 3c. Central 3-bar crisp rounded live waveform inside the C arc
    // Shifted slightly left by 0.015*unit for optical centering inside the open C
    let waveCenterX = center.x - unit * 0.012
    let barWidth = pixelSize <= 32 ? unit * 0.066 : unit * 0.056
    let barSpacing = unit * 0.106
    let barSpecs: [(offset: CGFloat, height: CGFloat)] = [
        (-barSpacing, unit * 0.155),
        (0.0, unit * 0.275),
        (barSpacing, unit * 0.195),
    ]

    let waveformPath = CGMutablePath()
    for spec in barSpecs {
        let barRect = CGRect(
            x: waveCenterX + spec.offset - barWidth * 0.5,
            y: center.y - spec.height * 0.5,
            width: barWidth,
            height: spec.height
        )
        waveformPath.addRoundedRect(in: barRect, cornerWidth: barWidth * 0.5, cornerHeight: barWidth * 0.5)
    }

    // Subtle bloom behind waveform bars
    ctx.saveGState()
    ctx.setShadow(
        offset: .zero,
        blur: unit * 0.050,
        color: makeColor(0.320, 0.940, 0.720, 0.55, space: colorSpace)
    )
    ctx.addPath(waveformPath)
    ctx.setFillColor(makeColor(0.45, 0.96, 0.78, 1.0, space: colorSpace))
    ctx.fillPath()
    ctx.restoreGState()

    // Bright mint-white to emerald gradient on waveform bars
    ctx.saveGState()
    ctx.addPath(waveformPath)
    ctx.clip()
    let waveColors = [
        makeColor(0.910, 1.000, 0.965, 1.0, space: colorSpace), // crisp luminous mint-white highlight
        makeColor(0.369, 0.937, 0.725, 1.0, space: colorSpace), // #5EEFB9
        makeColor(0.094, 0.753, 0.620, 1.0, space: colorSpace), // #18C09E
    ] as CFArray
    if let waveGradient = CGGradient(colorsSpace: colorSpace, colors: waveColors, locations: [0.0, 0.45, 1.0]) {
        ctx.drawLinearGradient(
            waveGradient,
            start: CGPoint(x: waveCenterX, y: center.y + unit * 0.15),
            end: CGPoint(x: waveCenterX, y: center.y - unit * 0.15),
            options: [.drawsBeforeStartLocation, .drawsAfterEndLocation]
        )
    }
    ctx.restoreGState()

    // 3d. Luminous cue spark dot nestled in the right opening of the C arc
    let dotRadius = pixelSize <= 32 ? unit * 0.044 : unit * 0.036
    let dotCenter = CGPoint(x: center.x + primaryRadius * 0.96, y: center.y)
    let dotRect = CGRect(
        x: dotCenter.x - dotRadius,
        y: dotCenter.y - dotRadius,
        width: dotRadius * 2.0,
        height: dotRadius * 2.0
    )
    ctx.saveGState()
    ctx.setShadow(
        offset: .zero,
        blur: unit * 0.048,
        color: makeColor(0.240, 0.900, 0.850, 0.75, space: colorSpace)
    )
    ctx.setFillColor(makeColor(0.750, 0.990, 0.945, 1.0, space: colorSpace))
    ctx.fillEllipse(in: dotRect)
    ctx.restoreGState()

    // End squircle interior clip
    ctx.restoreGState()

    // 4. Crisp subtle glass rim highlight around the squircle border
    ctx.saveGState()
    let rimWidth = max(1.0, size * 0.008)
    let rimRect = iconRect.insetBy(dx: rimWidth * 0.5, dy: rimWidth * 0.5)
    let rimPath = makeSquirclePath(in: rimRect)
    let strokedRim = rimPath.copy(
        strokingWithWidth: rimWidth,
        lineCap: .round,
        lineJoin: .round,
        miterLimit: 4
    )
    ctx.addPath(strokedRim)
    ctx.clip()
    let rimColors = [
        makeColor(0.76, 0.98, 0.91, 0.34, space: colorSpace), // subtle mint-white top rim
        makeColor(1.00, 1.00, 1.00, 0.11, space: colorSpace),
        makeColor(0.20, 0.80, 0.65, 0.09, space: colorSpace), // faint teal bottom bounce
    ] as CFArray
    if let rimGradient = CGGradient(colorsSpace: colorSpace, colors: rimColors, locations: [0.0, 0.45, 1.0]) {
        ctx.drawLinearGradient(
            rimGradient,
            start: CGPoint(x: iconRect.midX, y: iconRect.maxY),
            end: CGPoint(x: iconRect.midX, y: iconRect.minY),
            options: []
        )
    }
    ctx.restoreGState()

    guard let image = ctx.makeImage() else {
        fputs("Error: Failed to create CGImage for size \(pixelSize)\n", stderr)
        exit(1)
    }
    return image
}

func writePNG(_ image: CGImage, to url: URL) throws {
    try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
    guard let destination = CGImageDestinationCreateWithURL(
        url as CFURL,
        UTType.png.identifier as CFString,
        1,
        nil
    ) else {
        throw NSError(domain: "CueIconGenerator", code: 1, userInfo: [
            NSLocalizedDescriptionKey: "Could not create PNG destination at \(url.path)"
        ])
    }
    CGImageDestinationAddImage(destination, image, nil)
    guard CGImageDestinationFinalize(destination) else {
        throw NSError(domain: "CueIconGenerator", code: 2, userInfo: [
            NSLocalizedDescriptionKey: "Failed to write PNG at \(url.path)"
        ])
    }
}

// MARK: - Main

let options = parseArgs()
let fileManager = FileManager.default
let cwd = URL(fileURLWithPath: fileManager.currentDirectoryPath)

func resolveURL(_ path: String) -> URL {
    if path.hasPrefix("/") {
        return URL(fileURLWithPath: path)
    }
    return cwd.appendingPathComponent(path)
}

do {
    if let pngOut = options.pngOut {
        let pngURL = resolveURL(pngOut)
        let image = renderIcon(pixelSize: options.pngSize)
        try writePNG(image, to: pngURL)
        print("Generated PNG (\(options.pngSize)x\(options.pngSize)): \(pngURL.path)")
    }

    if !options.skipIcns {
        let tempDir = fileManager.temporaryDirectory.appendingPathComponent("CueIcon-\(UUID().uuidString)")
        let iconsetURL = tempDir.appendingPathComponent("AppIcon.iconset")
        try fileManager.createDirectory(at: iconsetURL, withIntermediateDirectories: true)
        defer { try? fileManager.removeItem(at: tempDir) }

        let iconSlots: [(filename: String, pixels: Int)] = [
            ("icon_16x16.png", 16),
            ("icon_16x16@2x.png", 32),
            ("icon_32x32.png", 32),
            ("icon_32x32@2x.png", 64),
            ("icon_128x128.png", 128),
            ("icon_128x128@2x.png", 256),
            ("icon_256x256.png", 256),
            ("icon_256x256@2x.png", 512),
            ("icon_512x512.png", 512),
            ("icon_512x512@2x.png", 1024),
        ]

        var cache: [Int: CGImage] = [:]
        for slot in iconSlots {
            let image = cache[slot.pixels] ?? {
                let rendered = renderIcon(pixelSize: slot.pixels)
                cache[slot.pixels] = rendered
                return rendered
            }()
            try writePNG(image, to: iconsetURL.appendingPathComponent(slot.filename))
        }

        let icnsURL = resolveURL(options.icnsOut)
        try fileManager.createDirectory(at: icnsURL.deletingLastPathComponent(), withIntermediateDirectories: true)

        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/iconutil")
        process.arguments = ["-c", "icns", iconsetURL.path, "-o", icnsURL.path]
        let stderrPipe = Pipe()
        process.standardError = stderrPipe
        try process.run()
        process.waitUntilExit()

        guard process.terminationStatus == 0 else {
            let errData = stderrPipe.fileHandleForReading.readDataToEndOfFile()
            let errMsg = String(data: errData, encoding: .utf8) ?? "Unknown iconutil error"
            fputs("Error: iconutil failed (\(process.terminationStatus)): \(errMsg)\n", stderr)
            exit(1)
        }

        print("Generated ICNS: \(icnsURL.path)")
    }
} catch {
    fputs("Error: \(error.localizedDescription)\n", stderr)
    exit(1)
}
