import AVFoundation

/// マイクの音を、Windows に送る形式(AudioFormat)にそろえる。1 つのスレッドから使う。
nonisolated final class MicrophoneEncoder {
    private let input: AVAudioFormat
    private let output: AVAudioFormat
    private let converter: AVAudioConverter?

    init?(sampleRate: Double) {
        guard let input = AVAudioFormat(standardFormatWithSampleRate: sampleRate, channels: 1),
              let output = AVAudioFormat(standardFormatWithSampleRate: AudioFormat.sampleRate, channels: 1) else { return nil }
        (self.input, self.output) = (input, output)
        if sampleRate == AudioFormat.sampleRate {
            converter = nil
        } else {
            guard let converter = AVAudioConverter(from: input, to: output) else { return nil }
            converter.primeMethod = .none // 先の音を待たず、遅延を増やさない
            self.converter = converter
        }
    }

    /// 左右交互などに並んだ音を 1 本にまとめる。片方だけにマイクをつないだ機器でも聞こえるよう、先頭の 2 つを足す。
    static func mono(_ samples: [Float], channels: Int) -> [Float] {
        guard channels > 1 else { return samples }
        return stride(from: 0, to: samples.count - channels + 1, by: channels).map { samples[$0] + samples[$0 + 1] }
    }

    func encode(_ samples: [Float]) -> Data {
        guard !samples.isEmpty else { return Data() }
        guard let converter else { return pack(samples) }
        guard let source = AVAudioPCMBuffer(pcmFormat: input, frameCapacity: AVAudioFrameCount(samples.count)),
              let result = AVAudioPCMBuffer(pcmFormat: output, frameCapacity: AVAudioFrameCount(Double(samples.count) * output.sampleRate / input.sampleRate) + 256)
        else { return Data() }
        source.frameLength = source.frameCapacity
        samples.withUnsafeBufferPointer { source.floatChannelData![0].update(from: $0.baseAddress!, count: samples.count) }
        nonisolated(unsafe) var pending: AVAudioPCMBuffer? = source
        converter.convert(to: result, error: nil) { _, status in
            defer { pending = nil }
            status.pointee = pending == nil ? .noDataNow : .haveData
            return pending
        }
        return pack(UnsafeBufferPointer(start: result.floatChannelData![0], count: Int(result.frameLength)))
    }

    private func pack(_ samples: some Collection<Float>) -> Data {
        var packed = [Int16]()
        packed.reserveCapacity(samples.count * 2)
        for sample in samples {
            let value = Int16(min(max(sample, -1), 1) * 32767).littleEndian
            packed.append(value)
            packed.append(value)
        }
        return packed.withUnsafeBytes { Data($0) }
    }
}
