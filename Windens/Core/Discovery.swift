import Darwin
import Foundation
import SystemConfiguration

nonisolated struct DiscoveredPC: Identifiable, Equatable, Sendable {
    var id: String
    var name: String
    var host: String
    var port: UInt16
    /// 返事が届いた Mac 側のインターフェース(en1 など)。
    var interface: String?
    var isWired = false

    /// 有線と Wi-Fi が同じネットワークにあっても、見つけた経路で繋がるようにインターフェースを指定した宛先。
    var scopedHost: String { interface.map { "\(host)%\($0)" } ?? host }
}

/// LAN や直結したケーブルの先にブロードキャストして Windows 側アプリを探す。
nonisolated enum Discovery {
    private struct Reply: Decodable { var id: String; var name: String; var port: UInt16 }
    private struct Interface { var name: String; var broadcast: in_addr_t; var isWired: Bool }

    /// `duration` 秒だけ返事を待つ。呼び出し元をブロックしない。同じ PC が複数の経路で見つかったら有線を選ぶ。
    static func scan(port: UInt16 = Wire.defaultPort, duration: TimeInterval = 1, wiredOnly: Bool = false,
                     extraHosts: [String] = []) async -> [DiscoveredPC] {
        await withCheckedContinuation { continuation in
            DispatchQueue.global(qos: .utility).async {
                continuation.resume(returning: scanBlocking(port: port, duration: duration, wiredOnly: wiredOnly, extraHosts: extraHosts))
            }
        }
    }

    /// 1 台につき 1 つの経路に絞る。
    static func preferred(_ found: [DiscoveredPC]) -> [DiscoveredPC] {
        var best: [String: DiscoveredPC] = [:]
        for pc in found where best[pc.id] == nil || (pc.isWired && best[pc.id]?.isWired == false) { best[pc.id] = pc }
        return best.values.sorted { ($0.name, $0.id) < ($1.name, $1.id) }
    }

    private static func scanBlocking(port: UInt16, duration: TimeInterval, wiredOnly: Bool, extraHosts: [String]) -> [DiscoveredPC] {
        // どの経路で返事が来たか分かるよう、インターフェースごとにソケットを分ける
        var sockets: [(fd: Int32, interface: Interface?)] = []
        defer { sockets.forEach { close($0.fd) } }
        for interface in interfaces() where interface.isWired || !wiredOnly {
            guard let fd = openSocket(on: interface.name) else { continue }
            sockets.append((fd, interface))
            probe(fd, interface.broadcast, port)
        }
        if !extraHosts.isEmpty, let fd = openSocket(on: nil) {
            sockets.append((fd, nil))
            for host in extraHosts.map({ inet_addr($0) }) where host != INADDR_NONE { probe(fd, host, port) }
        }
        guard !sockets.isEmpty else { return [] }

        var found: [DiscoveredPC] = []
        let deadline = Date().addingTimeInterval(duration)
        var buffer = [UInt8](repeating: 0, count: 2048)
        while case let remaining = deadline.timeIntervalSinceNow, remaining > 0 {
            var polls = sockets.map { pollfd(fd: $0.fd, events: Int16(POLLIN), revents: 0) }
            guard poll(&polls, nfds_t(polls.count), Int32(remaining * 1000) + 1) > 0 else { continue }
            for (index, item) in polls.enumerated() where item.revents != 0 {
                var sender = sockaddr_in()
                var length = socklen_t(MemoryLayout<sockaddr_in>.size)
                let count = withUnsafeMutablePointer(to: &sender) { pointer in
                    pointer.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        recvfrom(item.fd, &buffer, buffer.count, MSG_DONTWAIT, $0, &length)
                    }
                }
                guard count > 0, let reply = try? JSONDecoder().decode(Reply.self, from: Data(buffer[..<count])) else { continue }
                let interface = sockets[index].interface
                found.append(DiscoveredPC(id: reply.id, name: reply.name, host: String(cString: inet_ntoa(sender.sin_addr)),
                                          port: reply.port, interface: interface?.name, isWired: interface?.isWired ?? false))
            }
        }
        return preferred(found)
    }

    private static func openSocket(on interface: String?) -> Int32? {
        let fd = socket(AF_INET, SOCK_DGRAM, 0)
        guard fd >= 0 else { return nil }
        var yes: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &yes, socklen_t(MemoryLayout<Int32>.size))
        if let interface {
            var index = if_nametoindex(interface)
            guard index != 0, setsockopt(fd, IPPROTO_IP, IP_BOUND_IF, &index, socklen_t(MemoryLayout<UInt32>.size)) == 0 else {
                close(fd)
                return nil
            }
        }
        return fd
    }

    private static func probe(_ fd: Int32, _ host: in_addr_t, _ port: UInt16) {
        let message = Array(Wire.discoveryProbe.utf8)
        var address = sockaddr_in()
        address.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = port.bigEndian
        address.sin_addr.s_addr = host
        withUnsafePointer(to: &address) { pointer in
            pointer.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                _ = sendto(fd, message, message.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
    }

    private static func interfaces() -> [Interface] {
        let wired = wiredNames()
        var list: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&list) == 0 else { return [] }
        defer { freeifaddrs(list) }
        return sequence(first: list, next: { $0?.pointee.ifa_next }).compactMap { item -> Interface? in
            guard let item = item?.pointee, let address = item.ifa_addr, address.pointee.sa_family == sa_family_t(AF_INET),
                  item.ifa_flags & UInt32(IFF_UP) != 0, item.ifa_flags & UInt32(IFF_BROADCAST) != 0,
                  let broadcast = item.ifa_dstaddr else { return nil }
            let name = String(cString: item.ifa_name)
            return Interface(name: name,
                             broadcast: broadcast.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr.s_addr },
                             isWired: wired.contains(name))
        }
    }

    /// 内蔵や USB の LAN アダプタの名前。
    private static func wiredNames() -> Set<String> {
        let all = SCNetworkInterfaceCopyAll() as? [SCNetworkInterface] ?? []
        return Set(all.compactMap {
            SCNetworkInterfaceGetInterfaceType($0) == kSCNetworkInterfaceTypeEthernet ? SCNetworkInterfaceGetBSDName($0) as String? : nil
        })
    }
}
