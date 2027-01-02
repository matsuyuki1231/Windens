import CommonCrypto
import CoreGraphics
import CryptoKit
import Foundation

// 通信仕様は docs/protocol.md を参照。Windows 側の Windens.Core/Protocol.cs と対になっている。

nonisolated enum FrameType: UInt8, Sendable {
    case json = 0x01, ping = 0x02, pong = 0x03
    case enter = 0x10, leave = 0x11, mouseMove = 0x12, mouseButton = 0x13, wheel = 0x14, key = 0x15
    case clipboardStart = 0x20, clipboardData = 0x21
    case fileOffer = 0x30, fileList = 0x31, fileRead = 0x32, fileData = 0x33
    case mediaStart = 0x40, mediaData = 0x41, cursorMove = 0x42, mediaAck = 0x43
    case audioData = 0x50
}

nonisolated struct WinMonitor: Codable, Equatable, Identifiable, Sendable {
    var id: String
    var name: String
    var x: Int
    var y: Int
    var width: Int
    var height: Int
    var scale: Double
    var primary: Bool
    /// Mac に映すための仮想モニターか。以前の版の Windows からは届かない。
    var virtual: Bool?

    var isVirtual: Bool { virtual ?? false }
    var frame: CGRect { CGRect(x: x, y: y, width: width, height: height) }
}

nonisolated struct ControlMessage: Codable, Sendable {
    var t: String
    var version: Int?
    var id: String?
    var name: String?
    var nonce: Data?
    var mode: String?
    var proof: Data?
    var key: Data?
    var error: String?
    var monitors: [WinMonitor]?
    var enabled: Bool?
    var features: [String]?
    var channel: String?
    var width: Int?
    var height: Int?
    var megabits: Int?
}

/// Windows へ送る入力。
nonisolated enum RemoteInput: Equatable, Sendable {
    case enter(x: Int, y: Int)
    case leave
    case move(x: Int, y: Int)
    case button(Int, down: Bool)
    case wheel(dx: Int, dy: Int)
    case key(WinKey, down: Bool)

    var frame: Data {
        switch self {
        case .enter(let x, let y): Wire.frame(.enter, Wire.int32(x) + Wire.int32(y))
        case .leave: Wire.frame(.leave)
        case .move(let x, let y): Wire.frame(.mouseMove, Wire.int32(x) + Wire.int32(y))
        case .button(let button, let down): Wire.frame(.mouseButton, Data([UInt8(clamping: button), down ? 1 : 0]))
        case .wheel(let dx, let dy): Wire.frame(.wheel, Wire.int32(dx) + Wire.int32(dy))
        case .key(let key, let down):
            Wire.frame(.key, Data([UInt8(key.code >> 8), UInt8(key.code & 0xFF),
                                   (down ? 1 : 0) | (key.isExtended ? 2 : 0) | (key.isVirtualKey ? 4 : 0)]))
        }
    }
}

nonisolated enum Wire {
    static let version = 1
    static let defaultPort: UInt16 = 45820
    static let maxPayload = 64 * 1024
    static let discoveryProbe = "WINDENS-DISCOVER-1"
    static let pairingIterations: UInt32 = 200_000

    static func int32(_ value: Int) -> Data {
        withUnsafeBytes(of: Int32(clamping: value).bigEndian) { Data($0) }
    }

    static func int32(_ value: UInt32) -> Data {
        withUnsafeBytes(of: value.bigEndian) { Data($0) }
    }

    static func int64(_ value: Int64) -> Data {
        withUnsafeBytes(of: value.bigEndian) { Data($0) }
    }

    static func frame(_ type: FrameType, _ payload: Data = Data()) -> Data {
        int32(payload.count) + [type.rawValue] + payload
    }

    static func frame(_ message: ControlMessage) throws -> Data {
        frame(.json, try JSONEncoder().encode(message))
    }

    /// TLS 証明書のハッシュを含めることで、中間者が証明を中継できないようにする。
    static func proof(key: Data, role: String, certHash: Data, serverNonce: Data, clientNonce: Data) -> Data {
        let message = Data("windens-\(role)-v1".utf8) + certHash + serverNonce + clientNonce
        return Data(HMAC<SHA256>.authenticationCode(for: message, using: SymmetricKey(data: key)))
    }

    static func verify(_ proof: Data, key: Data, role: String, certHash: Data, serverNonce: Data, clientNonce: Data) -> Bool {
        let message = Data("windens-\(role)-v1".utf8) + certHash + serverNonce + clientNonce
        return HMAC<SHA256>.isValidAuthenticationCode(proof, authenticating: message, using: SymmetricKey(data: key))
    }

    static func normalizeCode(_ code: String) -> String {
        String(code.uppercased().filter { $0.isASCII && ($0.isLetter || $0.isNumber) })
    }

    static func pairingKey(code: String, serverNonce: Data, clientNonce: Data) -> Data {
        let password = Array(normalizeCode(code).utf8CString.dropLast())
        let salt = [UInt8](serverNonce + clientNonce)
        var key = [UInt8](repeating: 0, count: 32)
        let status = CCKeyDerivationPBKDF(CCPBKDFAlgorithm(kCCPBKDF2), password, password.count, salt, salt.count,
                                          CCPseudoRandomAlgorithm(kCCPRFHmacAlgSHA256), pairingIterations, &key, key.count)
        precondition(status == kCCSuccess)
        return Data(key)
    }

    static func randomNonce() -> Data {
        SymmetricKey(size: .bits256).withUnsafeBytes { Data($0) }
    }
}

nonisolated struct FrameDecoder {
    struct TooLarge: Error {}
    private var buffer = [UInt8]()

    mutating func append(_ data: Data) { buffer.append(contentsOf: data) }

    /// 1 フレーム分たまっていれば取り出す。知らない種類のフレームは読み飛ばす。
    mutating func next() throws -> (type: FrameType, payload: Data)? {
        while buffer.count >= 5 {
            let length = buffer[..<4].reduce(0) { $0 << 8 | Int($1) }
            guard length <= Wire.maxPayload else { throw TooLarge() }
            guard buffer.count >= 5 + length else { return nil }
            let type = FrameType(rawValue: buffer[4])
            let payload = Data(buffer[5..<(5 + length)])
            buffer.removeFirst(5 + length)
            if let type { return (type, payload) }
        }
        return nil
    }
}
