import Foundation

/// Windows でコピーされたファイルを、Finder で貼り付けられるようにする。
/// 同じ名前と大きさの仮のファイルを置き、Finder が読もうとしたときに中身を取り寄せる (NSFilePresenter)。
/// 取り寄せられなければ仮のファイルを消し、空の中身がコピーされる代わりにエラーになるようにする。
nonisolated final class RemoteFileStage: @unchecked Sendable {
    typealias Read = @Sendable (_ index: Int, _ offset: Int64, _ length: Int) async throws -> Data

    enum Failure: Error { case malformed, tooMany, cannotCreate, notWatching, changed, closed }

    private struct Listing: Decodable {
        struct File: Decodable { var path: String; var dir: Bool; var size: Int64; var modified: Double }
        var files: [File]
    }

    /// 待ち受けの登録に 1 つ数ミリ秒かかるので、多すぎるものは断る。
    static let maxFiles = 2000
    static let folderName = "windens-remote-files"
    private static let grace = 30.0
    private static let blockSize = 256 * 1024
    private static let parent = FileManager.default.temporaryDirectory.appending(path: folderName)
    private static let workQueue = DispatchQueue(label: "windens.stage", qos: .userInitiated, attributes: .concurrent)

    /// クリップボードに載せる、いちばん上のファイルとフォルダ。
    let roots: [URL]
    private let directory: URL
    private let read: Read
    private let lock = NSLock()
    private var placeholders: [Placeholder] = []
    private var active = 0
    private var lastUsed: DispatchTime?
    private var isClosed = false

    static func make(listing: Data, read: @escaping Read) async throws -> RemoteFileStage {
        try await withCheckedThrowingContinuation { done in
            workQueue.async { done.resume(with: Result { try RemoteFileStage(listing: listing, read: read) }) }
        }
    }

    /// 前回の終了時に残ったものを消す。
    static func removeLeftovers() { try? FileManager.default.removeItem(at: parent) }

    /// 自分が置いたファイルか。Windows へ送り返さないために使う。
    static func contains(_ url: URL) -> Bool { url.pathComponents.contains(folderName) }

    private init(listing: Data, read: @escaping Read) throws {
        let files = try JSONDecoder().decode(Listing.self, from: listing).files
        guard !files.isEmpty else { throw Failure.malformed }
        guard files.count <= Self.maxFiles else { throw Failure.tooMany }
        let directory = Self.parent.appending(path: UUID().uuidString)
        self.directory = directory
        self.read = read
        roots = files.filter { !$0.path.contains("/") }.map { directory.appending(path: $0.path) }
        do {
            try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true,
                                                    attributes: [.posixPermissions: 0o700])
            for (index, file) in files.enumerated() { try place(file, index) }
            guard !roots.isEmpty else { throw Failure.malformed }
            try watch()
        } catch {
            close()
            throw error
        }
    }

    private func place(_ file: Listing.File, _ index: Int) throws {
        // 置き場所の外を指すパスは拒否する。中にリンクは作らないので、これで外には出られない
        let parts = file.path.split(separator: "/", omittingEmptySubsequences: false)
        guard file.size >= 0, !file.path.contains("\0"), !parts.contains(where: { ["", ".", ".."].contains($0) })
        else { throw Failure.malformed }
        let url = directory.appending(path: file.path)
        if file.dir {
            guard mkdir(url.path, 0o755) == 0 else { throw Failure.cannotCreate }
            return
        }
        let handle = open(url.path, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW, 0o644)
        guard handle >= 0 else { throw Failure.cannotCreate }
        defer { Darwin.close(handle) }
        guard ftruncate(handle, off_t(file.size)) == 0 else { throw Failure.cannotCreate }
        let modified = min(max(file.modified, 0), 253_402_300_799)
        Self.setModified(handle, modified)
        guard file.size > 0 else { return }
        // Finder 以外のアプリが待たずに読むと空の中身が渡るので、届くまで読めなくしておく。
        // フォルダの中では、読めないものがあると Finder がコピーを始めない
        if parts.count == 1 { fchmod(handle, 0) }
        placeholders.append(Placeholder(url: url) { [weak self] in
            await self?.fill(url, index, file.size, modified)
        })
    }

    /// 登録は非同期に進み、終わる前に貼り付けられると空の中身がコピーされる。最後の 1 つに届くことを確かめてから公開する。
    private func watch() throws {
        placeholders.forEach(NSFileCoordinator.addFilePresenter)
        guard let last = placeholders.last, let url = last.presentedItemURL else { return }
        last.beginProbe()
        var error: NSError?
        NSFileCoordinator().coordinate(readingItemAt: url, options: [], error: &error) { _ in }
        guard last.endProbe(), error == nil else { throw Failure.notWatching }
    }

    private func fill(_ url: URL, _ index: Int, _ size: Int64, _ modified: Double) async {
        let isOpen = lock.withLock {
            guard !isClosed else { return false }
            active += 1
            return true
        }
        guard isOpen else { _ = unlink(url.path); return }
        do { try await download(url, index, size, modified) } catch { _ = unlink(url.path) }
        lock.withLock {
            active -= 1
            lastUsed = .now()
        }
    }

    private func download(_ url: URL, _ index: Int, _ size: Int64, _ modified: Double) async throws {
        chmod(url.path, 0o600)
        let handle = open(url.path, O_WRONLY | O_NOFOLLOW)
        guard handle >= 0 else { throw Failure.cannotCreate }
        defer { Darwin.close(handle) }
        fchmod(handle, 0)
        let read = read
        try await withThrowingTaskGroup(of: (offset: Int64, length: Int, data: Data).self) { group in
            var next: Int64 = 0
            func request() {
                guard next < size else { return }
                let offset = next, length = Int(min(Int64(Self.blockSize), size - next))
                next += Int64(length)
                group.addTask { (offset, length, try await read(index, offset, length)) }
            }
            for _ in 0..<4 { request() } // 往復の待ち時間を埋めるため、先の分も頼んでおく
            while let block = try await group.next() {
                // 途中でファイルが短くなったときに、壊れたファイルを渡さない
                guard block.data.count == block.length else { throw Failure.changed }
                try Self.write(block.data, to: handle, at: block.offset)
                request()
            }
        }
        Self.setModified(handle, modified)
        guard fchmod(handle, 0o644) == 0 else { throw Failure.cannotCreate }
    }

    private static func write(_ data: Data, to handle: Int32, at offset: Int64) throws {
        var count = 0
        while count < data.count {
            let n = data.withUnsafeBytes { pwrite(handle, $0.baseAddress! + count, data.count - count, offset + Int64(count)) }
            if n < 0, errno == EINTR { continue }
            guard n > 0 else { throw Failure.cannotCreate }
            count += n
        }
    }

    private static func setModified(_ handle: Int32, _ seconds: Double) {
        let time = timeval(tv_sec: Int(seconds), tv_usec: 0)
        _ = [time, time].withUnsafeBufferPointer { futimes(handle, $0.baseAddress) }
    }

    /// 別のものがコピーされたときに呼ぶ。貼り付けの途中なら、終わるのを待ってから消す。
    func retire() {
        let isBusy = lock.withLock {
            active > 0 || lastUsed.map { Double(DispatchTime.now().uptimeNanoseconds - $0.uptimeNanoseconds) / 1e9 < Self.grace } ?? false
        }
        guard isBusy else { return Self.workQueue.async { self.close() } }
        Self.workQueue.asyncAfter(deadline: .now() + 5) { self.retire() }
    }

    /// すぐに消す。待ち受けをやめる前に消し、空の中身がコピーされないようにする。
    func close() {
        let watching = lock.withLock {
            isClosed = true
            defer { placeholders = [] }
            return placeholders
        }
        try? FileManager.default.removeItem(at: directory)
        watching.forEach(NSFileCoordinator.removeFilePresenter)
    }
}

