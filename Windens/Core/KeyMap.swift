import Foundation

/// Windows 側のキー。通常はスキャンコード(物理位置)で送り、文字の割り当ては Windows の配列設定に任せる。
nonisolated struct WinKey: Hashable, Sendable {
    var code: UInt16
    var isExtended = false
    var isVirtualKey = false

    static func scan(_ code: UInt16) -> WinKey { WinKey(code: code) }
    static func extended(_ code: UInt16) -> WinKey { WinKey(code: code, isExtended: true) }
    static func virtual(_ code: UInt16) -> WinKey { WinKey(code: code, isVirtualKey: true) }
}

nonisolated enum WinModifier: String, Codable, CaseIterable, Identifiable, Sendable {
    case control, windows, alt
    var id: Self { self }
    var title: String {
        switch self {
        case .control: "Ctrl"
        case .windows: "Windows"
        case .alt: "Alt"
        }
    }

    func key(right: Bool) -> WinKey {
        switch self {
        case .control: right ? .extended(0x1D) : .scan(0x1D)
        case .alt: right ? .extended(0x38) : .scan(0x38)
        case .windows: right ? .extended(0x5C) : .extended(0x5B)
        }
    }
}

nonisolated enum KanaKeyBehavior: String, Codable, CaseIterable, Identifiable, Sendable {
    case imeOnOff, convert
    var id: Self { self }
    var title: String {
        switch self {
        case .imeOnOff: "IMEオフ/オン"
        case .convert: "無変換/変換"
        }
    }
}

nonisolated struct KeyMap: Codable, Equatable, Sendable {
    var command = WinModifier.control
    var option = WinModifier.alt
    var control = WinModifier.windows
    var kana = KanaKeyBehavior.imeOnOff

    static let capsLock: UInt16 = 0x39

    /// flagsChanged のキーコードに対応する、左右を区別したフラグ (IOLLEvent.h の NX_DEVICE*KEYMASK)。
    static let modifierMask: [UInt16: UInt64] = [
        0x3B: 0x0001, 0x38: 0x0002, 0x3C: 0x0004, 0x37: 0x0008,
        0x36: 0x0010, 0x3A: 0x0020, 0x3D: 0x0040, 0x3E: 0x2000,
    ]

    func winKey(for macKeyCode: UInt16) -> WinKey? {
        switch macKeyCode {
        case 0x37: command.key(right: false)
        case 0x36: command.key(right: true)
        case 0x3A: option.key(right: false)
        case 0x3D: option.key(right: true)
        case 0x3B: control.key(right: false)
        case 0x3E: control.key(right: true)
        case 0x66: kana == .imeOnOff ? .virtual(0x1A) : .scan(0x7B)
        case 0x68: kana == .imeOnOff ? .virtual(0x16) : .scan(0x79)
        default: Self.table[macKeyCode]
        }
    }

    private static let table: [UInt16: WinKey] = {
        var map: [UInt16: WinKey] = [
            // 数字の段
            0x12: .scan(0x02), 0x13: .scan(0x03), 0x14: .scan(0x04), 0x15: .scan(0x05), 0x17: .scan(0x06),
            0x16: .scan(0x07), 0x1A: .scan(0x08), 0x1C: .scan(0x09), 0x19: .scan(0x0A), 0x1D: .scan(0x0B),
            0x1B: .scan(0x0C), 0x18: .scan(0x0D), 0x32: .scan(0x29),
            // Q の段
            0x0C: .scan(0x10), 0x0D: .scan(0x11), 0x0E: .scan(0x12), 0x0F: .scan(0x13), 0x11: .scan(0x14),
            0x10: .scan(0x15), 0x20: .scan(0x16), 0x22: .scan(0x17), 0x1F: .scan(0x18), 0x23: .scan(0x19),
            0x21: .scan(0x1A), 0x1E: .scan(0x1B), 0x2A: .scan(0x2B),
            // A の段
            0x00: .scan(0x1E), 0x01: .scan(0x1F), 0x02: .scan(0x20), 0x03: .scan(0x21), 0x05: .scan(0x22),
            0x04: .scan(0x23), 0x26: .scan(0x24), 0x28: .scan(0x25), 0x25: .scan(0x26), 0x29: .scan(0x27),
            0x27: .scan(0x28),
            // Z の段
            0x06: .scan(0x2C), 0x07: .scan(0x2D), 0x08: .scan(0x2E), 0x09: .scan(0x2F), 0x0B: .scan(0x30),
            0x2D: .scan(0x31), 0x2E: .scan(0x32), 0x2B: .scan(0x33), 0x2F: .scan(0x34), 0x2C: .scan(0x35),
            // JIS の ¥ と _、ISO 配列の § キー
            0x5D: .scan(0x7D), 0x5E: .scan(0x73), 0x0A: .scan(0x56),
            // 制御キー
            0x35: .scan(0x01), 0x33: .scan(0x0E), 0x30: .scan(0x0F), 0x24: .scan(0x1C), 0x31: .scan(0x39),
            0x38: .scan(0x2A), 0x3C: .scan(0x36), 0x39: .scan(0x3A),
            0x75: .extended(0x53), 0x72: .extended(0x52), 0x73: .extended(0x47), 0x77: .extended(0x4F),
            0x74: .extended(0x49), 0x79: .extended(0x51),
            0x7E: .extended(0x48), 0x7D: .extended(0x50), 0x7B: .extended(0x4B), 0x7C: .extended(0x4D),
            // ファンクションキー
            0x7A: .scan(0x3B), 0x78: .scan(0x3C), 0x63: .scan(0x3D), 0x76: .scan(0x3E), 0x60: .scan(0x3F),
            0x61: .scan(0x40), 0x62: .scan(0x41), 0x64: .scan(0x42), 0x65: .scan(0x43), 0x6D: .scan(0x44),
            0x67: .scan(0x57), 0x6F: .scan(0x58),
            // テンキー。NumLock の状態に左右されないよう仮想キーで送る
            0x41: .virtual(0x6E), 0x43: .virtual(0x6A), 0x45: .virtual(0x6B), 0x4E: .virtual(0x6D),
            0x4B: .virtual(0x6F), 0x4C: .extended(0x1C), 0x47: .virtual(0x0C), 0x5F: .virtual(0x6C),
        ]
        for (digit, code) in [0x52, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5B, 0x5C].enumerated() {
            map[UInt16(code)] = .virtual(0x60 + UInt16(digit))
        }
        for (index, code) in [0x69, 0x6B, 0x71, 0x6A, 0x40, 0x4F, 0x50, 0x5A].enumerated() { // F13-F20
            map[UInt16(code)] = .virtual(0x7C + UInt16(index))
        }
        return map
    }()
}

