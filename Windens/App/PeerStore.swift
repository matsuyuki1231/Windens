import Foundation
import Security

nonisolated struct SavedPeer: Codable, Equatable, Sendable {
    var id: String
    var name: String
    var host: String
    var port: UInt16
    var key: Data
}

/// ペアリングした PC の情報をキーチェーンに保存する。
enum PeerStore {
    private static let query: [CFString: Any] = [
        kSecClass: kSecClassGenericPassword, kSecAttrService: "Windens", kSecAttrAccount: "peer",
    ]

    static func load() -> SavedPeer? {
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query.merging([kSecReturnData: true]) { $1 } as CFDictionary, &result)
        guard status == errSecSuccess, let data = result as? Data else { return nil }
        return try? JSONDecoder().decode(SavedPeer.self, from: data)
    }

    @discardableResult
    static func save(_ peer: SavedPeer) -> Bool {
        guard let data = try? JSONEncoder().encode(peer) else { return false }
        let status = SecItemUpdate(query as CFDictionary, [kSecValueData: data] as CFDictionary)
        guard status == errSecItemNotFound else { return status == errSecSuccess }
        return SecItemAdd(query.merging([kSecValueData: data]) { $1 } as CFDictionary, nil) == errSecSuccess
    }

    static func delete() { SecItemDelete(query as CFDictionary) }
}
