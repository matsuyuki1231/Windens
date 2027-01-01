import CoreGraphics
import Foundation

/// Mac の画面と、その周りに置いた Windows のモニター群との位置関係。
/// 座標は Mac のグローバル座標(ポイント、左上原点)で、Windows のモニター群は内部の並びを保ったまま 1 つのまとまりとして動く。
nonisolated struct DisplayLayout: Equatable, Sendable {
    var macScreens: [CGRect]
    var monitors: [WinMonitor]
    /// Windows のモニター群を囲む矩形の左上が来る位置。
    var origin: CGPoint
    /// Windows の 1 ピクセルを Mac の何ポイントとして扱うか。
    var scale: Double

    private var pixelBounds: CGRect { monitors.map(\.frame).union }

    func macRect(of monitor: WinMonitor) -> CGRect {
        let bounds = pixelBounds, f = monitor.frame
        return CGRect(x: origin.x + (f.minX - bounds.minX) * scale, y: origin.y + (f.minY - bounds.minY) * scale,
                      width: f.width * scale, height: f.height * scale)
    }

    func macPoint(fromPixel p: CGPoint) -> CGPoint {
        let bounds = pixelBounds
        return CGPoint(x: origin.x + (p.x - bounds.minX) * scale, y: origin.y + (p.y - bounds.minY) * scale)
    }

    func pixel(fromMac p: CGPoint) -> CGPoint {
        let bounds = pixelBounds
        return CGPoint(x: (p.x - origin.x) / scale + bounds.minX, y: (p.y - origin.y) / scale + bounds.minY)
    }

    func monitor(atMac p: CGPoint) -> WinMonitor? { monitors.first { macRect(of: $0).contains(p) } }
    func macScreen(at p: CGPoint) -> CGRect? { macScreens.first { $0.contains(p) } }

    /// 主モニターの拡大率に合わせた初期値。実際の画面の大きさの比に近くなる。
    static func defaultScale(for monitors: [WinMonitor]) -> Double {
        let primary = monitors.first(where: \.primary) ?? monitors.first
        return 1 / max(primary?.scale ?? 1, 0.5)
    }

    enum Side: String, CaseIterable, Identifiable, Sendable {
        case above, below, left, right
        var id: Self { self }
        var title: String {
            switch self {
            case .above: "上"
            case .below: "下"
            case .left: "左"
            case .right: "右"
            }
        }
    }

    /// Mac のメイン画面の隣に、主モニターの中央を合わせて置く。
    func placed(_ side: Side) -> DisplayLayout {
        guard let main = macScreens.first, let primary = monitors.first(where: \.primary) ?? monitors.first else { return self }
        var result = self
        let rect = macRect(of: primary)
        switch side {
        case .above, .below:
            result.origin.x += main.midX - rect.midX
            result.origin.y += side == .above ? main.minY - rect.maxY : main.maxY - rect.minY
        case .left, .right:
            result.origin.x += side == .left ? main.minX - rect.maxX : main.maxX - rect.minX
            result.origin.y += main.midY - rect.midY
        }
        return result.snapped()
    }

    /// 画面同士が重ならず、どこか 1 辺で接する最も近い位置へ寄せる。
    func snapped() -> DisplayLayout {
        guard !macScreens.isEmpty, !monitors.isEmpty else { return self }
        let rects = monitors.map(macRect)
        var best: (distance: Double, offset: CGVector)?

        func consider(_ dx: Double, _ dy: Double) {
            let distance = hypot(dx, dy)
            if let best, best.distance <= distance { return }
            let overlaps = rects.contains { rect in
                let moved = rect.offsetBy(dx: dx, dy: dy)
                return macScreens.contains {
                    let i = $0.intersection(moved)
                    return !i.isNull && i.width > 0.01 && i.height > 0.01
                }
            }
            if !overlaps { best = (distance, CGVector(dx: dx, dy: dy)) }
        }
        /// 接する辺を最低限確保するための、辺に沿った移動量。
        func slide(_ a: ClosedRange<Double>, onto b: ClosedRange<Double>) -> Double {
            let need = min(80, a.upperBound - a.lowerBound, b.upperBound - b.lowerBound)
            if a.upperBound < b.lowerBound + need { return b.lowerBound + need - a.upperBound }
            if a.lowerBound > b.upperBound - need { return b.upperBound - need - a.lowerBound }
            return 0
        }

        for mac in macScreens {
            for win in rects {
                let dx = slide(win.minX...win.maxX, onto: mac.minX...mac.maxX)
                let dy = slide(win.minY...win.maxY, onto: mac.minY...mac.maxY)
                consider(dx, mac.minY - win.maxY)
                consider(dx, mac.maxY - win.minY)
                consider(mac.minX - win.maxX, dy)
                consider(mac.maxX - win.minX, dy)
            }
        }
        guard let best else { return self }
        var result = self
        result.origin.x += best.offset.dx
        result.origin.y += best.offset.dy
        return result
    }
}

nonisolated extension Array where Element == CGRect {
    var union: CGRect { dropFirst().reduce(first ?? .zero) { $0.union($1) } }
}
