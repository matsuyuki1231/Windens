import AppKit

/// Mac のクリップボードを監視し、読み書きする。macOS には変更の通知がないため、定期的に確認する。
nonisolated final class ClipboardMonitor: @unchecked Sendable {
    // 読み取りの許可を求められている間など、待たされることがあるので専用のキューで行う
    private let queue = DispatchQueue(label: "windens.clipboard", qos: .userInitiated)
    private let pasteboard: NSPasteboard
    private var timer: DispatchSourceTimer?
    private var changeCount = 0
    private var last: ClipboardContent?
    private var onChange: (@Sendable (ClipboardContent) -> Void)?

    init(pasteboard: NSPasteboard = .general) { self.pasteboard = pasteboard }

    /// 開始した時点の内容は送らない。
    func start(onChange: @escaping @Sendable (ClipboardContent) -> Void) {
        queue.async { [self] in
            self.onChange = onChange
            guard timer == nil else { return }
            changeCount = pasteboard.changeCount
            let timer = DispatchSource.makeTimerSource(queue: queue)
            timer.schedule(deadline: .now() + 0.3, repeating: 0.3, leeway: .milliseconds(50))
            timer.setEventHandler { [weak self] in self?.check() }
            timer.resume()
            self.timer = timer
        }
    }

    func stop() {
        queue.async { [self] in
            timer?.cancel()
            timer = nil
            onChange = nil
            last = nil
        }
    }

    /// コピー直後に Windows へ移ったとき、次の確認を待たずに送る。
    func checkNow() {
        queue.async { [self] in check() }
    }

    func set(_ content: ClipboardContent) {
        queue.async { [self] in
            guard timer != nil else { return }
            switch content.kind {
            case .text:
                guard let text = String(data: content.data, encoding: .utf8) else { return }
                pasteboard.clearContents()
                pasteboard.setString(text, forType: .string)
            case .png:
                guard NSBitmapImageRep(data: content.data) != nil else { return }
                pasteboard.clearContents()
                pasteboard.setData(content.data, forType: .png)
            }
            changeCount = pasteboard.changeCount
            last = content
        }
    }

    private func check() {
        guard let onChange, pasteboard.changeCount != changeCount else { return }
        changeCount = pasteboard.changeCount
        // クリップボード管理ソフトなどが同じ内容を書き直しても、送り返さない
        guard let content = read(), content.isSendable, content != last else { return }
        last = content
        onChange(content)
    }

    private func read() -> ClipboardContent? {
        let types = Set((pasteboard.types ?? []).map(\.rawValue))
        // パスワード管理ソフトなどが付ける、記録しないでほしいという印 (nspasteboard.org)
        let hidden: Set = ["org.nspasteboard.ConcealedType", "org.nspasteboard.TransientType"]
        guard types.isDisjoint(with: hidden), !types.contains(NSPasteboard.PasteboardType.fileURL.rawValue) else { return nil }
        if let text = pasteboard.string(forType: .string), !text.isEmpty { return .text(text) }
        if let png = pasteboard.data(forType: .png) { return ClipboardContent(kind: .png, data: png) }
        guard let tiff = pasteboard.data(forType: .tiff),
              let png = NSBitmapImageRep(data: tiff)?.representation(using: .png, properties: [:]) else { return nil }
        return ClipboardContent(kind: .png, data: png)
    }
}
