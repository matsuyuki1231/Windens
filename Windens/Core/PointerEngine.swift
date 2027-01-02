import CoreGraphics
import Foundation

/// カーソルが Mac と Windows のどちらにあるかを決める。OS の API には触れず、移動量だけから計算する。
nonisolated struct PointerEngine: Sendable {
    enum Result: Equatable {
        case none
        /// Windows に入った。値は Windows のピクセル座標。
        case enter(CGPoint)
        case move(CGPoint)
        /// Mac に戻った。値は Mac の座標。
        case leave(CGPoint)
    }

    private enum Edge: CaseIterable { case up, down, left, right }

    var layout: DisplayLayout? {
        didSet {
            guard let layout, let position = remotePosition, !layout.monitors.isEmpty else { return }
            remotePosition = Self.nearest(to: position, in: layout.monitors)
        }
    }
    /// 端で何ポイント分押し込んだら隣へ移るか。
    var pushThreshold = 40.0
    var speed = 1.0
    /// サブモニターの表示中。端に押し込んでも Mac に戻らない。
    var isCaptive = false

    private(set) var remotePosition: CGPoint?
    private var pushed = 0.0
    private var lastPush = -Double.infinity

    var isRemote: Bool { remotePosition != nil }

    mutating func reset() {
        remotePosition = nil
        pushed = 0
    }

    /// 端を通らずに Windows へ入る。モニターの外を指していれば、最も近い位置に直す。
    mutating func enter(at pixel: CGPoint) -> CGPoint? {
        guard let layout, !layout.monitors.isEmpty else { return nil }
        pushed = 0
        let position = Self.nearest(to: pixel, in: layout.monitors)
        remotePosition = position
        return CGPoint(x: position.x.rounded(.down), y: position.y.rounded(.down))
    }

    mutating func localMove(at location: CGPoint, delta: CGVector, buttonsDown: Bool, time: TimeInterval) -> Result {
        guard let layout, !buttonsDown, let screen = layout.macScreens.first(where: { $0.insetBy(dx: -1, dy: -1).contains(location) }) else {
            pushed = 0
            return .none
        }
        for (edge, amount) in Self.edges(toward: delta) {
            let gap = switch edge {
            case .up: location.y - screen.minY
            case .down: screen.maxY - location.y
            case .left: location.x - screen.minX
            case .right: screen.maxX - location.x
            }
            guard gap <= 1.5 else { continue }
            let probe = Self.probe(beyond: edge, of: screen, from: location)
            guard layout.macScreen(at: probe) == nil, let monitor = layout.monitor(atMac: probe) else { continue }
            guard push(amount, time: time) else { return .none }
            let position = Self.clamp(layout.pixel(fromMac: probe), to: monitor)
            remotePosition = position
            return .enter(Self.rounded(position, in: monitor))
        }
        pushed = 0
        return .none
    }

    mutating func remoteMove(delta: CGVector, buttonsDown: Bool, time: TimeInterval) -> Result {
        guard let layout, let start = remotePosition,
              var current = layout.monitors.first(where: { $0.frame.contains(start) }) ?? layout.monitors.first else { return .none }
        var position = Self.clamp(start, to: current)
        let move = CGVector(dx: delta.dx * speed / layout.scale, dy: delta.dy * speed / layout.scale)

        // 速い動きで隣のモニターを飛び越えないよう、細かく分けて進める
        let steps = max(1, Int((hypot(move.dx, move.dy) / 32).rounded(.up)))
        var blocked = CGVector.zero
        for _ in 0..<steps {
            let target = CGPoint(x: position.x + move.dx / Double(steps), y: position.y + move.dy / Double(steps))
            if let next = layout.monitors.first(where: { $0.frame.contains(target) }) {
                current = next
                position = target
            } else {
                let stopped = Self.clamp(target, to: current)
                blocked.dx += target.x - stopped.x
                blocked.dy += target.y - stopped.y
                position = stopped
            }
        }
        remotePosition = position

        if !buttonsDown, !isCaptive {
            let rect = layout.macRect(of: current)
            for (edge, amount) in Self.edges(toward: blocked) {
                let probe = Self.probe(beyond: edge, of: rect, from: layout.macPoint(fromPixel: position))
                guard let screen = layout.macScreen(at: probe) else { continue }
                if push(amount * layout.scale, time: time) {
                    remotePosition = nil
                    return .leave(CGPoint(x: min(max(probe.x, screen.minX + 1), screen.maxX - 2),
                                          y: min(max(probe.y, screen.minY + 1), screen.maxY - 2)))
                }
                return .move(Self.rounded(position, in: current))
            }
        }
        pushed = 0
        return .move(Self.rounded(position, in: current))
    }

    /// 押し込み量をためる。しばらく間が空いたら数え直す。
    private mutating func push(_ amount: Double, time: TimeInterval) -> Bool {
        if time - lastPush > 0.4 { pushed = 0 }
        lastPush = time
        pushed += amount
        guard pushed >= pushThreshold else { return false }
        pushed = 0
        return true
    }

    private static func edges(toward v: CGVector) -> [(Edge, Double)] {
        var result: [(Edge, Double)] = []
        if v.dy != 0 { result.append((v.dy < 0 ? .up : .down, abs(v.dy))) }
        if v.dx != 0 { result.append((v.dx < 0 ? .left : .right, abs(v.dx))) }
        return result.sorted { $0.1 > $1.1 }
    }

    private static func probe(beyond edge: Edge, of rect: CGRect, from p: CGPoint) -> CGPoint {
        switch edge {
        case .up: CGPoint(x: p.x, y: rect.minY - 2)
        case .down: CGPoint(x: p.x, y: rect.maxY + 2)
        case .left: CGPoint(x: rect.minX - 2, y: p.y)
        case .right: CGPoint(x: rect.maxX + 2, y: p.y)
        }
    }

    private static func clamp(_ p: CGPoint, to monitor: WinMonitor) -> CGPoint {
        let f = monitor.frame
        return CGPoint(x: min(max(p.x, f.minX), f.maxX - 1), y: min(max(p.y, f.minY), f.maxY - 1))
    }

    private static func rounded(_ p: CGPoint, in monitor: WinMonitor) -> CGPoint {
        clamp(CGPoint(x: p.x.rounded(), y: p.y.rounded()), to: monitor)
    }

    private static func nearest(to p: CGPoint, in monitors: [WinMonitor]) -> CGPoint {
        monitors.map { clamp(p, to: $0) }.min { hypot($0.x - p.x, $0.y - p.y) < hypot($1.x - p.x, $1.y - p.y) } ?? p
    }
}
