import CoreGraphics
import CoreMedia
import Foundation

/// 映像 1 フレーム(Annex B)か、カーソルの形(乗算済み BGRA)。
nonisolated struct MediaPacket: Equatable, Sendable {
    enum Kind: Equatable, Sendable { case video(isKey: Bool, isHEVC: Bool), cursor }
    var kind: Kind
    var width: Int
    var height: Int
    var data: Data
}

/// 仮想モニターの中での、カーソルの絵の左上の位置(ピクセル)。
nonisolated struct CursorPosition: Equatable, Sendable {
    var isVisible: Bool
    var x: Int
    var y: Int
}

nonisolated extension CursorPosition {
    init(_ payload: Data) throws {
        let b = [UInt8](payload)
        guard b.count == 9 else { throw MediaReceiver.Malformed() }
        func int(_ from: Int) -> Int { Int(Int32(bitPattern: b[from..<from + 4].reduce(0) { $0 << 8 | UInt32($1) })) }
        self.init(isVisible: b[0] != 0, x: int(1), y: int(5))
    }
}

/// 分割されて届く映像とカーソルの形を組み立てる。
nonisolated struct MediaReceiver {
    struct Malformed: Error {}
    static let maxSize = 32 * 1024 * 1024

    private var packet: MediaPacket?
    private var remaining = 0

    mutating func start(_ payload: Data) throws {
        let b = [UInt8](payload)
        guard b.count == 10, packet == nil else { throw Malformed() }
        let length = b[6...].reduce(0) { $0 << 8 | Int($1) }
        let width = Int(b[2]) << 8 | Int(b[3]), height = Int(b[4]) << 8 | Int(b[5])
        guard (1...Self.maxSize).contains(length), width > 0, height > 0 else { throw Malformed() }
        let kind: MediaPacket.Kind
        switch b[0] {
        case 0: kind = .video(isKey: b[1] & 1 != 0, isHEVC: b[1] & 2 != 0)
        case 1:
            guard length == width * height * 4 else { throw Malformed() }
            kind = .cursor
        default: throw Malformed()
        }
        var data = Data()
        data.reserveCapacity(length)
        packet = MediaPacket(kind: kind, width: width, height: height, data: data)
        remaining = length
    }

    mutating func append(_ payload: Data) throws -> MediaPacket? {
        guard packet != nil, !payload.isEmpty, payload.count <= remaining else { throw Malformed() }
        packet!.data.append(payload)
        remaining -= payload.count
        guard remaining == 0 else { return nil }
        defer { packet = nil }
        return packet
    }
}

/// 届いた映像を、AVSampleBufferDisplayLayer にそのまま渡せる形にする。
nonisolated struct VideoSampleBuilder {
    private var format: CMVideoFormatDescription?
    private var parameterSets: [[UInt8]] = []

    /// キーフレームが届くまでは nil を返す。
    mutating func sample(from packet: MediaPacket) -> CMSampleBuffer? {
        guard case .video(_, let isHEVC) = packet.kind else { return nil }
        var sets: [[UInt8]] = []
        var body = Data(capacity: packet.data.count + 16)
        packet.data.withUnsafeBytes { (bytes: UnsafeRawBufferPointer) in
            for range in Self.units(in: bytes) {
                let type = isHEVC ? bytes[range.lowerBound] >> 1 & 0x3F : bytes[range.lowerBound] & 0x1F
                if isHEVC ? (32...34).contains(type) : (7...8).contains(type) { // VPS, SPS, PPS
                    sets.append(Array(bytes[range]))
                } else if type != (isHEVC ? 35 : 9) { // 区切りは要らない
                    withUnsafeBytes(of: UInt32(range.count).bigEndian) { body.append(contentsOf: $0) }
                    body.append(contentsOf: bytes[range])
                }
            }
        }
        if !sets.isEmpty, sets != parameterSets {
            format = Self.format(sets, isHEVC: isHEVC)
            parameterSets = sets
        }
        guard let format, !body.isEmpty else { return nil }

        var block: CMBlockBuffer?
        guard CMBlockBufferCreateWithMemoryBlock(allocator: nil, memoryBlock: nil, blockLength: body.count, blockAllocator: nil,
                                                 customBlockSource: nil, offsetToData: 0, dataLength: body.count,
                                                 flags: kCMBlockBufferAssureMemoryNowFlag, blockBufferOut: &block) == noErr, let block,
              body.withUnsafeBytes({ CMBlockBufferReplaceDataBytes(with: $0.baseAddress!, blockBuffer: block, offsetIntoDestination: 0, dataLength: body.count) }) == noErr
        else { return nil }
        var sample: CMSampleBuffer?
        var size = body.count
        var timing = CMSampleTimingInfo(duration: .invalid, presentationTimeStamp: CMClockGetTime(CMClockGetHostTimeClock()), decodeTimeStamp: .invalid)
        guard CMSampleBufferCreateReady(allocator: nil, dataBuffer: block, formatDescription: format, sampleCount: 1, sampleTimingEntryCount: 1,
                                        sampleTimingArray: &timing, sampleSizeEntryCount: 1, sampleSizeArray: &size, sampleBufferOut: &sample) == noErr,
              let sample else { return nil }
        // 時刻に合わせず、復号でき次第すぐに表示する
        if let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: true) as? [NSMutableDictionary] {
            attachments.first?[kCMSampleAttachmentKey_DisplayImmediately as String] = true
        }
        return sample
    }

    /// 開始符号(00 00 01)で区切られた範囲。直前の 0 は含めない。
    static func units(in bytes: UnsafeRawBufferPointer) -> [Range<Int>] {
        var result: [Range<Int>] = []
        var start: Int?
        var i = 0
        func close(at end: Int) {
            guard let start else { return }
            var end = end
            while end > start, bytes[end - 1] == 0 { end -= 1 }
            if end > start { result.append(start..<end) }
        }
        while i + 2 < bytes.count {
            if bytes[i + 2] > 1 {
                i += 3
            } else if bytes[i] == 0, bytes[i + 1] == 0, bytes[i + 2] == 1 {
                close(at: i)
                start = i + 3
                i += 3
            } else {
                i += 1
            }
        }
        close(at: bytes.count)
        return result
    }

    private static func format(_ sets: [[UInt8]], isHEVC: Bool) -> CMVideoFormatDescription? {
        // 中身を 1 つの連続した領域に置き、それぞれの先頭を渡す
        let joined = sets.flatMap { $0 }
        return joined.withUnsafeBufferPointer { all in
            guard let base = all.baseAddress else { return nil }
            var pointers: [UnsafePointer<UInt8>] = [], sizes: [Int] = [], offset = 0
            for set in sets {
                pointers.append(base + offset)
                sizes.append(set.count)
                offset += set.count
            }
            var format: CMVideoFormatDescription?
            let status = isHEVC
                ? CMVideoFormatDescriptionCreateFromHEVCParameterSets(allocator: nil, parameterSetCount: sets.count, parameterSetPointers: pointers,
                                                                      parameterSetSizes: sizes, nalUnitHeaderLength: 4, extensions: nil, formatDescriptionOut: &format)
                : CMVideoFormatDescriptionCreateFromH264ParameterSets(allocator: nil, parameterSetCount: sets.count, parameterSetPointers: pointers,
                                                                      parameterSetSizes: sizes, nalUnitHeaderLength: 4, formatDescriptionOut: &format)
            return status == noErr ? format : nil
        }
    }
}
