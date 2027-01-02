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

    private func connect(_ port: UInt16, _ credential: PeerConnection.Credential, host: String = "127.0.0.1",
                         channel: PeerConnection.Channel = .main) -> (PeerConnection, AsyncStream<PeerConnection.Event>.Iterator) {
        let (stream, continuation) = AsyncStream.makeStream(of: PeerConnection.Event.self)
        let c = PeerConnection(host: host, port: port, channel: channel, credential: credential, clientID: "test-mac", clientName: "テストMac") {
            continuation.yield($0)
        }
        c.start()
        return (c, stream.makeAsyncIterator())
    }

    /// 映像は別の接続で届き、入力の接続と並んで動く。
    @Test(.timeLimit(.minutes(1))) func streamsDisplay() async throws {
        try await withHost { port, code, lines in
            var (main, mainEvents) = connect(port, .code(code))
            guard case .ready(let id, _, let key?)? = await mainEvents.next() else { Issue.record("not paired"); return }
            #expect(await main.supports(.display))

            var (video, events) = connect(port, .key(key, serverID: id), channel: .display)
            guard case .ready? = await events.next() else { Issue.record("no display channel"); return }
            video.requestDisplay(width: 3024, height: 1900, megabits: 40)
            guard case .display("9", 3024, 1900)? = await events.next() else { Issue.record("not started"); return }

            var frames: [Int] = [], cursors = 0
            func read(until done: (Bool, Int) -> Bool) async {
                while let event = await events.next() {
                    switch event {
                    case .media(let packet):
                        guard case .video(let isKey, let isHEVC) = packet.kind else {
                            #expect(packet.data == Data([1, 2, 3, 4, 5, 6, 7, 8]) && packet.width == 2)
                            cursors += 1
                            continue
                        }
                        #expect(isHEVC && packet.data.count == 100_000)
                        frames.append(packet.data.prefix(4).enumerated().reduce(0) { $0 | Int($1.element) << ($1.offset * 8) })
                        if done(isKey, frames.count) { return }
                    case .cursorMoved(let position): #expect(position.isVisible && position.x == -3)
                    case .closed(let failure): Issue.record("closed: \(failure)"); return
                    default: continue
                    }
                }
            }
            // 受け取りを伝え続ける限り、途切れず順番どおりに届く
            await read { _, count in count == 50 }
            #expect(frames == Array(0..<50) && cursors == 1)
            video.requestKeyframe()
            await read { isKey, _ in isKey }

            main.send(.enter(x: 3, y: 4))
            _ = try await lines.wait { $0 == "move 3 4" }

            video.setDisplayVisible(false)
            _ = try await lines.wait { $0.hasPrefix("display closed after") }
            video.setDisplayVisible(true)
            await read { isKey, _ in isKey } // 再開するとキーフレームから始まる
            #expect(await lines.all.filter { $0.hasPrefix("display open") }.count == 2)
            #expect(await !lines.all.contains("display released"))
            video.endDisplay()
            _ = try await lines.wait { $0 == "display released" }
            // 映像を終えても、入力の接続は続く
            main.send(.move(x: 8, y: 9))
            _ = try await lines.wait { $0 == "move 8 9" }
            main.cancel()
        }
    }

    @Test(.timeLimit(.minutes(1))) func reportsMissingDriverAndKeepsMonitorForReconnection() async throws {
        try await withHost { port, code, lines in
            var (main, mainEvents) = connect(port, .code(code))
            guard case .ready(let id, _, let key?)? = await mainEvents.next() else { Issue.record("not paired"); return }
            var (video, events) = connect(port, .key(key, serverID: id), channel: .display)
            _ = await events.next()
            video.requestDisplay(width: 666, height: 500, megabits: 40)
            guard case .displayFailed("no-driver")? = await events.next() else { Issue.record("no error"); return }

            // 新しい接続が引き継ぎ、回線が切れただけではモニターを外さない
            (video, events) = connect(port, .key(key, serverID: id), channel: .display)
            _ = await events.next()
            video.requestDisplay(width: 1920, height: 1080, megabits: 40)
            guard case .display? = await events.next() else { Issue.record("not started"); return }
            video.cancel()
            _ = try await lines.wait { $0.hasPrefix("display closed after") }
            try await Task.sleep(for: .seconds(1))
            #expect(await !lines.all.contains("display released"))

            // 映像用の接続は、ペアリングには使えない
            var (stranger, strangerEvents) = connect(port, .key(Data(count: 32), serverID: id), channel: .display)
            guard case .closed? = await strangerEvents.next() else { Issue.record("accepted"); return }
            stranger.cancel()
            main.cancel()
        }
    }

    /// 音声は別の接続で届く。出力先が変わっても、切断せずに続く。
    @Test(.timeLimit(.minutes(1))) func streamsAudio() async throws {
        try await withHost { port, code, lines in
            var (main, mainEvents) = connect(port, .code(code))
            guard case .ready(let id, _, let key?)? = await mainEvents.next() else { Issue.record("not paired"); return }
            #expect(await main.supports(.audio))
            var (sound, events) = connect(port, .key(key, serverID: id), channel: .audio)
            guard case .ready? = await events.next() else { Issue.record("no audio channel"); return }
            guard case .audioFailed? = await events.next() else { Issue.record("no failure"); return }
            guard case .audioStarted("Windens", true)? = await events.next() else { Issue.record("not started"); return }

            var bytes = 0, packets = 0, isSwitched = false
            while let event = await events.next() {
                if case .audioStarted(let name, let isVirtual) = event {
                    #expect(name == "スピーカー" && !isVirtual)
                    isSwitched = true
                    break
                }
                guard case .audio(let data) = event else { Issue.record("unexpected: \(event)"); return }
                #expect(data.count <= 3840 && data.count % 4 == 0)
                (bytes, packets) = (bytes + data.count, packets + 1)
            }
            #expect(isSwitched && bytes == 10_000 + 99 * 1920 && packets == 3 + 99)

            main.send(.enter(x: 5, y: 6))
            _ = try await lines.wait { $0 == "move 5 6" }
            sound.cancel()
            _ = try await lines.wait { $0.hasPrefix("audio closed after") && $0 != "audio closed after 100" }
            main.send(.move(x: 8, y: 9))
            _ = try await lines.wait { $0 == "move 8 9" }
            main.cancel()
        }
    }

    @Test(.timeLimit(.minutes(1))) func sendsMicrophone() async throws {
        try await withHost { port, code, lines in
            var (main, mainEvents) = connect(port, .code(code))
            guard case .ready(let id, _, let key?)? = await mainEvents.next() else { Issue.record("not paired"); return }
            #expect(await main.supports(.microphone))
            var (mic, events) = connect(port, .key(key, serverID: id), channel: .microphone)
            guard case .ready? = await events.next() else { Issue.record("no channel"); return }
            guard case .audioStarted("Windens マイク", _)? = await events.next() else { Issue.record("not started"); return }

            _ = try await lines.wait { $0 == "mic peak 0.0" }
            let loud = Data((0..<960).flatMap { _ in [UInt8(0), 0x40] }) // 大きさ 0.5 の音を 10 ミリ秒
            let sender = Task { while !Task.isCancelled { mic.sendAudio(loud); try await Task.sleep(for: .milliseconds(10)) } }
            _ = try await lines.wait { $0 == "mic peak 0.5" }
            sender.cancel()
            mic.cancel()
            _ = try await lines.wait { $0 == "mic closed" }
            main.send(.enter(x: 1, y: 2))
            _ = try await lines.wait { $0 == "move 1 2" } // 入力の接続は続く
            main.cancel()
        }
    }

    /// 有線への乗り換え: 前の接続が生きたまま、インターフェースを指定して繋ぎ直す。
    @Test(.timeLimit(.minutes(1))) func newConnectionTakesOver() async throws {
        try await withHost { port, code, lines in
            var (first, events) = connect(port, .code(code))
            guard case .ready(let id, _, let key?)? = await events.next() else { Issue.record("not paired"); return }
            _ = await events.next()
            #expect(await !first.isTransferring())

            var (second, newEvents) = connect(port, .key(key, serverID: id), host: "127.0.0.1%lo0")
            guard case .ready(_, _, nil)? = await newEvents.next() else { Issue.record("not switched"); return }
            guard case .closed? = await events.next() else { Issue.record("old connection is still open"); return }
            second.send(.enter(x: 3, y: 4))
            _ = try await lines.wait { $0 == "move 3 4" }
            second.cancel()
        }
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
