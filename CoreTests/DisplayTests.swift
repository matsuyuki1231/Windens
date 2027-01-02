import CoreMedia
import Foundation
import Testing
import VideoToolbox
@testable import WindensCore

@Suite struct DisplayTests {
    @Test func escapeTapAndHold() {
        var esc = EscapeHold()
        let r1 = esc.keyDown(hasModifiers: false, isRepeat: false)
        #expect(r1 == .wait(1))
        let r2 = esc.keyDown(hasModifiers: false, isRepeat: true)
        #expect(r2 == .swallow)
        let r3 = esc.keyUp()
        #expect(r3 == .tap)
        let r11 = esc.expired(1)
        #expect(!r11) // 離した後に時間が来ても、メニューは開かない

        let r4 = esc.keyDown(hasModifiers: false, isRepeat: false)
        #expect(r4 == .wait(2))
        let r12 = esc.expired(1)
        #expect(!r12)
        let r13 = esc.expired(2)
        #expect(r13)
        let r5 = esc.keyDown(hasModifiers: false, isRepeat: true)
        #expect(r5 == .swallow) // 開いたメニューが、そのまま閉じない
        let r6 = esc.keyUp()
        #expect(r6 == .swallow)
        #expect(esc.isIdle)
    }

    @Test func escapeWithOtherKeys() {
        var esc = EscapeHold()
        let r7 = esc.keyDown(hasModifiers: true, isRepeat: false)
        #expect(r7 == .pass) // Ctrl+Shift+Esc
        let r8 = esc.keyUp()
        #expect(r8 == .pass)
        _ = esc.keyDown(hasModifiers: false, isRepeat: false)
        let r14 = esc.interrupt()
        #expect(r14)
        let r15 = esc.interrupt()
        #expect(!r15)
        let r16 = esc.expired(1)
        #expect(!r16)
        let r9 = esc.keyUp()
        #expect(r9 == .pass)
        _ = esc.keyDown(hasModifiers: false, isRepeat: false)
        esc.reset()
        let r10 = esc.keyUp()
        #expect(r10 == .swallow)
    }

    @Test func captivePointerStaysOnWindows() {
        func monitor(_ id: String, _ x: Int, _ w: Int, _ h: Int) -> WinMonitor {
            WinMonitor(id: id, name: id, x: x, y: 0, width: w, height: h, scale: 1, primary: x == 0)
        }
        var engine = PointerEngine()
        engine.layout = DisplayLayout(macScreens: [CGRect(x: 0, y: 0, width: 1512, height: 982)],
                                      monitors: [monitor("1", 0, 1920, 1080), monitor("9", 1920, 3024, 1900)], origin: .zero, scale: 0.5)
        engine.isCaptive = true
        let r17 = engine.enter(at: CGPoint(x: 3432, y: 950))
        #expect(r17 == CGPoint(x: 3432, y: 950))
        for i in 0..<50 {
            guard case .move = engine.remoteMove(delta: CGVector(dx: 500, dy: 0), buttonsDown: false, time: Double(i) * 0.01) else {
                Issue.record("left"); return
            }
        }
        #expect(engine.remotePosition?.x == 4943)
        // 実モニターへは、そのまま移れる
        _ = engine.remoteMove(delta: CGVector(dx: -2000, dy: -400), buttonsDown: false, time: 1)
        #expect(engine.remotePosition.map { $0.x < 1920 } == true)
        let r18 = engine.enter(at: CGPoint(x: 99999, y: -5))
        #expect(r18 == CGPoint(x: 4943, y: 0))
    }

    @Test func rejectsMalformedMedia() throws {
        func start(_ kind: UInt8, _ length: Int) -> Data { Data([kind, 0, 0, 2, 0, 1]) + Wire.int32(length) }
        var receiver = MediaReceiver()
        #expect(throws: MediaReceiver.Malformed.self) { try receiver.start(start(1, 7)) } // 大きさと合わない
        #expect(throws: MediaReceiver.Malformed.self) { try receiver.start(start(0, MediaReceiver.maxSize + 1)) }
        #expect(throws: MediaReceiver.Malformed.self) { _ = try receiver.append(Data([1])) }
        try receiver.start(start(0, 3))
        let partial = try receiver.append(Data([1, 2]))
        #expect(partial == nil)
        #expect(throws: MediaReceiver.Malformed.self) { _ = try receiver.append(Data([3, 4])) }
        let whole = try receiver.append(Data([3]))
        #expect(whole?.data == Data([1, 2, 3]))
        let position = try CursorPosition(Data([1]) + Wire.int32(-7) + Wire.int32(8))
        #expect(position == CursorPosition(isVisible: true, x: -7, y: 8))
    }

