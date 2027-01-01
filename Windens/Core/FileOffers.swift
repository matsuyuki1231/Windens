import Foundation

/// Windows からの、コピーしたファイルへの要求。
nonisolated struct FileRequest: Equatable, Sendable {
    enum Kind: Equatable, Sendable {
        case list
        case read(index: Int, offset: Int64, length: Int)
    }

    struct Malformed: Error {}
    static let maxLength = 1024 * 1024

    var id: UInt32
    var offer: UInt32
    var kind: Kind

    init(list payload: Data) throws {
        guard payload.count == 8 else { throw Malformed() }
        id = UInt32(Self.integer(payload, 0, 4))
        offer = UInt32(Self.integer(payload, 4, 4))
        kind = .list
    }

    init(read payload: Data) throws {
        guard payload.count == 24 else { throw Malformed() }
        id = UInt32(Self.integer(payload, 0, 4))
        offer = UInt32(Self.integer(payload, 4, 4))
        let length = Int(Self.integer(payload, 20, 4))
        guard let offset = Int64(exactly: Self.integer(payload, 12, 8)), (1...Self.maxLength).contains(length) else { throw Malformed() }
        kind = .read(index: Int(Self.integer(payload, 8, 4)), offset: offset, length: length)
    }

    private static func integer(_ data: Data, _ offset: Int, _ count: Int) -> UInt64 {
        data.dropFirst(offset).prefix(count).reduce(0) { $0 << 8 | UInt64($1) }
    }
}

/// Mac でコピーしたファイルを、Windows で貼り付けられたときに読み出す。
/// 渡すのは直前にコピーしたものだけ。ただし、貼り付けの途中で別のファイルをコピーしても、その貼り付けは続けられる。
nonisolated final class FileOffers: @unchecked Sendable {
    private struct Listing: Encodable {
        struct File: Encodable { var path: String; var dir: Bool; var size: Int64; var modified: Double }
        var files: [File]
    }

    private struct Offer {
        var id: UInt32
        var roots: [URL]
        var files: [(url: URL, isRegular: Bool)] = []
        var lastUsed: DispatchTime?
    }

    private struct Unavailable: Error {}
    private static let grace = 30.0

    private let queue = DispatchQueue(label: "windens.files", qos: .userInitiated)
    private var offers: [Offer] = []
    private var nextID: UInt32 = 1
    private var opened: (offer: UInt32, index: Int, handle: Int32)?

    deinit { closeFile() }

    /// 新しくコピーされたファイルを登録し、Windows に伝える番号を返す。
    func add(_ urls: [URL]) -> UInt32 {
        queue.sync {
            prune()
            let id = nextID
            nextID &+= 1
            offers.append(Offer(id: id, roots: urls))
            // 書類フォルダなどの許可を求める画面を、貼り付けのときではなく Mac を操作している今のうちに出す
            queue.async {
                for url in urls {
                    let handle = open(url.path, O_RDONLY | O_NONBLOCK)
                    if handle >= 0 { close(handle) }
                }
            }
            return id
        }
    }

    func clear() {
        queue.async { [self] in
            offers = []
            closeFile()
        }
    }

    /// 応じられない要求には nil を返す。
    func handle(_ request: FileRequest, reply: @escaping @Sendable (Data?) -> Void) {
        queue.async { [self] in
            prune()
            guard let position = offers.firstIndex(where: { $0.id == request.offer }) else { return reply(nil) }
            offers[position].lastUsed = .now()
            switch request.kind {
            case .list: reply(try? list(position))
            case .read(let index, let offset, let length): reply(try? read(offers[position], index, offset, length))
            }
            // 一覧や読み取りに時間がかかっても、続きの要求を受けられるようにする
            offers[position].lastUsed = .now()
        }
    }

    /// 最新のものと、貼り付けの途中のもの以外を捨てる。
    private func prune() {
        let now = DispatchTime.now().uptimeNanoseconds, latest = offers.last?.id
        offers.removeAll { offer in
            guard offer.id != latest else { return false }
            guard let used = offer.lastUsed else { return true }
            return Double(now - used.uptimeNanoseconds) / 1e9 > Self.grace
        }
    }

    private func list(_ position: Int) throws -> Data {
        var found: [(url: URL, file: Listing.File)] = []
        // 選んだものがリンクなら、指している先を渡す
        for root in offers[position].roots { try walk(root.resolvingSymlinksInPath(), root.lastPathComponent, &found) }
        let data = try JSONEncoder().encode(Listing(files: found.map(\.file)))
        guard !found.isEmpty, data.count <= ClipboardContent.maxSize else { throw Unavailable() }
        offers[position].files = found.map { ($0.url, !$0.file.dir) }
        return data
    }

    /// 読めないものがあれば、黙って抜かさずに全体を失敗させる。フォルダの中のリンクは、コピーした範囲の外を指せるので渡さない。
    private func walk(_ url: URL, _ path: String, _ found: inout [(url: URL, file: Listing.File)]) throws {
        var info = stat()
        guard lstat(url.path, &info) == 0 else { throw Unavailable() }
        let kind = info.st_mode & S_IFMT
        guard kind == S_IFREG || kind == S_IFDIR else { return }
        let isDirectory = kind == S_IFDIR
        found.append((url, .init(path: path, dir: isDirectory, size: isDirectory ? 0 : Int64(info.st_size),
                                 modified: Double(info.st_mtimespec.tv_sec))))
        guard isDirectory else { return }
        for name in try FileManager.default.contentsOfDirectory(atPath: url.path).sorted() where name != ".DS_Store" {
            try walk(url.appending(path: name), path + "/" + name, &found)
        }
    }

    private func read(_ offer: Offer, _ index: Int, _ offset: Int64, _ length: Int) throws -> Data {
        guard offer.files.indices.contains(index), offer.files[index].isRegular else { throw Unavailable() }
        if opened?.offer != offer.id || opened?.index != index {
            closeFile()
            let handle = open(offer.files[index].url.path, O_RDONLY | O_NOFOLLOW | O_NONBLOCK)
            guard handle >= 0 else { throw Unavailable() }
            opened = (offer.id, index, handle)
        }
        guard let handle = opened?.handle else { throw Unavailable() }
        var info = stat()
        guard fstat(handle, &info) == 0, info.st_mode & S_IFMT == S_IFREG else { throw Unavailable() }
        var data = Data(count: length)
        var count = 0
        while count < length {
            let n = data.withUnsafeMutableBytes { pread(handle, $0.baseAddress! + count, length - count, offset + Int64(count)) }
            if n < 0, errno == EINTR { continue }
            guard n >= 0 else { throw Unavailable() }
            if n == 0 { break }
            count += n
        }
        // 読み終えたら閉じ、外付けディスクの取り出しなどを妨げないようにする
        if offset + Int64(count) >= info.st_size { closeFile() }
        return data.prefix(count)
    }

    private func closeFile() {
        if let opened { close(opened.handle) }
        opened = nil
    }
}
