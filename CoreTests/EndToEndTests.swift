import Foundation
import Testing
@testable import WindensCore

/// Windows 側と同じ C# のサーバーを起動し、ペアリングから入力の到達までを実際の TLS 通信で確かめる。
/// `dotnet build windows/Windens.DevHost` が済んでいなければ実行しない。
private let root = URL(filePath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
private let hostDLL = root.appending(path: "windows/Windens.DevHost/bin/Debug/net10.0/Windens.DevHost.dll")
private let dotnet = root.appending(path: ".dotnet/dotnet")
private let canRun = FileManager.default.fileExists(atPath: hostDLL.path) && FileManager.default.fileExists(atPath: dotnet.path)

private actor Lines {
    private(set) var all: [String] = []
    func add(_ line: String) { all.append(line) }
    func wait(for match: @Sendable (String) -> Bool) async throws -> String {
        for _ in 0..<500 {
            if let line = all.first(where: match) { return line }
            try await Task.sleep(for: .milliseconds(20))
        }
        throw CancellationError()
    }
}

@Suite(.enabled(if: canRun), .serialized) struct EndToEndTests {
    private func withHost(_ body: (UInt16, String, Lines) async throws -> Void) async throws {
        let process = Process(), pipe = Pipe(), lines = Lines()
        process.executableURL = dotnet
        process.arguments = [hostDLL.path, "0"]
        process.standardOutput = pipe
        try process.run()
        defer { process.terminate() }
        let reader = Task { for try await line in pipe.fileHandleForReading.bytes.lines { await lines.add(line) } }
        defer { reader.cancel() }
        let port = try await lines.wait { $0.hasPrefix("port ") }.dropFirst(5)
        let code = try await lines.wait { $0.hasPrefix("code ") }.dropFirst(5)
        try await body(UInt16(port)!, String(code), lines)
    }

    private func connect(_ port: UInt16, _ credential: PeerConnection.Credential) -> (PeerConnection, AsyncStream<PeerConnection.Event>.Iterator) {
        let (stream, continuation) = AsyncStream.makeStream(of: PeerConnection.Event.self)
        let c = PeerConnection(host: "127.0.0.1", port: port, credential: credential, clientID: "test-mac", clientName: "テストMac") {
            continuation.yield($0)
        }
        c.start()
        return (c, stream.makeAsyncIterator())
    }

    @Test(.timeLimit(.minutes(1))) func pairsSendsInputAndReconnects() async throws {
        try await withHost { port, code, lines in
            var (first, events) = connect(port, .code(code.lowercased()))
            guard case .ready(let id, _, let key?)? = await events.next() else { Issue.record("not paired"); return }
            guard case .monitors(let monitors)? = await events.next() else { Issue.record("no monitors"); return }
            #expect(monitors.count == 2 && monitors[1].scale == 1.25)

            first.send(.enter(x: 960, y: 1079))
            first.send(.move(x: -5, y: 7))
            first.send(.key(.scan(0x1E), down: true))
            _ = try await lines.wait { $0 == "key 1e ext=False vk=False True" }
            first.cancel()
            // 切断時、押したままのキーが離される
            _ = try await lines.wait { $0 == "leave" }
            #expect(await lines.all.contains("move -5 7"))
            #expect(await lines.all.contains("key 1e ext=False vk=False False"))

            (first, events) = connect(port, .key(key, serverID: id))
            guard case .ready(_, _, nil)? = await events.next() else { Issue.record("not reconnected"); return }
            _ = await events.next()
            // ハートビートにより、無操作でもタイムアウトしない
            try await Task.sleep(for: .seconds(6))
            first.send(.enter(x: 1, y: 2))
            _ = try await lines.wait { $0 == "move 1 2" }
            first.cancel()
        }
    }

    @Test(.timeLimit(.minutes(1))) func rejectsWrongCodeAndUnknownKey() async throws {
        try await withHost { port, _, lines in
            var (c, events) = connect(port, .code("AAAA-AAAA"))
            guard case .closed(.badCode)? = await events.next() else { Issue.record("wrong code accepted"); return }
            (c, events) = connect(port, .key(Data(count: 32), serverID: "dev-host"))
            guard case .closed(.notPaired)? = await events.next() else { Issue.record("unknown key accepted"); return }
            _ = c
            #expect(await !lines.all.contains { $0.hasPrefix("enter") })
        }
    }

    @Test(.timeLimit(.minutes(1))) func discoversHost() async throws {
        try await withHost { port, _, _ in
            let found = await Discovery.scan(port: port, extraHosts: ["127.0.0.1"])
            #expect(found.contains { $0.id == "dev-host" && $0.port == port })
        }
    }
}
