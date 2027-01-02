import CoreGraphics
import Foundation
import Testing
@testable import WindensCore

private func monitor(_ id: String, _ x: Int, _ y: Int, _ w: Int, _ h: Int, primary: Bool = false) -> WinMonitor {
    WinMonitor(id: id, name: id, x: x, y: y, width: w, height: h, scale: 1, primary: primary)
}

private let mac = CGRect(x: 0, y: 0, width: 1512, height: 982)
private let two = [monitor("1", 0, 0, 1920, 1080, primary: true), monitor("2", 1920, 0, 2560, 1440)]

private func above(_ monitors: [WinMonitor] = [monitor("1", 0, 0, 1920, 1080, primary: true)]) -> DisplayLayout {
    DisplayLayout(macScreens: [mac], monitors: monitors, origin: .zero, scale: 1).placed(.above)
}

@Suite struct LayoutTests {
    @Test func placesPrimaryDirectlyAbove() {
        let rect = above().macRect(of: above().monitors[0])
        #expect(rect.maxY == 0)
        #expect(rect.midX == mac.midX)
    }

    @Test func snapRemovesOverlapAndGaps() {
        for origin in [CGPoint(x: 300, y: 200), CGPoint(x: -9000, y: 50), CGPoint(x: 5000, y: 5000), CGPoint(x: 100, y: -3000)] {
            let layout = DisplayLayout(macScreens: [mac], monitors: two, origin: origin, scale: 0.5).snapped()
            let rects = layout.monitors.map(layout.macRect)
            #expect(rects.allSatisfy { let i = $0.intersection(mac); return i.isNull || i.width < 0.1 || i.height < 0.1 })
            #expect(rects.contains { $0.insetBy(dx: -1, dy: -1).intersects(mac) })
        }
    }

    @Test func pixelConversionRoundTripsWithNegativeCoordinates() {
        let layout = above([monitor("1", 0, 0, 1920, 1080, primary: true), monitor("2", -2560, -200, 2560, 1440)])
        let p = CGPoint(x: -1234, y: 77)
        let back = layout.pixel(fromMac: layout.macPoint(fromPixel: p))
        #expect(abs(back.x - p.x) < 0.001 && abs(back.y - p.y) < 0.001)
    }
}

@Suite struct PointerEngineTests {
    private func entered(_ layout: DisplayLayout) -> PointerEngine {
        var e = PointerEngine()
        e.layout = layout
        e.pushThreshold = 0
        _ = e.localMove(at: CGPoint(x: 700, y: 0), delta: CGVector(dx: 0, dy: -1), buttonsDown: false, time: 0)
        #expect(e.isRemote)
        return e
    }

    @Test func crossesOnlyAfterPushingPastThreshold() {
        var e = PointerEngine()
        e.layout = above()
        let top = CGPoint(x: 756, y: 0), up = CGVector(dx: 0, dy: -15)
        #expect(e.localMove(at: top, delta: up, buttonsDown: false, time: 0) == .none)
        #expect(e.localMove(at: top, delta: up, buttonsDown: false, time: 0.1) == .none)
        #expect(e.localMove(at: top, delta: up, buttonsDown: false, time: 0.2) == .enter(CGPoint(x: 960, y: 1078)))
    }

    @Test func pauseRestartsThePush() {
        var e = PointerEngine()
        e.layout = above()
        let top = CGPoint(x: 756, y: 0), up = CGVector(dx: 0, dy: -30)
        #expect(e.localMove(at: top, delta: up, buttonsDown: false, time: 0) == .none)
        #expect(e.localMove(at: top, delta: up, buttonsDown: false, time: 1) == .none)
    }

    @Test func draggingAndOtherEdgesDoNotCross() {
        var e = PointerEngine()
        e.layout = above()
        #expect(e.localMove(at: CGPoint(x: 756, y: 0), delta: CGVector(dx: 0, dy: -99), buttonsDown: true, time: 0) == .none)
        #expect(e.localMove(at: CGPoint(x: 0, y: 500), delta: CGVector(dx: -99, dy: 0), buttonsDown: false, time: 0) == .none)
        #expect(e.localMove(at: CGPoint(x: 756, y: 500), delta: CGVector(dx: 0, dy: -99), buttonsDown: false, time: 0) == .none)
    }

