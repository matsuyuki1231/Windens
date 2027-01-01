import CryptoKit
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

    @Test(.timeLimit(.minutes(1))) func sharesClipboardBothWays() async throws {
        try await withHost { port, code, lines in
            var (c, events) = connect(port, .code(code))
            func nextClipboard() async -> ClipboardContent? {
                while let event = await events.next() {
                    switch event {
                    case .clipboard(let content): return content
                    case .closed(let failure): Issue.record("closed: \(failure)"); return nil
                    default: continue
                    }
                }
                return nil
            }
            _ = await events.next()
            c.send(.text("共有オフ")) // 有効にする前は無視される
            c.setClipboardSharing(true)
            let text = ClipboardContent.text("こんにちは\r\n🙂")
            c.send(text)
            #expect(await nextClipboard() == text)
            #expect(await lines.all.filter { $0.hasPrefix("clipboard") }.count == 1)

            // 大きな画像の転送中でも、入力が届き、接続も切れない
            let image = ClipboardContent(kind: .png, data: Data((0..<20_000_000).map { UInt8(truncatingIfNeeded: $0 &* 31) }))
            c.send(image)
            c.send(.enter(x: 3, y: 4))
            #expect(await nextClipboard() == image)
            let log = await lines.all
            let move = try #require(log.firstIndex(of: "move 3 4")), done = try #require(log.firstIndex(of: "clipboard Png 20000000"))
            #expect(move < done)
            c.cancel()
        }
    }

    @Test(.timeLimit(.minutes(1))) func transfersCopiedFiles() async throws {
        let base = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: base) }
        try FileManager.default.createDirectory(at: base.appending(path: "資料/空"), withIntermediateDirectories: true)
        let big = Data((0..<20_000_000).map { UInt8(truncatingIfNeeded: $0 &* 31 &+ $0 >> 9) })
        try big.write(to: base.appending(path: "資料/big.bin"))
        try Data().write(to: base.appending(path: "資料/a:b.txt"))
        func hash(_ data: Data) -> String { SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined() }

        try await withHost { port, code, lines in
            let (c, events) = connect(port, .code(code))
            let offers = FileOffers()
            let pump = Task {
                var events = events
                while let event = await events.next() {
                    if case .fileRequest(let request) = event { offers.handle(request) { c.reply(to: request, $0) } }
                }
            }
            defer { pump.cancel() }
            _ = try await lines.wait { $0.hasPrefix("code") }
            try await Task.sleep(for: .seconds(1))
            c.setClipboardSharing(true)
            c.sendFileOffer(offers.add([base.appending(path: "資料")]))
            try await Task.sleep(for: .milliseconds(5))
            c.send(.enter(x: 3, y: 4))
            c.send(.text("同時")) // ファイルの転送中でも、ほかの内容が届く
            _ = try await lines.wait { $0.hasPrefix("files ") }
            let log = await lines.all
            #expect(log.contains("file 資料 dir") && log.contains("file 資料\\空 dir"))
            #expect(log.contains("file 資料\\big.bin \(hash(big))"))
            #expect(log.contains("file 資料\\a_b.txt \(hash(Data()))"))
            let done = try #require(log.firstIndex(of: "files done"))
            #expect(try #require(log.firstIndex(of: "move 3 4")) < done)
            #expect(try #require(log.firstIndex { $0.hasPrefix("clipboard Text") }) < done)
            c.cancel()
            _ = try await lines.wait { $0 == "files cleared" }
        }
    }

    @Test(.timeLimit(.minutes(1))) func receivesFilesCopiedOnWindows() async throws {
        let base = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: base) }
        try FileManager.default.createDirectory(at: base.appending(path: "資料/空"), withIntermediateDirectories: true)
        let big = Data((0..<20_000_000).map { UInt8(truncatingIfNeeded: $0 &* 31 &+ $0 >> 9) })
        try big.write(to: base.appending(path: "資料/big.bin"))
        try Data("x".utf8).write(to: base.appending(path: "資料/late.txt"))

        try await withHost { port, code, lines in
            var (c, events) = connect(port, .code(code))
            _ = await events.next()
            c.setClipboardSharing(true)
            c.send(.text("copy:" + base.appending(path: "資料").path))
            var offer: UInt32?
            while offer == nil, let event = await events.next() { if case .fileOffer(let id) = event { offer = id } }
            let id = try #require(offer)
            let stage = try await RemoteFileStage.make(listing: try await c.listFiles(offer: id)) {
                try await c.readFile(offer: id, index: $0, offset: $1, length: $2)
            }
            defer { stage.close() }
            let root = stage.roots[0]
            #expect(root.lastPathComponent == "資料" && FileManager.default.fileExists(atPath: root.appending(path: "空").path))
            func read(_ name: String) async -> Data? {
                await withCheckedContinuation { done in
                    DispatchQueue.global().async {
                        var data: Data?, error: NSError?
                        NSFileCoordinator().coordinate(readingItemAt: root.appending(path: name), options: [], error: &error) { data = try? Data(contentsOf: $0) }
                        done.resume(returning: data)
                    }
                }
            }
            async let received = read("big.bin")
            c.send(.enter(x: 3, y: 4)) // 転送中でも入力が届く
            _ = try await lines.wait { $0 == "move 3 4" }
            #expect(await received == big)
            await #expect(throws: PeerConnection.FileUnavailable.self) { _ = try await c.listFiles(offer: id + 1) }
            c.cancel()
            #expect(await read("late.txt") == nil) // 切断後は、空の中身ではなくエラーになる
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
