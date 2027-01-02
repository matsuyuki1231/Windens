import Foundation
import Testing
@testable import WindensCore

@Suite struct AudioTests {
    private static let packet = 480

    /// 440Hz の正弦波を、続きの位置から作る。
    private func tone(_ start: Int, _ count: Int = packet) -> Data {
        var data = Data(capacity: count * 4)
        for i in start..<(start + count) {
            let value = Int16(sin(Double(i) * 2 * .pi * 440 / 48_000) * 16_000)
            withUnsafeBytes(of: value.littleEndian) { data.append(contentsOf: $0) }
            withUnsafeBytes(of: (-value).littleEndian) { data.append(contentsOf: $0) }
        }
        return data
    }

    private func read(_ buffer: inout AudioBuffer, _ count: Int = packet) -> (left: [Float], right: [Float]) {
        var left = [Float](repeating: 9, count: count), right = left
        left.withUnsafeMutableBufferPointer { l in
            right.withUnsafeMutableBufferPointer { r in buffer.read(count, left: l.baseAddress!, right: r.baseAddress!) }
        }
        return (left, right)
    }

    @Test func waitsThenPlaysWithoutGaps() {
        var buffer = AudioBuffer()
        #expect(read(&buffer).left.allSatisfy { $0 == 0 })
        for i in 0..<5 { buffer.write(tone(i * Self.packet)) }
        var output: [Float] = []
        for i in 5..<500 {
            let (left, right) = read(&buffer)
            #expect(zip(left, right).allSatisfy { $0 == -$1 })
            output += left
            buffer.write(tone(i * Self.packet))
        }
        // 波形が飛べば、隣との差が正弦波ではありえない大きさになる
        let largest = zip(output, output.dropFirst()).map { abs($0 - $1) }.max()!
        #expect(largest < 0.03)
        #expect(output.suffix(4800).max()! > 0.47)
    }

    /// Windows の時計が 0.1% 速くても遅くても、ためる量が増え続けたり尽きたりしない。
    @Test(arguments: [-0.001, 0.001]) func followsClockDrift(drift: Double) {
        var buffer = AudioBuffer()
        for i in 0..<5 { buffer.write(tone(i * Self.packet)) }
        var sent = 5 * Self.packet, due = Double(sent), largest: Float = 0, previous: Float = 0
        for _ in 0..<6_000 { // 1 分
            due += Double(Self.packet) * (1 + drift)
            let count = Int(due) - sent
            buffer.write(tone(sent, count))
            sent += count
            for value in read(&buffer).left {
                largest = max(largest, abs(value - previous))
                previous = value
            }
        }
        #expect(largest < 0.03)
        #expect(buffer.level > 480 && buffer.level < AudioBuffer.maxTarget)
    }

    @Test func growsOnJitterButNotOnSilence() {
        var buffer = AudioBuffer()
        let initial = buffer.target
        for i in 0..<5 { buffer.write(tone(i * Self.packet)) }
        for _ in 0..<200 { _ = read(&buffer) } // 2 秒間、何も鳴らなかった
        buffer.write(tone(0))
        #expect(buffer.target == initial)

        for i in 1..<6 { buffer.write(tone(i * Self.packet)) }
        for _ in 0..<12 { _ = read(&buffer) } // 通信が少しだけ止まった
        buffer.write(tone(0))
        #expect(buffer.target > initial)
    }

    @Test(arguments: [480, 4096]) func startsWithoutExtraDelay(count: Int) {
        var buffer = AudioBuffer()
        for i in 0..<15 { buffer.write(tone(i * Self.packet)) } // 機器の準備中に 150 ミリ秒分が届いた
        #expect(read(&buffer, count).left.suffix(100).contains { $0 != 0 })
        #expect(buffer.level <= buffer.target)
        #expect(buffer.level >= 479) // 読み取る量が大きくても尽きない
    }

    @Test func dropsBacklog() {
        var buffer = AudioBuffer()
        for i in 0..<300 { buffer.write(tone(i * Self.packet)) } // 3 秒分が一度に届いた
        #expect(buffer.level <= buffer.target + 0.15 * 48_000)
        #expect(read(&buffer).left.allSatisfy { abs($0) <= 1 })
        buffer.write(Data([1, 2, 3])) // 半端な長さでも壊れない
    }

    /// 機器のサンプルレートが何であっても、48kHz にそろえて送る。
    @Test(arguments: [16_000.0, 44_100, 48_000, 96_000]) func encodesMicrophone(rate: Double) throws {
        let encoder = try #require(MicrophoneEncoder(sampleRate: rate))
        var data = Data()
        for block in 0..<100 { // 1 秒
            let count = Int(rate / 100)
            data += encoder.encode((0..<count).map { Float(sin(Double(block * count + $0) * 2 * .pi * 440 / rate) * 0.5) })
        }
        #expect(data.count % 4 == 0)
        #expect(abs(data.count / 4 - 48_000) < 1_000)
        let samples = data.withUnsafeBytes { Array($0.bindMemory(to: Int16.self)) }
        #expect(stride(from: 0, to: samples.count, by: 2).allSatisfy { samples[$0] == samples[$0 + 1] })
        let steady = stride(from: 9_600, to: samples.count - 9_600, by: 2).map { Int(samples[$0]) }
        #expect(abs(steady.max()! - 16_384) < 400)
        #expect(zip(steady, steady.dropFirst()).allSatisfy { abs($0 - $1) < 1_100 }) // 塊の継ぎ目で途切れない
        let loud = encoder.encode([Float](repeating: 3, count: Int(rate / 10))) // 振り切れても裏返らない
        #expect(loud.suffix(400).withUnsafeBytes { $0.bindMemory(to: Int16.self).allSatisfy { $0 > 30_000 } })
    }

    @Test func mixesMicrophoneChannels() {
        #expect(MicrophoneEncoder.mono([0.1, 0.2, 0.3], channels: 1) == [0.1, 0.2, 0.3])
        // 片方だけにマイクをつないだ機器でも聞こえるよう、先頭の 2 つを足す。残りは使わない
        #expect(MicrophoneEncoder.mono([0.5, 0, 9, 0.25, 0.25, 9], channels: 3) == [0.5, 0.5])
    }
}
