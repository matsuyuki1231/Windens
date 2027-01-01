// tools/icon.pngのイラストから、Mac用のAppIcon.iconとWindows用のWindens.icoを書き出す。
// 実行: swift tools/make-icon.swift(リポジトリのルートで)
import AppKit

let space = CGColorSpace(name: CGColorSpace.sRGB)!
let art = NSBitmapImageRep(data: try Data(contentsOf: URL(fileURLWithPath: "tools/icon.png")))!.cgImage!

/// Windows用。1024四方、左下原点で描く。
func draw(_ c: CGContext) {
    let full = CGRect(x: 0, y: 0, width: 1024, height: 1024)
    c.translateBy(x: 512 * 0.03, y: 512 * 0.03)
    c.scaleBy(x: 0.97, y: 0.97)
    c.addPath(CGPath(roundedRect: full, cornerWidth: 230, cornerHeight: 230, transform: nil)); c.clip()
    c.setFillColor(CGColor(gray: 1, alpha: 1)); c.fill(full)
    c.interpolationQuality = .high
    c.draw(art, in: full)
}

func bitmap(_ pixels: Int) -> CGContext {
    CGContext(data: nil, width: pixels, height: pixels, bitsPerComponent: 8, bytesPerRow: 0, space: space,
              bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
}

func png(_ c: CGContext) -> Data {
    NSBitmapImageRep(cgImage: c.makeImage()!).representation(using: .png, properties: [:])!
}

// Mac: 角丸、影、白い背景はmacOSが付けるので、白を透明に置き換えた線だけを渡す。
// (appiconsetだと、縮小されてグレーの台紙に載る)
let line = bitmap(1024)
line.interpolationQuality = .high
line.draw(art, in: CGRect(x: 0, y: 0, width: 1024, height: 1024))
let ink = 128 // 線とみなす濃さ。RGBの最小値がこれ以下なら不透明にする
let bytes = line.data!.assumingMemoryBound(to: UInt8.self)
for y in 0..<1024 {
    for x in 0..<1024 {
        let p = bytes + y * line.bytesPerRow + x * 4
        let alpha = min(255, (255 - Int(min(p[0], p[1], p[2]))) * 255 / (255 - ink))
        for i in 0..<3 { p[i] = UInt8(max(0, Int(p[i]) - (255 - alpha))) } // 混ざった白を引く
        p[3] = UInt8(alpha)
    }
}
let icon = URL(fileURLWithPath: "Windens/AppIcon.icon")
try FileManager.default.createDirectory(at: icon.appendingPathComponent("Assets"), withIntermediateDirectories: true)
try png(line).write(to: icon.appendingPathComponent("Assets/line.png"))
try Data("""
{
  "fill" : { "solid" : "srgb:1.00000,1.00000,1.00000,1.00000" },
  "groups" : [
    {
      "layers" : [ { "glass" : false, "image-name" : "line.png", "name" : "line" } ],
      "shadow" : { "kind" : "none", "opacity" : 0 },
      "translucency" : { "enabled" : false, "value" : 0 }
    }
  ],
  "supported-platforms" : { "squares" : [ "macOS" ] }
}

""".utf8).write(to: icon.appendingPathComponent("icon.json"))

// ICO: ヘッダー、各サイズの目次、PNG本体の順
let sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
let bodies = sizes.map { size in
    let c = bitmap(size)
    c.scaleBy(x: CGFloat(size) / 1024, y: CGFloat(size) / 1024)
    draw(c)
    return png(c)
}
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
