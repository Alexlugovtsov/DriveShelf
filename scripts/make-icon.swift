import AppKit
let size: CGFloat = 1024
let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: 1024, pixelsHigh: 1024, bitsPerSample: 8, samplesPerPixel: 4,
                           hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)
let ctx = NSGraphicsContext.current!.cgContext
// macOS icon grid: 824pt body centered, corner ~185
let body = CGRect(x: 100, y: 100, width: 824, height: 824)
let path = CGPath(roundedRect: body, cornerWidth: 185, cornerHeight: 185, transform: nil)
ctx.saveGState()
ctx.setShadow(offset: CGSize(width: 0, height: -12), blur: 28, color: NSColor.black.withAlphaComponent(0.35).cgColor)
ctx.addPath(path); ctx.setFillColor(NSColor.black.cgColor); ctx.fillPath()
ctx.restoreGState()
ctx.saveGState(); ctx.addPath(path); ctx.clip()
let bg = CGGradient(colorsSpace: CGColorSpaceCreateDeviceRGB(), colors: [
    NSColor(srgbRed: 0.16, green: 0.20, blue: 0.29, alpha: 1).cgColor,
    NSColor(srgbRed: 0.07, green: 0.08, blue: 0.12, alpha: 1).cgColor] as CFArray, locations: [0, 1])!
ctx.drawLinearGradient(bg, start: CGPoint(x: 0, y: 924), end: CGPoint(x: 0, y: 100), options: [])
// three drive slabs
let fills: [(CGFloat, NSColor)] = [(0.55, .systemBlue), (0.85, .systemOrange), (0.35, .systemBlue)]
for (i, f) in fills.enumerated() {
    let y = 627 - CGFloat(i) * 190
    let slab = CGRect(x: 200, y: y, width: 624, height: 150)
    let sp = CGPath(roundedRect: slab, cornerWidth: 34, cornerHeight: 34, transform: nil)
    let g = CGGradient(colorsSpace: CGColorSpaceCreateDeviceRGB(), colors: [
        NSColor(srgbRed: 0.86, green: 0.88, blue: 0.92, alpha: 1).cgColor,
        NSColor(srgbRed: 0.62, green: 0.65, blue: 0.71, alpha: 1).cgColor] as CFArray, locations: [0, 1])!
    ctx.saveGState(); ctx.addPath(sp); ctx.clip()
    ctx.drawLinearGradient(g, start: CGPoint(x: 0, y: slab.maxY), end: CGPoint(x: 0, y: slab.minY), options: [])
    ctx.restoreGState()
    // status light
    ctx.setFillColor(NSColor(srgbRed: 0.20, green: 0.84, blue: 0.40, alpha: 1).cgColor)
    ctx.fillEllipse(in: CGRect(x: 248, y: y + 55, width: 40, height: 40))
    // fill bar
    let track = CGRect(x: 330, y: y + 60, width: 440, height: 30)
    ctx.addPath(CGPath(roundedRect: track, cornerWidth: 15, cornerHeight: 15, transform: nil))
    ctx.setFillColor(NSColor.black.withAlphaComponent(0.18).cgColor); ctx.fillPath()
    var bar = track; bar.size.width *= f.0
    ctx.addPath(CGPath(roundedRect: bar, cornerWidth: 15, cornerHeight: 15, transform: nil))
    ctx.setFillColor(f.1.cgColor); ctx.fillPath()
}
ctx.restoreGState()
NSGraphicsContext.current?.flushGraphics()
try! rep.representation(using: .png, properties: [:])!.write(to: URL(fileURLWithPath: CommandLine.arguments[1]))
