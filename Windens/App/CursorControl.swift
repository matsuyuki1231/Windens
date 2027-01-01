import CoreGraphics
import Darwin

/// Windows 操作中に Mac のカーソルを隠して固定する。
nonisolated enum CursorControl {
    /// 通常、カーソルを隠せるのは最前面のアプリだけ。背面からも隠せるようにする非公開の設定を有効にする。
    /// 将来の macOS で無くなっていても、カーソルが見えたままになるだけで動作は続く。
    private static let allowBackgroundHiding: Void = {
        typealias MainConnection = @convention(c) () -> Int32
        typealias SetProperty = @convention(c) (Int32, Int32, CFString, CFTypeRef) -> Int32
        let all = UnsafeMutableRawPointer(bitPattern: -2) // RTLD_DEFAULT
        guard let connection = dlsym(all, "CGSMainConnectionID"), let set = dlsym(all, "CGSSetConnectionProperty") else { return }
        let id = unsafeBitCast(connection, to: MainConnection.self)()
        _ = unsafeBitCast(set, to: SetProperty.self)(id, id, "SetsCursorInBackground" as CFString, kCFBooleanTrue)
    }()

    static func freeze(at point: CGPoint) {
        _ = allowBackgroundHiding
        CGDisplayHideCursor(CGMainDisplayID())
        CGWarpMouseCursorPosition(point)
        CGAssociateMouseAndMouseCursorPosition(0)
    }

    static func release(at point: CGPoint) {
        CGWarpMouseCursorPosition(point)
        CGAssociateMouseAndMouseCursorPosition(1) // 移動直後に入力が一瞬止まるのも、これで解除される
        CGDisplayShowCursor(CGMainDisplayID())
    }

    static func screens() -> [CGRect] {
        var ids = [CGDirectDisplayID](repeating: 0, count: 16)
        var count: UInt32 = 0
        guard CGGetActiveDisplayList(16, &ids, &count) == .success else { return [] }
        let main = CGMainDisplayID()
        return ids.prefix(Int(count)).sorted { a, _ in a == main }.map(CGDisplayBounds)
    }
}
