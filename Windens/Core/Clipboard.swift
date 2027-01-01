import Foundation

/// テキストは UTF-8 で、改行は LF に揃える。
nonisolated struct ClipboardContent: Equatable, Sendable {
    enum Kind: UInt8, Sendable { case text = 1, png = 2 }

    static let maxSize = 32 * 1024 * 1024
    static let chunkSize = 32 * 1024

    var kind: Kind
    var data: Data

    var isSendable: Bool { !data.isEmpty && data.count <= Self.maxSize }

    static func text(_ string: String) -> ClipboardContent {
        ClipboardContent(kind: .text, data: Data(string.replacingOccurrences(of: "\r\n", with: "\n").utf8))
    }

    var startFrame: Data { Wire.frame(.clipboardStart, Data([kind.rawValue]) + Wire.int32(data.count)) }

    /// 入力を間に挟めるよう、小さなフレームに分けて送る。最後まで送っていれば nil。
    func chunkFrame(at offset: Int) -> Data? {
        guard offset < data.count else { return nil }
        let start = data.startIndex + offset
        return Wire.frame(.clipboardData, Data(data[start..<min(start + Self.chunkSize, data.endIndex)]))
    }
}

/// 分割されたフレームを組み立てる。途中で次の内容が始まったら、前の分は捨てる。
nonisolated struct ClipboardReceiver {
    struct Malformed: Error {}
    private var pending: (kind: ClipboardContent.Kind?, expected: Int, data: Data)?

    mutating func start(_ payload: Data) throws {
        pending = nil
        let bytes = [UInt8](payload)
        guard bytes.count == 5 else { throw Malformed() }
        let size = bytes[1...].reduce(0) { $0 << 8 | Int($1) }
        guard size > 0, size <= ClipboardContent.maxSize else { throw Malformed() }
        pending = (ClipboardContent.Kind(rawValue: bytes[0]), size, Data())
    }

    mutating func append(_ payload: Data) throws -> ClipboardContent? {
        guard let count = pending?.data.count, let expected = pending?.expected else { return nil }
        guard count + payload.count <= expected else { throw Malformed() }
        pending?.data.append(payload)
        guard count + payload.count == expected, let done = pending else { return nil }
        pending = nil
        return done.kind.map { ClipboardContent(kind: $0, data: done.data) }
    }
}