/// 仮のファイル 1 つ。ほかのアプリが読もうとすると、中身が揃うまで待たせる。
private nonisolated final class Placeholder: NSObject, NSFilePresenter, @unchecked Sendable {
    private static let queue = OperationQueue()
    let presentedItemURL: URL?
    var presentedItemOperationQueue: OperationQueue { Self.queue }

    private let fill: @Sendable () async -> Void
    private let lock = NSLock()
    private var task: Task<Void, Never>?
    private var isProbing = false
    private var wasProbed = false

    init(url: URL, fill: @escaping @Sendable () async -> Void) {
        presentedItemURL = url
        self.fill = fill
    }

    func beginProbe() { lock.withLock { isProbing = true } }

    func endProbe() -> Bool {
        lock.withLock {
            isProbing = false
            return wasProbed
        }
    }

    func relinquishPresentedItem(toReader reader: @escaping @Sendable ((@Sendable () -> Void)?) -> Void) {
        prepare { reader(nil) }
    }

    /// Finder で「ここに項目を移動」されたとき。
    func relinquishPresentedItem(toWriter writer: @escaping @Sendable ((@Sendable () -> Void)?) -> Void) {
        prepare { writer(nil) }
    }

    private func prepare(_ done: @escaping @Sendable () -> Void) {
        let task: Task<Void, Never>? = lock.withLock {
            if isProbing { wasProbed = true; return nil }
            if self.task == nil { self.task = Task { [fill] in await fill() } }
            return self.task
        }
        guard let task else { return done() }
        Task { await task.value; done() }
    }
}
