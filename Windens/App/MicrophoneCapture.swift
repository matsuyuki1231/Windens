import CoreAudio
import Foundation
import Observation

/// Mac のマイクから音を取り込む。
@Observable final class MicrophoneCapture {
    private(set) var inputs: [AudioEndpoint] = []
    private(set) var error: String?
    private(set) var isRunning = false

    /// 使うマイク。nil なら Mac の設定に従う。つながっていない間も Mac の設定に従う。
    var inputID: String? { didSet { if inputID != oldValue { refresh() } } }

    @ObservationIgnored private var send: (@Sendable (Data) -> Void)?
    @ObservationIgnored private var active: (device: AudioDeviceID, rate: Double, proc: AudioDeviceIOProcID)?
    @ObservationIgnored private var rateListener: AudioObjectPropertyListenerBlock?

    init() {
        HardwareAudio.observe([kAudioHardwarePropertyDevices, kAudioHardwarePropertyDefaultInputDevice]) { [weak self] in self?.refresh() }
        inputs = HardwareAudio.devices(.input).map(\.endpoint)
    }

    func start(_ send: @escaping @Sendable (Data) -> Void) {
        stopDevice()
        self.send = send
        refresh()
    }

    func stop() {
        send = nil
        stopDevice()
        error = nil
    }

    private func refresh() {
        let found = HardwareAudio.devices(.input)
        let list = found.map(\.endpoint)
        if list != inputs { inputs = list }
        guard let send else { return }
        guard let device = found.first(where: { $0.endpoint.id == inputID })?.device ?? HardwareAudio.defaultDevice(.input),
              let rate = HardwareAudio.sampleRate(device) else {
            stopDevice()
            error = "Macにマイクがありません。"
            return
        }
        if active?.device != device || active?.rate != rate { startDevice(device, rate: rate, send) }
    }

    private func startDevice(_ device: AudioDeviceID, rate: Double, _ send: @escaping @Sendable (Data) -> Void) {
        stopDevice()
        guard let proc = Self.makeProc(device, rate: rate, send) else { error = "選んだマイクを使えませんでした。"; return }
        // Bluetooth の機器は、使い始めるとサンプルレートが変わる
        let listener: AudioObjectPropertyListenerBlock = { [weak self] _, _ in MainActor.assumeIsolated { self?.refresh() } }
        var address = HardwareAudio.address(kAudioDevicePropertyNominalSampleRate)
        AudioObjectAddPropertyListenerBlock(device, &address, .main, listener)
        rateListener = listener
        active = (device, rate, proc)
        guard AudioDeviceStart(device, proc) == noErr else {
            stopDevice()
            error = "選んだマイクを使えませんでした。"
            return
        }
        isRunning = true
        error = nil
    }

    private func stopDevice() {
        guard let (device, _, proc) = active else { return }
        active = nil
        isRunning = false
        AudioDeviceStop(device, proc)
        AudioDeviceDestroyIOProcID(device, proc)
        if let rateListener {
            var address = HardwareAudio.address(kAudioDevicePropertyNominalSampleRate)
            AudioObjectRemovePropertyListenerBlock(device, &address, .main, rateListener)
        }
        rateListener = nil
    }

    /// 専用のキューで呼ばれるので、MainActor の外で作る。
    private nonisolated static func makeProc(_ device: AudioDeviceID, rate: Double, _ send: @escaping @Sendable (Data) -> Void) -> AudioDeviceIOProcID? {
        guard let encoder = MicrophoneEncoder(sampleRate: rate) else { return nil }
        var proc: AudioDeviceIOProcID?
        let queue = DispatchQueue(label: "windens.microphone", qos: .userInteractive)
        let status = AudioDeviceCreateIOProcIDWithBlock(&proc, device, queue) { _, input, _, _, _ in
            // 複数の流れに分かれている機器では、最初のものを使う
            guard let buffer = UnsafeMutableAudioBufferListPointer(UnsafeMutablePointer(mutating: input)).first(where: { $0.mNumberChannels > 0 }),
                  let data = buffer.mData else { return }
            let samples = UnsafeBufferPointer(start: data.assumingMemoryBound(to: Float.self), count: Int(buffer.mDataByteSize) / MemoryLayout<Float>.size)
            send(encoder.encode(MicrophoneEncoder.mono(Array(samples), channels: Int(buffer.mNumberChannels))))
        }
        return status == noErr ? proc : nil
    }
}