/// Windows の範囲指定スクリーンショット (Win+Shift+S)。
nonisolated enum ScreenshotShortcut {
    /// `held` は Windows 側で今押されているキー。送り終えると、すべて離した状態になる。
    static func inputs(held: Set<WinKey>) -> [RemoteInput] {
        let windows = [WinModifier.windows.key(right: false), WinModifier.windows.key(right: true)]
        let shifts = [WinKey.scan(0x2A), .scan(0x36)]
        let usable = held.filter { windows.contains($0) || shifts.contains($0) }
        // ⌘ に割り当てた Ctrl などが残っていると、別のショートカットになってしまう
        var result = held.subtracting(usable).map { RemoteInput.key($0, down: false) }
        // Windows キーを単独で離すとスタートメニューが開くので、既に押されていればそのまま使う
        var chord = Array(usable)
        for group in [windows, shifts] where usable.isDisjoint(with: group) {
            chord.append(group[0])
            result.append(.key(group[0], down: true))
        }
        result += [.key(.scan(0x1F), down: true), .key(.scan(0x1F), down: false)]
        return result + chord.map { .key($0, down: false) }
    }
}

/// ⌘⌫ の代わりに送る Delete。
nonisolated enum DeleteShortcut {
    /// `command` は ⌘ として Windows 側で今押されているキー。
    /// Ctrl+Delete などにならないよう一度離し、続けて ⌘Z などを押せるよう元に戻す。
    static func inputs(command: Set<WinKey>) -> [RemoteInput] {
        func set(_ down: Bool) -> [RemoteInput] { command.map { .key($0, down: down) } }
        // Windows キーや Alt を単独で離すと、スタートメニューなどが開く。割り当てのないキーを挟んで防ぐ
        let opensMenu = !command.isSubset(of: [WinModifier.control.key(right: false), WinModifier.control.key(right: true)])
        let mask = opensMenu ? tap(.virtual(0xE8)) : []
        return mask + set(false) + tap(.extended(0x53)) + set(true) + mask
    }

    private static func tap(_ key: WinKey) -> [RemoteInput] { [.key(key, down: true), .key(key, down: false)] }
}
