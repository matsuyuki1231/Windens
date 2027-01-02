import AVFoundation
import CoreAudio
import Observation

/// Windows の音を、Mac のスピーカーやイヤホンで鳴らす。
@Observable final class AudioPlayer {
    private(set) var outputs: [AudioEndpoint] = []
    private(set) var error: String?

    /// 鳴らす先。nil なら Mac の設定に従う。つながっていない間も Mac の設定に従う。
    var outputID: String? { didSet { if outputID != oldValue { refresh() } } }
    var volume = 1.0 { didSet { engine?.mainMixerNode.outputVolume = Float(volume) } }

    @ObservationIgnored private(set) var buffer = SharedAudioBuffer()
    @ObservationIgnored private var engine: AVAudioEngine?
    @ObservationIgnored private var device: AudioDeviceID?
    @ObservationIgnored private var isOn = false
    @ObservationIgnored private var observer: NSObjectProtocol?

    init() {
        HardwareAudio.observe([kAudioHardwarePropertyDevices, kAudioHardwarePropertyDefaultOutputDevice]) { [weak self] in self?.refresh() }
        outputs = HardwareAudio.devices(.output).map(\.endpoint)
    }

    /// 新しい接続のために始める。以後の音は buffer に書き込む。
    func start() {
        stop()
        buffer = SharedAudioBuffer()
        isOn = true
        refresh()
    }

    func stop() {
        isOn = false
        stopEngine()
        error = nil
    }

    private func refresh() {
        let found = HardwareAudio.devices(.output)
        let list = found.map(\.endpoint)
        if list != outputs { outputs = list }
        guard isOn else { return }
        let wanted = found.first { $0.endpoint.id == outputID }?.device ?? HardwareAudio.defaultDevice(.output)
        if wanted != device || engine?.isRunning != true { startEngine(on: wanted) }
    }

    private func startEngine(on wanted: AudioDeviceID?) {
        stopEngine()
        guard var wanted else { error = "Macに音声の出力先がありません。"; return }
        let engine = AVAudioEngine()
        guard let unit = engine.outputNode.audioUnit,
              AudioUnitSetProperty(unit, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0,
                                   &wanted, UInt32(MemoryLayout<AudioDeviceID>.size)) == noErr,
              let format = AVAudioFormat(standardFormatWithSampleRate: AudioFormat.sampleRate, channels: 2)
        else { error = "選んだ出力先で音を鳴らせませんでした。"; return }
        let source = Self.source(buffer, format: format)
        engine.attach(source)
        engine.connect(source, to: engine.mainMixerNode, format: format)
        engine.mainMixerNode.outputVolume = Float(volume)
        do { try engine.start() } catch {
            self.error = "選んだ出力先で音を鳴らせませんでした。"
            return
        }
        self.engine = engine
        device = wanted
        error = nil
        // サンプルレートなどが変わると止まるので、作り直す
        observer = NotificationCenter.default.addObserver(forName: .AVAudioEngineConfigurationChange, object: engine, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.refresh() }
        }
    }

    private func stopEngine() {
        if let observer { NotificationCenter.default.removeObserver(observer) }
        observer = nil
        engine?.stop()
        engine = nil
        device = nil
    }

    /// 音声用のスレッドから呼ばれるので、MainActor の外で作る。
    private nonisolated static func source(_ buffer: SharedAudioBuffer, format: AVAudioFormat) -> AVAudioSourceNode {
        AVAudioSourceNode(format: format) { _, _, count, list in
            let buffers = UnsafeMutableAudioBufferListPointer(list)
            guard buffers.count == 2, let left = buffers[0].mData, let right = buffers[1].mData else { return kAudioUnitErr_FormatNotSupported }
            buffer.read(Int(count), left: left.assumingMemoryBound(to: Float.self), right: right.assumingMemoryBound(to: Float.self))
            return noErr
        }
    }
}
