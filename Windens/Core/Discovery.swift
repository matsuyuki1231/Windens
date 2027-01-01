import Darwin
import Foundation

nonisolated struct DiscoveredPC: Identifiable, Equatable, Sendable {
    var id: String
    var name: String
    var host: String
    var port: UInt16
}

/// LAN にブロードキャストして Windows 側アプリを探す。
nonisolated enum Discovery {
    private struct Reply: Decodable { var id: String; var name: String; var port: UInt16 }

    /// `duration` 秒だけ返事を待つ。呼び出し元をブロックしない。
    static func scan(port: UInt16 = Wire.defaultPort, duration: TimeInterval = 1, extraHosts: [String] = []) async -> [DiscoveredPC] {
        await withCheckedContinuation { continuation in
            DispatchQueue.global(qos: .utility).async {
                continuation.resume(returning: scanBlocking(port: port, duration: duration, extraHosts: extraHosts))
            }
        }
    }

    private static func scanBlocking(port: UInt16, duration: TimeInterval, extraHosts: [String]) -> [DiscoveredPC] {
        let fd = socket(AF_INET, SOCK_DGRAM, 0)
        guard fd >= 0 else { return [] }
        defer { close(fd) }
        var yes: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &yes, socklen_t(MemoryLayout<Int32>.size))
        var wait = timeval(tv_sec: 0, tv_usec: 200_000)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &wait, socklen_t(MemoryLayout<timeval>.size))

        let probe = Array(Wire.discoveryProbe.utf8)
        for host in broadcastAddresses() + extraHosts.map({ inet_addr($0) }) where host != INADDR_NONE {
            var address = sockaddr_in()
            address.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
            address.sin_family = sa_family_t(AF_INET)
            address.sin_port = port.bigEndian
            address.sin_addr.s_addr = host
            withUnsafePointer(to: &address) { pointer in
                pointer.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    _ = sendto(fd, probe, probe.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
        }

        var found: [String: DiscoveredPC] = [:]
        let deadline = Date().addingTimeInterval(duration)
        var buffer = [UInt8](repeating: 0, count: 2048)
        while Date() < deadline {
            var sender = sockaddr_in()
            var length = socklen_t(MemoryLayout<sockaddr_in>.size)
            let count = withUnsafeMutablePointer(to: &sender) { pointer in
                pointer.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    recvfrom(fd, &buffer, buffer.count, 0, $0, &length)
                }
            }
            guard count > 0, let reply = try? JSONDecoder().decode(Reply.self, from: Data(buffer[..<count])) else { continue }
            guard found[reply.id] == nil else { continue }
            found[reply.id] = DiscoveredPC(id: reply.id, name: reply.name, host: String(cString: inet_ntoa(sender.sin_addr)), port: reply.port)
        }
        return found.values.sorted { $0.name < $1.name }
    }

    private static func broadcastAddresses() -> [in_addr_t] {
        var list: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&list) == 0 else { return [] }
        defer { freeifaddrs(list) }
        return sequence(first: list, next: { $0?.pointee.ifa_next }).compactMap { item -> in_addr_t? in
            guard let item = item?.pointee, let address = item.ifa_addr, address.pointee.sa_family == sa_family_t(AF_INET),
                  item.ifa_flags & UInt32(IFF_UP) != 0, item.ifa_flags & UInt32(IFF_BROADCAST) != 0,
                  let broadcast = item.ifa_dstaddr else { return nil }
            return broadcast.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr.s_addr }
        }
    }
}
