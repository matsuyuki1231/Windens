@preconcurrency import CoreFoundation
import CoreGraphics
import Foundation

/// Mac の入力を横取りし、カーソルが Windows にある間はすべて Windows へ送る。
/// 画面の描画が重くても入力が遅れないよう、専用スレッドで動かす。
nonisolated final class InputCapture: @unchecked Sendable {
    struct Options: Equatable, Sendable {
        var keyMap = KeyMap()
        var pushThreshold = 40.0
        var pointerSpeed = 1.0
        var scrollSpeed = 1.0
        var invertScroll = false
    }

    private let lock = NSRecursiveLock()
    private let onRemoteChange: @Sendable (Bool) -> Void

    // 以下は lock で保護する
    private var engine = PointerEngine()
    private var options = Options()
    private var send: (@Sendable (RemoteInput) -> Void)?
    private var tap: CFMachPort?
    private var runLoop: CFRunLoop?
    private var pressedKeys: [UInt16: WinKey] = [:]
    private var pressedButtons: Set<Int> = []
    private var entryPoint = CGPoint.zero
    private var parkPoint = CGPoint.zero
    private var warp: (jump: CGVector, time: TimeInterval)?
    private var scrollRemainder = CGVector.zero

    init(onRemoteChange: @escaping @Sendable (Bool) -> Void) {
        self.onRemoteChange = onRemoteChange
    }

    var isRunning: Bool { lock.withLock { tap != nil } }

    /// アクセシビリティの許可がないと失敗する。
    func start() -> Bool {
        lock.withLock {
            if tap != nil { return true }
            let types: [CGEventType] = [
                .mouseMoved, .leftMouseDragged, .rightMouseDragged, .otherMouseDragged,
                .leftMouseDown, .leftMouseUp, .rightMouseDown, .rightMouseUp, .otherMouseDown, .otherMouseUp,
                .scrollWheel, .keyDown, .keyUp, .flagsChanged,
            ]
            let callback: CGEventTapCallBack = { _, type, event, info in
                let capture = Unmanaged<InputCapture>.fromOpaque(info!).takeUnretainedValue()
                return capture.handle(type, event) ? nil : Unmanaged.passUnretained(event)
            }
            guard let tap = CGEvent.tapCreate(
                tap: .cghidEventTap, place: .headInsertEventTap, options: .defaultTap,
                eventsOfInterest: types.reduce(0) { $0 | 1 << CGEventMask($1.rawValue) },
                callback: callback, userInfo: Unmanaged.passUnretained(self).toOpaque()) else { return false }
            self.tap = tap
            let thread = Thread { [self] in
                let source = CFMachPortCreateRunLoopSource(nil, tap, 0)
                lock.withLock { runLoop = CFRunLoopGetCurrent() }
                CFRunLoopAddSource(CFRunLoopGetCurrent(), source, .commonModes)
                while CFMachPortIsValid(tap) { CFRunLoopRunInMode(.defaultMode, 1, false) }
            }
            thread.name = "Windens input"
            thread.qualityOfService = .userInteractive
            thread.start()
            return true
        }
    }

    func stop() {
        lock.withLock {
            returnToMac()
            guard let tap else { return }
            CGEvent.tapEnable(tap: tap, enable: false)
            CFMachPortInvalidate(tap)
            if let runLoop { CFRunLoopStop(runLoop) }
            self.tap = nil
            runLoop = nil
        }
    }

    func update(options: Options) {
        lock.withLock {
            self.options = options
            engine.pushThreshold = options.pushThreshold
            engine.speed = options.pointerSpeed
        }
    }

    func update(layout: DisplayLayout?) {
        lock.withLock {
            if layout == nil { returnToMac() }
            engine.layout = layout
        }
    }

    func setSink(_ sink: (@Sendable (RemoteInput) -> Void)?) {
        lock.withLock {
            if sink == nil { returnToMac() }
            send = sink
        }
    }

    /// 操作を Mac に戻す。既に Mac にあれば何もしない。
    func returnToMac() {
        lock.withLock {
            guard engine.isRemote else { return }
            engine.reset()
            finishRemote(at: entryPoint)
        }
    }

    // MARK: - イベント処理 (true を返すと Mac には届かない)

    private func handle(_ type: CGEventType, _ event: CGEvent) -> Bool {
        lock.withLock {
            switch type {
            case .tapDisabledByTimeout, .tapDisabledByUserInput:
                // 止まっていた間のキーの状態は分からないので、いったん Mac に戻してから再開する
                returnToMac()
                if let tap { CGEvent.tapEnable(tap: tap, enable: true) }
                return false
            case .mouseMoved, .leftMouseDragged, .rightMouseDragged, .otherMouseDragged:
                return handleMove(event, dragging: type != .mouseMoved)
            case .leftMouseDown, .rightMouseDown, .otherMouseDown:
                guard engine.isRemote else { return false }
                let button = Int(event.getIntegerValueField(.mouseEventButtonNumber))
                pressedButtons.insert(button)
                send?(.button(button, down: true))
                return true
            case .leftMouseUp, .rightMouseUp, .otherMouseUp:
                let button = Int(event.getIntegerValueField(.mouseEventButtonNumber))
                guard engine.isRemote, pressedButtons.remove(button) != nil else { return false }
                send?(.button(button, down: false))
                return true
            case .scrollWheel:
                guard engine.isRemote else { return false }
                handleScroll(event)
                return true
            case .keyDown, .keyUp:
                return handleKey(event, down: type == .keyDown)
            case .flagsChanged:
                return handleModifier(event)
            default:
                return false
            }
        }
    }

    private func handleMove(_ event: CGEvent, dragging: Bool) -> Bool {
        let now = ProcessInfo.processInfo.systemUptime
        var delta = CGVector(dx: event.getDoubleValueField(.mouseEventDeltaX), dy: event.getDoubleValueField(.mouseEventDeltaY))
        // こちらでカーソルを動かした直後のイベントには、その移動量が混ざることがあるので取り除く
        if let warp {
            self.warp = nil
            let corrected = CGVector(dx: delta.dx - warp.jump.dx, dy: delta.dy - warp.jump.dy)
            if now - warp.time < 0.5, hypot(corrected.dx, corrected.dy) < hypot(delta.dx, delta.dy) { delta = corrected }
        }

        if engine.isRemote {
            switch engine.remoteMove(delta: delta, buttonsDown: !pressedButtons.isEmpty, time: now) {
            case .move(let p): send?(.move(x: Int(p.x), y: Int(p.y)))
            case .leave(let p): finishRemote(at: p)
            case .enter, .none: break
            }
            if engine.isRemote, hypot(event.location.x - parkPoint.x, event.location.y - parkPoint.y) > 2 {
                CGWarpMouseCursorPosition(parkPoint) // 固定が外れていた場合の保険
            }
            return true
        }

        guard send != nil, case .enter(let p) = engine.localMove(at: event.location, delta: delta, buttonsDown: dragging, time: now)
        else { return false }
        entryPoint = event.location
        // 端に置いたままだと、隠れたメニューバーや Dock が出てくるので中央に退避する
        let screen = engine.layout?.macScreen(at: entryPoint) ?? engine.layout?.macScreens.first ?? .zero
        parkPoint = CGPoint(x: screen.midX.rounded(), y: screen.midY.rounded())
        CursorControl.freeze(at: parkPoint)
        noteWarp(from: entryPoint, to: parkPoint, at: now)
        scrollRemainder = .zero
        send?(.enter(x: Int(p.x), y: Int(p.y)))
        onRemoteChange(true)
        return true
    }

    private func finishRemote(at point: CGPoint) {
        send?(.leave) // 押したままのキーは Windows 側がまとめて離す
        pressedKeys.removeAll()
        pressedButtons.removeAll()
        CursorControl.release(at: point)
        noteWarp(from: parkPoint, to: point, at: ProcessInfo.processInfo.systemUptime)
        onRemoteChange(false)
    }

    private func noteWarp(from: CGPoint, to: CGPoint, at time: TimeInterval) {
        warp = (CGVector(dx: to.x - from.x, dy: to.y - from.y), time)
    }

    private func handleScroll(_ event: CGEvent) {
        // Windows のホイールは 120 で 1 目盛り
        func amount(lines: CGEventField, points: CGEventField) -> Double {
            if event.getIntegerValueField(.scrollWheelEventIsContinuous) != 0 {
                return event.getDoubleValueField(points) * 3
            }
            let value = event.getDoubleValueField(lines)
            return value == 0 ? 0 : copysign(max(120, abs(value) * 40), value)
        }
        let factor = options.scrollSpeed * (options.invertScroll ? -1 : 1)
        scrollRemainder.dy += amount(lines: .scrollWheelEventDeltaAxis1, points: .scrollWheelEventPointDeltaAxis1) * factor
        // 横方向は Mac と Windows で符号が逆
        scrollRemainder.dx -= amount(lines: .scrollWheelEventDeltaAxis2, points: .scrollWheelEventPointDeltaAxis2) * factor
        let dx = scrollRemainder.dx.rounded(.towardZero), dy = scrollRemainder.dy.rounded(.towardZero)
        guard dx != 0 || dy != 0 else { return }
        scrollRemainder.dx -= dx
        scrollRemainder.dy -= dy
        send?(.wheel(dx: Int(dx), dy: Int(dy)))
    }

    private func handleKey(_ event: CGEvent, down: Bool) -> Bool {
        let code = UInt16(truncatingIfNeeded: event.getIntegerValueField(.keyboardEventKeycode))
        guard engine.isRemote else { return false }
        guard down else {
            // Mac にいる間に押されたキーなら、離したことも Mac に伝える
            guard let key = pressedKeys.removeValue(forKey: code) else { return false }
            send?(.key(key, down: false))
            return true
        }
        if code == 0x2E, event.flags.isSuperset(of: [.maskControl, .maskAlternate, .maskCommand]) { // ⌃⌥⌘M
            returnToMac()
            return true
        }
        // ⌘⇧4 と ⌃⌘⇧4 は、Windows のスクリーンショットに置き換える
        if code == 0x15, event.flags.isSuperset(of: [.maskCommand, .maskShift]), !event.flags.contains(.maskAlternate) {
            if event.getIntegerValueField(.keyboardEventAutorepeat) == 0 {
                ScreenshotShortcut.inputs(held: Set(pressedKeys.values)).forEach { send?($0) }
                pressedKeys.removeAll()
            }
            return true
        }
        // ⌘⌫ は Delete に置き換える。⌫ だけを押している途中で ⌘ が加わった場合は変えない
        let modifiers = event.flags.intersection([.maskCommand, .maskShift, .maskControl, .maskAlternate])
        if code == 0x33, modifiers == .maskCommand, pressedKeys[code] == nil {
            DeleteShortcut.inputs(command: Set([0x37, 0x36].compactMap { pressedKeys[$0] })).forEach { send?($0) }
            return true
        }
        guard let key = pressedKeys[code] ?? options.keyMap.winKey(for: code) else { return true }
        pressedKeys[code] = key
        send?(.key(key, down: true))
        return true
    }

    private func handleModifier(_ event: CGEvent) -> Bool {
        guard engine.isRemote else { return false }
        let code = UInt16(truncatingIfNeeded: event.getIntegerValueField(.keyboardEventKeycode))
        if code == KeyMap.capsLock, let key = options.keyMap.winKey(for: code) {
            send?(.key(key, down: true)) // 切り替わるたびに 1 回しか届かない
            send?(.key(key, down: false))
            return true
        }
        guard let mask = KeyMap.modifierMask[code] else { return true }
        if event.flags.rawValue & mask != 0 {
            guard let key = options.keyMap.winKey(for: code) else { return true }
            pressedKeys[code] = key
            send?(.key(key, down: true))
            return true
        }
        guard let key = pressedKeys.removeValue(forKey: code) else { return false }
        // 左右を同じキーに割り当てるなどして、まだ別のキーで押されている場合は離さない
        if !pressedKeys.values.contains(key) { send?(.key(key, down: false)) }
        return true
    }
}
