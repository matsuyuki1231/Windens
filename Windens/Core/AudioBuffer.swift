import Foundation
import os

/// Windows から届く音の形式。Windows 側の Windens.Core/Audio.cs と対になっている。
nonisolated enum AudioFormat {
    static let sampleRate = 48_000.0
    static let frameSize = 4 // 16 ビット整数、リトルエンディアン、左右交互
}

/// 届いた音をためて、途切れないように取り出す。
///
/// 通信の揺れに合わせてためる量を増減し、Windows と Mac の時計の進み方のわずかな違いは、再生の速さを 0.5% 以内で変えて吸収する。
nonisolated struct AudioBuffer {
    private static let capacity = 1 << 16
    private static let mask = capacity - 1
    private static let fadeLength = 240.0
    static let minTarget = 0.03 * AudioFormat.sampleRate
    static let maxTarget = 0.15 * AudioFormat.sampleRate
    private static let step = 0.02 * AudioFormat.sampleRate

    private var left = [Float](repeating: 0, count: capacity)
    private var right = [Float](repeating: 0, count: capacity)
    /// 書き込んだフレーム数と、読み取った位置。配列の中の位置は capacity で割った余り。
    private var written = 0
    private var position = 0.0
    private var isPlaying = false
    private var average = 0.0
    private var gain = 0.0
    private var last: (left: Float, right: Float) = (0, 0)
    private var sinceUnderrun = Double.infinity
    private var steady = 0.0

    /// ためておく量(フレーム)。途切れると増やし、安定していれば少しずつ減らす。
    private(set) var target = 0.04 * AudioFormat.sampleRate

    var level: Double { Double(written) - position }

    mutating func write(_ data: Data) {
        // 何も鳴っていなかっただけなら間が空く。すぐ後に届いたのなら、通信が遅れて途切れたとみなす
        if !isPlaying, sinceUnderrun < 0.5 * AudioFormat.sampleRate {
            target = min(target + Self.step, Self.maxTarget)
            sinceUnderrun = .infinity
        }
        data.withUnsafeBytes { bytes in
            func sample(_ offset: Int) -> Float { Float(Int16(littleEndian: bytes.loadUnaligned(fromByteOffset: offset, as: Int16.self))) / 32768 }
            for offset in stride(from: 0, to: bytes.count - AudioFormat.frameSize + 1, by: AudioFormat.frameSize) {
                left[written & Self.mask] = sample(offset)
                right[written & Self.mask] = sample(offset + 2)
                written += 1
            }
        }
        // 遅れて一度に届いた分は捨てて、遅延が積み重ならないようにする
        if level > target + 0.15 * AudioFormat.sampleRate {
            position = Double(written) - target
            average = target
            gain = 0
        }
    }

    /// count フレームを取り出す。足りない分は無音にする。音声用のスレッドから呼ぶので、メモリを確保しない。
    mutating func read(_ count: Int, left outLeft: UnsafeMutablePointer<Float>, right outRight: UnsafeMutablePointer<Float>) {
        // 機器が一度に読み取る量より少ないと、毎回途切れてしまう
        let goal = max(target, Double(count) + 0.01 * AudioFormat.sampleRate)
        if !isPlaying, level >= goal {
            isPlaying = true
            position = Double(written) - goal // 鳴らし始めるまでにたまった分は、遅延になるので捨てる
            average = goal
            gain = 0
            steady = 0
        }
        average += (level - average) * 0.02
        let rate = 1 + min(max((average - goal) / goal * 0.005, -0.005), 0.005)
        for i in 0..<count {
            let index = Int(position)
            // 補間に前後の値を使う
            if isPlaying, index + 2 >= written { isPlaying = false; sinceUnderrun = 0 }
            guard isPlaying else {
                // 急に 0 にすると雑音になるので、最後の値から滑らかに下げる
                last = (last.left * 0.98, last.right * 0.98)
                (outLeft[i], outRight[i]) = last
                continue
            }
            let t = Float(position - Double(index))
            gain = min(gain + 1 / Self.fadeLength, 1)
            last = (Self.interpolate(left, index, t) * Float(gain), Self.interpolate(right, index, t) * Float(gain))
            (outLeft[i], outRight[i]) = last
            position += rate
        }
        if isPlaying {
            steady += Double(count)
            if steady > 30 * AudioFormat.sampleRate {
                steady = 0
                target = max(target - Self.step / 2, Self.minTarget)
            }
        } else {
            sinceUnderrun += Double(count)
        }
    }

    private static func interpolate(_ samples: [Float], _ index: Int, _ t: Float) -> Float {
        let a = samples[max(index - 1, 0) & mask], b = samples[index & mask], c = samples[(index + 1) & mask], d = samples[(index + 2) & mask]
        return b + 0.5 * t * (c - a + t * (2 * a - 5 * b + 4 * c - d + t * (3 * (b - c) + d - a)))
    }
}

/// 受信するスレッドと、音声用のスレッドの両方から使う。
nonisolated final class SharedAudioBuffer: Sendable {
    private let state = OSAllocatedUnfairLock(initialState: AudioBuffer())

    func write(_ data: Data) { state.withLock { $0.write(data) } }

    func read(_ count: Int, left: UnsafeMutablePointer<Float>, right: UnsafeMutablePointer<Float>) {
        state.withLockUnchecked { $0.read(count, left: left, right: right) }
    }
}
