import CoreAudio
import Foundation

nonisolated struct AudioEndpoint: Identifiable, Hashable, Sendable {
    /// つなぎ直しても変わらない識別子。
    var id: String
    var name: String
}

/// Mac の音声機器の一覧と状態 (Core Audio)。
nonisolated enum HardwareAudio {
    enum Direction {
        case input, output
        var scope: AudioObjectPropertyScope { self == .input ? kAudioObjectPropertyScopeInput : kAudioObjectPropertyScopeOutput }
        var defaultSelector: AudioObjectPropertySelector {
            self == .input ? kAudioHardwarePropertyDefaultInputDevice : kAudioHardwarePropertyDefaultOutputDevice
        }
    }

    /// 機器の抜き差しや、既定の機器の変更を知らせる。アプリが終わるまで続く。
    static func observe(_ selectors: [AudioObjectPropertySelector], _ changed: @escaping @MainActor () -> Void) {
        for selector in selectors {
            var address = address(selector)
            AudioObjectAddPropertyListenerBlock(AudioObjectID(kAudioObjectSystemObject), &address, .main) { _, _ in
                MainActor.assumeIsolated { changed() }
            }
        }
    }

    /// 1 秒あたりのサンプル数。
    static func sampleRate(_ id: AudioDeviceID) -> Double? {
        var address = address(kAudioDevicePropertyNominalSampleRate), value = 0.0, size = UInt32(MemoryLayout<Double>.size)
        return AudioObjectGetPropertyData(id, &address, 0, nil, &size, &value) == noErr && value > 0 ? value : nil
    }

    static func address(_ selector: AudioObjectPropertySelector, _ scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal) -> AudioObjectPropertyAddress {
        AudioObjectPropertyAddress(mSelector: selector, mScope: scope, mElement: kAudioObjectPropertyElementMain)
    }

    static func defaultDevice(_ direction: Direction) -> AudioDeviceID? {
        var id = AudioDeviceID(kAudioObjectUnknown), size = UInt32(MemoryLayout<AudioDeviceID>.size)
        var address = address(direction.defaultSelector)
        guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &size, &id) == noErr,
              id != kAudioObjectUnknown else { return nil }
        return id
    }

    static func devices(_ direction: Direction) -> [(device: AudioDeviceID, endpoint: AudioEndpoint)] {
        let system = AudioObjectID(kAudioObjectSystemObject)
        var address = address(kAudioHardwarePropertyDevices), size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(system, &address, 0, nil, &size) == noErr else { return [] }
        var ids = [AudioDeviceID](repeating: 0, count: Int(size) / MemoryLayout<AudioDeviceID>.size)
        guard AudioObjectGetPropertyData(system, &address, 0, nil, &size, &ids) == noErr else { return [] }
        return ids.prefix(Int(size) / MemoryLayout<AudioDeviceID>.size).compactMap { id in
            var streams = Self.address(kAudioDevicePropertyStreams, direction.scope), streamSize: UInt32 = 0
            guard AudioObjectGetPropertyDataSize(id, &streams, 0, nil, &streamSize) == noErr, streamSize > 0,
                  number(id, kAudioDevicePropertyIsHidden) != 1,
                  let uid = string(id, kAudioDevicePropertyDeviceUID), let name = string(id, kAudioObjectPropertyName) else { return nil }
            return (id, AudioEndpoint(id: uid, name: name))
        }
    }

    private static func number(_ id: AudioDeviceID, _ selector: AudioObjectPropertySelector) -> UInt32? {
        var address = address(selector), value: UInt32 = 0, size = UInt32(MemoryLayout<UInt32>.size)
        return AudioObjectGetPropertyData(id, &address, 0, nil, &size, &value) == noErr ? value : nil
    }

    private static func string(_ id: AudioDeviceID, _ selector: AudioObjectPropertySelector) -> String? {
        var address = address(selector), value: Unmanaged<CFString>?, size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        guard AudioObjectGetPropertyData(id, &address, 0, nil, &size, &value) == noErr else { return nil }
        return value?.takeRetainedValue() as String?
    }
}