    @Test func returnsToMacFromSharedEdge() {
        var e = entered(above())
        guard case .leave(let p) = e.remoteMove(delta: CGVector(dx: 0, dy: 50), buttonsDown: false, time: 1) else {
            Issue.record("did not leave"); return
        }
        #expect(abs(p.x - 700) <= 1 && mac.contains(p) && p.y < 4)
        #expect(!e.isRemote)
    }

    @Test func doesNotReturnWhereMacIsNotAdjacentOrWhileDragging() {
        var e = entered(above())
        #expect(e.remoteMove(delta: CGVector(dx: 0, dy: 50), buttonsDown: true, time: 1) == .move(CGPoint(x: 904, y: 1079)))
        _ = e.remoteMove(delta: CGVector(dx: -5000, dy: 0), buttonsDown: false, time: 2) // Mac の左端より外側へ
        #expect(e.remoteMove(delta: CGVector(dx: 0, dy: 50), buttonsDown: false, time: 3) == .move(CGPoint(x: 0, y: 1079)))
    }

    @Test func movesBetweenWindowsMonitorsEvenWhenFast() {
        var e = entered(above(two))
        #expect(e.remoteMove(delta: CGVector(dx: 2000, dy: -500), buttonsDown: false, time: 1) == .move(CGPoint(x: 2904, y: 578)))
        #expect(e.remoteMove(delta: CGVector(dx: 0, dy: 5000), buttonsDown: false, time: 2) == .move(CGPoint(x: 2904, y: 1439)))
    }

    @Test func speedAndScaleAffectDistance() {
        var layout = above()
        layout.scale = 0.5
        var e = entered(layout.placed(.above))
        let start = e.remotePosition!
        e.speed = 2
        _ = e.remoteMove(delta: CGVector(dx: 0, dy: -10), buttonsDown: false, time: 1)
        #expect(abs(start.y - e.remotePosition!.y - 40) < 0.001)
    }

    @Test func disappearingMonitorMovesCursorToRemainingOne() {
        var e = entered(above(two))
        _ = e.remoteMove(delta: CGVector(dx: 2000, dy: 0), buttonsDown: false, time: 1)
        e.layout = above()
        #expect(e.remotePosition!.x == 1919)
    }
}

@Suite struct WireTests {
    @Test func decodesSplitAndUnknownFrames() throws {
        var d = FrameDecoder()
        let bytes = Data([0, 0, 0, 1, 0x7F, 9]) + RemoteInput.button(0, down: true).frame
        for b in bytes.dropLast() { d.append(Data([b])) }
        #expect(try d.next() == nil)
        d.append(bytes.suffix(1))
        let frame = try #require(try d.next())
        #expect(frame.type == .mouseButton && frame.payload == Data([0, 1]))
    }

