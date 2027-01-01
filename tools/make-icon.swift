// tools/icon.pngのイラストから、Mac用のAppIcon.appiconsetとWindows用のWindens.icoを書き出す。
// 実行: swift tools/make-icon.swift(リポジトリのルートで)
import AppKit

let space = CGColorSpace(name: CGColorSpace.sRGB)!
let art = NSBitmapImageRep(data: try Data(contentsOf: URL(fileURLWithPath: "tools/icon.png")))!.cgImage!

/// 1024四方、左下原点で描く。
func draw(_ c: CGContext, pixels: Int, mac: Bool) {
    // Macは余白付き(824四方)、Windowsはほぼ全面
    let scale: CGFloat = mac ? 824 / 1024 : 0.97
    c.translateBy(x: 512 * (1 - scale), y: 512 * (1 - scale))
    c.scaleBy(x: scale, y: scale)

    let full = CGRect(x: 0, y: 0, width: 1024, height: 1024)
    let base = CGPath(roundedRect: full, cornerWidth: 230, cornerHeight: 230, transform: nil)
    if mac {
        c.saveGState()
        let unit = CGFloat(pixels) / 1024
        c.setShadow(offset: CGSize(width: 0, height: -10 * unit), blur: 24 * unit, color: CGColor(gray: 0, alpha: 0.3))
        c.addPath(base); c.setFillColor(CGColor(gray: 1, alpha: 1)); c.fillPath()
        c.restoreGState()
    }
    c.addPath(base); c.clip()
    c.setFillColor(CGColor(gray: 1, alpha: 1)); c.fill(full)
    c.interpolationQuality = .high
    c.draw(art, in: full)
}

func png(_ pixels: Int, mac: Bool) -> Data {
    let c = CGContext(data: nil, width: pixels, height: pixels, bitsPerComponent: 8, bytesPerRow: 0, space: space,
                      bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
    let s = CGFloat(pixels) / 1024
    c.scaleBy(x: s, y: s)
    draw(c, pixels: pixels, mac: mac)
    return NSBitmapImageRep(cgImage: c.makeImage()!).representation(using: .png, properties: [:])!
}

let set = URL(fileURLWithPath: "Windens/Assets.xcassets/AppIcon.appiconset")
try FileManager.default.createDirectory(at: set, withIntermediateDirectories: true)
for pixels in [16, 32, 64, 128, 256, 512, 1024] {
    try png(pixels, mac: true).write(to: set.appendingPathComponent("icon_\(pixels).png"))
}
let images = [16, 32, 128, 256, 512].flatMap { size in
    [1, 2].map { ["idiom": "mac", "size": "\(size)x\(size)", "scale": "\($0)x", "filename": "icon_\(size * $0).png"] }
}
try JSONSerialization.data(withJSONObject: ["images": images, "info": ["author": "xcode", "version": 1]], options: [.prettyPrinted, .sortedKeys])
    .write(to: set.appendingPathComponent("Contents.json"))

// ICO: ヘッダー、各サイズの目次、PNG本体の順
let sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
let bodies = sizes.map { png($0, mac: false) }
var ico = Data()
func put<T: FixedWidthInteger>(_ value: T) { withUnsafeBytes(of: value.littleEndian) { ico.append(contentsOf: $0) } }
put(UInt16(0)); put(UInt16(1)); put(UInt16(sizes.count))
var offset = 6 + 16 * sizes.count
for (size, body) in zip(sizes, bodies) {
    put(UInt8(size & 255)); put(UInt8(size & 255)); put(UInt16(0)) // 256は0と書く
    put(UInt16(1)); put(UInt16(32)); put(UInt32(body.count)); put(UInt32(offset))
    offset += body.count
}
bodies.forEach { ico.append($0) }
try ico.write(to: URL(fileURLWithPath: "windows/Windens.App/Windens.ico"))