    /// 実際に圧縮した映像を Windows と同じ形式(Annex B)にし、組み立てたものが復号できることを確かめる。
    @Test(arguments: [kCMVideoCodecType_HEVC, kCMVideoCodecType_H264]) func decodesAnnexB(codec: CMVideoCodecType) throws {
        let isHEVC = codec == kCMVideoCodecType_HEVC
        let encoded = try encode(codec, frames: 3)
        var builder = VideoSampleBuilder()
        let early = builder.sample(from: encoded[1])
        #expect(early == nil) // キーフレームより先には表示できない
        var session: VTDecompressionSession?
        for packet in encoded {
            let built = builder.sample(from: packet)
            let sample = try #require(built)
            let format = try #require(CMSampleBufferGetFormatDescription(sample))
            #expect(CMVideoFormatDescriptionGetDimensions(format).width == 640)
            if session == nil {
                #expect(VTDecompressionSessionCreate(allocator: nil, formatDescription: format, decoderSpecification: nil, imageBufferAttributes: nil,
                                                     outputCallback: nil, decompressionSessionOut: &session) == noErr)
            }
            var decoded = false
            #expect(VTDecompressionSessionDecodeFrame(try #require(session), sampleBuffer: sample, flags: [], infoFlagsOut: nil) { status, _, image, _, _ in
                decoded = status == noErr && image != nil
            } == noErr)
            #expect(decoded, "HEVC: \(isHEVC)")
        }
    }

    private func encode(_ codec: CMVideoCodecType, frames: Int) throws -> [MediaPacket] {
        let isHEVC = codec == kCMVideoCodecType_HEVC
        var created: VTCompressionSession?
        #expect(VTCompressionSessionCreate(allocator: nil, width: 640, height: 480, codecType: codec, encoderSpecification: nil, imageBufferAttributes: nil,
                                           compressedDataAllocator: nil, outputCallback: nil, refcon: nil, compressionSessionOut: &created) == noErr)
        let session = try #require(created)
        VTSessionSetProperty(session, key: kVTCompressionPropertyKey_AllowFrameReordering, value: kCFBooleanFalse)
        var result: [MediaPacket] = []
        for i in 0..<frames {
            var pixels: CVPixelBuffer?
            CVPixelBufferCreate(nil, 640, 480, kCVPixelFormatType_32BGRA, nil, &pixels)
            let buffer = try #require(pixels)
            CVPixelBufferLockBaseAddress(buffer, [])
            memset(CVPixelBufferGetBaseAddress(buffer), Int32(i * 60 + 20), CVPixelBufferGetDataSize(buffer))
            CVPixelBufferUnlockBaseAddress(buffer, [])
            VTCompressionSessionEncodeFrame(session, imageBuffer: buffer, presentationTimeStamp: CMTime(value: Int64(i), timescale: 60), duration: .invalid,
                                            frameProperties: nil, infoFlagsOut: nil) { _, _, sample in
                guard let sample, let format = CMSampleBufferGetFormatDescription(sample), let block = CMSampleBufferGetDataBuffer(sample) else { return }
                let code = Data([0, 0, 0, 1])
                var data = Data()
                if i == 0 {
                    var index = 0, pointer: UnsafePointer<UInt8>?, size = 0
                    while (isHEVC
                        ? CMVideoFormatDescriptionGetHEVCParameterSetAtIndex(format, parameterSetIndex: index, parameterSetPointerOut: &pointer, parameterSetSizeOut: &size, parameterSetCountOut: nil, nalUnitHeaderLengthOut: nil)
                        : CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, parameterSetIndex: index, parameterSetPointerOut: &pointer, parameterSetSizeOut: &size, parameterSetCountOut: nil, nalUnitHeaderLengthOut: nil)) == noErr {
                        data += code + Data(bytes: pointer!, count: size)
                        index += 1
                    }
                }
                var body = Data(count: CMBlockBufferGetDataLength(block))
                _ = body.withUnsafeMutableBytes { CMBlockBufferCopyDataBytes(block, atOffset: 0, dataLength: $0.count, destination: $0.baseAddress!) }
                var offset = 0
                while offset < body.count {
                    let length = body[offset..<offset + 4].reduce(0) { $0 << 8 | Int($1) }
                    data += code + body[(offset + 4)..<(offset + 4 + length)]
                    offset += 4 + length
                }
                result.append(MediaPacket(kind: .video(isKey: i == 0, isHEVC: isHEVC), width: 640, height: 480, data: data))
            }
            VTCompressionSessionCompleteFrames(session, untilPresentationTimeStamp: .invalid)
        }
        #expect(result.count == frames)
        return result
    }
}
