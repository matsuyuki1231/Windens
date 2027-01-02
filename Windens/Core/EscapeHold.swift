/// サブモニターの表示中の Esc を、短く押したときと長押しに分ける。
/// 長押しのときに Windows へ余計な Esc を送らないよう、短く押した場合も離した時点で送る。
nonisolated struct EscapeHold {
    enum Action: Equatable {
        /// Windows にも Mac にも渡さない。
        case swallow
        /// 長押しかどうかを待ち始める。番号を付けて expired を呼ぶ。
        case wait(Int)
        /// 押して離したことを Windows に送る。
        case tap
        /// 普通のキーとして扱う。
        case pass
    }

    private enum State: Equatable { case idle, pending(Int), held }
    private var state = State.idle
    private var count = 0

    var isIdle: Bool { state == .idle }
    var isPending: Bool { if case .pending = state { true } else { false } }

    /// ほかの修飾キーと一緒なら(Ctrl+Shift+Esc など)長押しを待たない。
    mutating func keyDown(hasModifiers: Bool, isRepeat: Bool) -> Action {
        if state != .idle { return .swallow }
        if hasModifiers || isRepeat { return .pass }
        count += 1
        state = .pending(count)
        return .wait(count)
    }

    mutating func keyUp() -> Action {
        defer { state = .idle }
        return switch state {
        case .idle: .pass
        case .pending: .tap
        case .held: .swallow
        }
    }

    /// 待っていた長押しが成立したら true。メニューを開いた後も、離されるまでは Esc を通さない。
    mutating func expired(_ id: Int) -> Bool {
        guard state == .pending(id) else { return false }
        state = .held
        return true
    }

    /// 待っている間に別のキーが押された。Esc は普通のキーとして先に送る。
    mutating func interrupt() -> Bool {
        guard isPending else { return false }
        state = .idle
        return true
    }

    /// 待っている間に操作が Mac に戻った。離されるまでは Esc を通さない。
    mutating func reset() { if isPending { state = .held } }
}
