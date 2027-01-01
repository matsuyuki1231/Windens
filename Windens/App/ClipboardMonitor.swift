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
    private var onFiles: (@Sendable ([URL]) -> Void)?
    /// クリップボードに載せている、Windows のファイル。
    private var stage: RemoteFileStage?
    private var receiving = 0

    init(pasteboard: NSPasteboard = .general) { self.pasteboard = pasteboard }

    /// 開始した時点の内容は送らない。
    func start(onChange: @escaping @Sendable (ClipboardContent) -> Void, onFiles: @escaping @Sendable ([URL]) -> Void) {
        queue.async { [self] in
            self.onChange = onChange
            self.onFiles = onFiles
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
            onFiles = nil
            last = nil
            withdrawFiles()
        }
    }

    /// 終了するときに呼ぶ。中身を取り寄せられない仮のファイルを残さない。
    func stopAndWait() {
        stop()
        queue.sync {}
    }

    /// コピー直後に Windows へ移ったとき、次の確認を待たずに送る。
    func checkNow() {
        queue.async { [self] in check() }
    }

    func set(_ content: ClipboardContent) {
        queue.async { [self] in
            guard timer != nil else { return }
            replaceStage(nil)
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

    /// Windows でコピーされたファイルを載せる。用意している間に別のものがコピーされたら、そちらを優先する。
    func setFiles(_ prepare: @escaping @Sendable () async -> RemoteFileStage?) {
        queue.async { [self] in
            guard timer != nil else { return }
            receiving += 1
            let current = receiving, count = pasteboard.changeCount
            Task { [self] in
                guard let stage = await prepare() else { return }
                self.queue.async { [self] in
                    guard timer != nil, receiving == current, pasteboard.changeCount == count else { return stage.retire() }
                    replaceStage(stage)
                    // ほかの Apple 製品と共有するために、すぐ中身が読み取られるのを避ける
                    pasteboard.prepareForNewContents(with: .currentHostOnly)
                    pasteboard.writeObjects(stage.roots as [NSURL])
                    changeCount = pasteboard.changeCount
                    last = nil
                }
            }
        }
    }

    private func replaceStage(_ new: RemoteFileStage?) {
        stage?.retire()
        stage = new
    }

    /// もう取り寄せられないので取り下げる。
    private func withdrawFiles() {
        receiving += 1
        guard let stage else { return }
        if pasteboard.changeCount == changeCount { pasteboard.clearContents() }
        stage.close()
        self.stage = nil
    }

    private func check() {
        guard let onChange, pasteboard.changeCount != changeCount else { return }
        changeCount = pasteboard.changeCount
        replaceStage(nil)
        if let urls = readFiles() {
            last = nil // この後、前と同じ内容がコピーされても送る
            onFiles?(urls)
            return
        }
        // クリップボード管理ソフトなどが同じ内容を書き直しても、送り返さない
        guard let content = read(), content.isSendable, content != last else { return }
        last = content
        onChange(content)
    }

    /// 読み取ってよい内容の種類。パスワード管理ソフトなどが、記録しないでほしいという印 (nspasteboard.org) を付けていれば空。
    private var readableTypes: Set<String> {
        let types = Set((pasteboard.types ?? []).map(\.rawValue))
        return types.isDisjoint(with: ["org.nspasteboard.ConcealedType", "org.nspasteboard.TransientType"]) ? types : []
    }

    private func readFiles() -> [URL]? {
        guard readableTypes.contains(NSPasteboard.PasteboardType.fileURL.rawValue),
              let urls = pasteboard.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [NSURL]
        else { return nil }
        let paths = urls.compactMap { $0.filePathURL }.filter { !RemoteFileStage.contains($0) }
        return paths.isEmpty ? nil : paths
    }

    private func read() -> ClipboardContent? {
        let types = readableTypes
        guard !types.isEmpty, !types.contains(NSPasteboard.PasteboardType.fileURL.rawValue) else { return nil }
        if let text = pasteboard.string(forType: .string), !text.isEmpty { return .text(text) }
        if let png = pasteboard.data(forType: .png) { return ClipboardContent(kind: .png, data: png) }
        guard let tiff = pasteboard.data(forType: .tiff),
              let png = NSBitmapImageRep(data: tiff)?.representation(using: .png, properties: [:]) else { return nil }
        return ClipboardContent(kind: .png, data: png)
    }
}