    @Test(arguments: [WinModifier.windows, .control, .alt]) func screenshotIsPressedCleanly(control: WinModifier) {
        // ⌃⌘⇧4。⌘ は Ctrl、⌃ は設定による
        let held: Set<WinKey> = [.scan(0x1D), .scan(0x36), control.key(right: false)]
        var down = held, atS: Set<WinKey> = []
        var winReleasedEarly = false
        for case .key(let key, let isDown) in ScreenshotShortcut.inputs(held: held) {
            if key == .scan(0x1F), isDown { atS = down }
            if key == .extended(0x5B), !isDown, atS.isEmpty { winReleasedEarly = true }
            if isDown { #expect(down.insert(key).inserted) } else { #expect(down.remove(key) != nil) }
        }
        #expect(atS == [.extended(0x5B), .scan(0x36)])
        #expect(down.isEmpty && !winReleasedEarly)
    }

    @Test(arguments: WinModifier.allCases) func deleteIsPressedAloneAndCommandIsRestored(command: WinModifier) {
        let held: Set<WinKey> = [command.key(right: false)]
        let inputs = DeleteShortcut.inputs(command: held)
        var down = held
        for (index, input) in inputs.enumerated() {
            guard case .key(let key, let isDown) = input else { continue }
            if key == .extended(0x53), isDown { #expect(down.isEmpty) }
            // ⌘ の割り当てを離す直前に別のキーを挟まないと、スタートメニューなどが開く
            if held.contains(key), !isDown, command != .control { #expect(index > 0 && inputs[index - 1] == .key(.virtual(0xE8), down: false)) }
            if isDown { #expect(down.insert(key).inserted) } else { #expect(down.remove(key) != nil) }
        }
        #expect(down == held)
        #expect(command == .control || inputs.last == .key(.virtual(0xE8), down: false))
    }

    @Test func reassemblesClipboardAndRejectsOverflow() throws {
        var r = ClipboardReceiver()
        #expect(try r.append(Data([1])) == nil)
        try r.start(Data([1, 0, 0, 0, 3]))
        #expect(try r.append(Data("ab".utf8)) == nil)
        #expect(try r.append(Data("c".utf8)) == .text("abc"))
        try r.start(Data([1, 0, 0, 0, 1]))
        #expect(throws: ClipboardReceiver.Malformed.self) { _ = try r.append(Data([1, 2])) }
        #expect(throws: ClipboardReceiver.Malformed.self) { try r.start(Data([2, 0x7F, 0, 0, 0])) }
    }

    @Test func fileOffersServeOnlyWhatWasCopied() async throws {
        let base = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        try FileManager.default.createDirectory(at: base.appending(path: "f/sub"), withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: base) }
        try Data("secret".utf8).write(to: base.appending(path: "secret"))
        try Data("hello".utf8).write(to: base.appending(path: "f/sub/a.txt"))
        try FileManager.default.createSymbolicLink(at: base.appending(path: "f/link"), withDestinationURL: base.appending(path: "secret"))

        let offers = FileOffers()
        func ask(_ type: [UInt32]) async throws -> Data? {
            let payload = type.map(Wire.int32).reduce(Data(), +)
            let request = type.count == 2 ? try FileRequest(list: payload) : try FileRequest(read: payload)
            return await withCheckedContinuation { c in offers.handle(request) { c.resume(returning: $0) } }
        }
        let first = offers.add([base.appending(path: "f")])
        #expect(try await ask([1, first, 2, 0, 0, 5]) == nil) // 一覧を取る前
        let list = String(decoding: try #require(try await ask([1, first])), as: UTF8.self)
        #expect(list.contains("a.txt") && !list.contains("link"))
        #expect(try await ask([1, first, 2, 0, 1, 100]) == Data("ello".utf8))
        #expect(try await ask([1, first, 1, 0, 0, 5]) == nil) // フォルダ
        #expect(try await ask([1, first, 9, 0, 0, 5]) == nil)
        // 読み取る前にリンクへ差し替えられても、先は読まない
        try FileManager.default.removeItem(at: base.appending(path: "f/sub/a.txt"))
        try FileManager.default.createSymbolicLink(at: base.appending(path: "f/sub/a.txt"), withDestinationURL: base.appending(path: "secret"))
        #expect(try await ask([1, first, 2, 0, 0, 5]) == nil)

        let second = offers.add([base.appending(path: "secret")])
        #expect(try await ask([1, first]) != nil) // 貼り付けの途中
        let third = offers.add([base.appending(path: "f")])
        #expect(try await ask([1, second]) == nil) // 使われないまま置き換えられた
        offers.clear()
        #expect(try await ask([1, third]) == nil)
        #expect(throws: FileRequest.Malformed.self) { _ = try FileRequest(read: Data(repeating: 0xFF, count: 24)) }
    }

    private func coordinatedRead(_ url: URL) async -> Data? {
        await withCheckedContinuation { c in
            DispatchQueue.global().async {
                var data: Data?, error: NSError?
                NSFileCoordinator().coordinate(readingItemAt: url, options: [], error: &error) { data = try? Data(contentsOf: $0) }
                c.resume(returning: data)
            }
        }
    }

    @Test func stagedFilesAreFilledWhenRead() async throws {
        let content = Data((0..<1_000_000).map { UInt8(truncatingIfNeeded: $0 &* 7 &+ $0 >> 8) })
        let listing = Data(#"{"files":[{"path":"d","dir":true,"size":0,"modified":0},{"path":"d/a","dir":false,"size":1000000,"modified":1000},{"path":"b","dir":false,"size":5,"modified":0},{"path":"c","dir":false,"size":9,"modified":0},{"path":"e","dir":false,"size":0,"modified":0}]}"#.utf8)
        let stage = try await RemoteFileStage.make(listing: listing) { index, offset, length in
            switch index {
            case 1: content.subdata(in: Int(offset)..<Int(offset) + length)
            case 2: Data("hello".utf8)
            default: Data("short".utf8) // 途中で短くなったファイル
            }
        }
        #expect(stage.roots.map(\.lastPathComponent) == ["d", "b", "c", "e"])
        #expect(RemoteFileStage.contains(stage.roots[0]))
        // 読めないファイルは、macOS がほかのアプリのクリップボードから隠してしまう
        #expect(stage.roots.allSatisfy { access($0.path, R_OK) == 0 })
        let file = stage.roots[0].appending(path: "a")
        #expect(await coordinatedRead(file) == content)
        #expect(try FileManager.default.attributesOfItem(atPath: file.path)[.modificationDate] as? Date == Date(timeIntervalSince1970: 1000))
        #expect(await coordinatedRead(stage.roots[1]) == Data("hello".utf8))
        #expect(try Data(contentsOf: stage.roots[1]) == Data("hello".utf8))
        #expect(await coordinatedRead(stage.roots[2]) == nil)
        #expect(!FileManager.default.fileExists(atPath: stage.roots[2].path))
        #expect(await coordinatedRead(stage.roots[3]) == Data())
        stage.close()
        #expect(!FileManager.default.fileExists(atPath: stage.roots[0].path))
    }

    /// 登録が終わる前に公開すると、最初の方のファイルが空のままコピーされる。
    @Test func everyStagedFileIsWatchedOnceReady() async throws {
        let files = (0..<300).map { #"{"path":"d/\#($0)","dir":false,"size":1,"modified":0}"# }.joined(separator: ",")
        let listing = Data(#"{"files":[{"path":"d","dir":true,"size":0,"modified":0},\#(files)]}"#.utf8)
        let stage = try await RemoteFileStage.make(listing: listing) { _, _, _ in Data("x".utf8) }
        defer { stage.close() }
        for i in 0..<300 { #expect(await coordinatedRead(stage.roots[0].appending(path: "\(i)")) == Data("x".utf8)) }
    }

    @Test(arguments: ["../x", "/x", "a//x", "", ".", "a/../../x", "missing/x"]) func stageRejectsPathsOutside(path: String) async {
        let listing = Data(#"{"files":[{"path":"\#(path)","dir":false,"size":1,"modified":0}]}"#.utf8)
        await #expect(throws: RemoteFileStage.Failure.self) { _ = try await RemoteFileStage.make(listing: listing) { _, _, _ in Data() } }
    }

    @Test func rejectsHugeFrames() {
        var d = FrameDecoder()
        d.append(Data([0xFF, 0xFF, 0xFF, 0xFF, 1]))
        #expect(throws: FrameDecoder.TooLarge.self) { _ = try d.next() }
    }

    @Test func mapsKeys() {
        var map = KeyMap()
        #expect(map.winKey(for: 0x08) == .scan(0x2E)) // C
        #expect(map.winKey(for: 0x37) == .scan(0x1D)) // ⌘ → Ctrl
        #expect(map.winKey(for: 0x66) == .virtual(0x1A))
        #expect(map.winKey(for: 0x5C) == .virtual(0x69)) // テンキー 9
        map.command = .windows
        #expect(map.winKey(for: 0x36) == .extended(0x5C))
    }
}

@Suite struct DiscoveryTests {
    private func pc(_ id: String, _ host: String, _ interface: String?, wired: Bool) -> DiscoveredPC {
        DiscoveredPC(id: id, name: id, host: host, port: 1, interface: interface, isWired: wired)
    }

    @Test func prefersWiredRouteRegardlessOfOrder() {
        let wifi = pc("a", "192.168.1.2", "en0", wired: false), cable = pc("a", "169.254.3.4", "en1", wired: true)
        #expect(Discovery.preferred([wifi, cable]) == [cable])
        #expect(Discovery.preferred([cable, wifi]) == [cable])
        #expect(Discovery.preferred([pc("b", "1.1.1.1", nil, wired: false), wifi]).map(\.id) == ["a", "b"])
    }

    @Test func scopesHostToInterface() {
        #expect(pc("a", "169.254.3.4", "en1", wired: true).scopedHost == "169.254.3.4%en1")
        #expect(pc("a", "127.0.0.1", nil, wired: false).scopedHost == "127.0.0.1")
    }
}
