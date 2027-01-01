import AppKit
import ApplicationServices
import Carbon
import Observation

struct Preferences: Codable, Equatable {
    struct Placement: Codable, Equatable {
        var x: Double
        var y: Double
        var scale: Double
    }

    var clientID = UUID().uuidString
    var keyMap = KeyMap()
    var pushThreshold = 40.0
    var pointerSpeed = 1.0
    var scrollSpeed = 1.0
    var invertScroll = false
    var placement: Placement?
    /// 以前の版で保存した設定も読めるよう、省略可能にしている。
    var clipboardSharing: Bool?

    var sharesClipboard: Bool {
        get { clipboardSharing ?? true }
        set { clipboardSharing = newValue }
    }
}

@Observable final class AppModel {
    enum Status: Equatable {
        case needsPermission, unpaired, connecting(String), connected(String), needsPairing(String)

        var title: String {
            switch self {
            case .needsPermission: "アクセシビリティの許可が必要です"
            case .unpaired: "Windows PCが登録されていません"
            case .connecting(let name): "「\(name)」を探しています…"
            case .connected(let name): "「\(name)」と接続中"
            case .needsPairing(let name): "「\(name)」とペアリングし直してください"
            }
        }
    }

    private(set) var hasPermission = AXIsProcessTrusted()
    private(set) var isRemote = false
    private(set) var secureInput = false
    private(set) var clipboardDenied = false
    private(set) var peer: SavedPeer?
    private(set) var discovered: [DiscoveredPC] = []
    private(set) var layout: DisplayLayout?
    private(set) var isPairing = false
    private(set) var pairingError: String?
    private(set) var fileError: String?

    var preferences: Preferences {
        didSet {
            guard preferences != oldValue else { return }
            if let data = try? JSONEncoder().encode(preferences) { UserDefaults.standard.set(data, forKey: "preferences") }
            applyOptions()
            if preferences.sharesClipboard != oldValue.sharesClipboard { applyClipboardSharing() }
        }
    }

    private let clipboard = ClipboardMonitor()
    private let files = FileOffers()
    private var isConnected = false
    private var wasRejected = false
    private var connection: PeerConnection?
    /// 古い接続から遅れて届いた通知を見分けるための番号。
    private var generation = 0
    private var monitors: [WinMonitor] = []
    private var loop: Task<Void, Never>?
    @ObservationIgnored private var capture: InputCapture!

    init() {
        let saved = UserDefaults.standard.data(forKey: "preferences")
        preferences = saved.flatMap { try? JSONDecoder().decode(Preferences.self, from: $0) } ?? Preferences()
        capture = InputCapture { [weak self] remote in
            DispatchQueue.main.async {
                self?.isRemote = remote
                if remote { self?.clipboard.checkNow() }
            }
        }
    }

    var status: Status {
        if !hasPermission { return .needsPermission }
        guard let peer else { return .unpaired }
        if isConnected { return .connected(peer.name) }
        return wasRejected ? .needsPairing(peer.name) : .connecting(peer.name)
    }

    func start() {
        guard loop == nil else { return }
        // clientID を確定させる
        if let data = try? JSONEncoder().encode(preferences) { UserDefaults.standard.set(data, forKey: "preferences") }
        peer = PeerStore.load()
        applyOptions()
        observeSystem()
        RemoteFileStage.removeLeftovers()
        if !hasPermission { requestPermission() }
        loop = Task { [weak self] in
            var tick = 0
            while !Task.isCancelled {
                guard let self else { return }
                self.checkPermission()
                if tick % 3 == 0 { await self.searchAndConnect() }
                tick += 1
                try? await Task.sleep(for: .seconds(1))
            }
        }
    }

    func stop() {
        loop?.cancel()
        capture.stop()
        connection?.cancel()
        clipboard.stopAndWait()
    }

    func requestPermission() {
        _ = AXIsProcessTrustedWithOptions(["AXTrustedCheckOptionPrompt": true] as CFDictionary)
    }

    // MARK: - ペアリングと接続

    func pair(host: String, port: UInt16 = Wire.defaultPort, code: String) {
        pairingError = nil
        isPairing = true
        connect(host: host, port: port, credential: .code(code))
    }

    func forgetPeer() {
        disconnect()
        PeerStore.delete()
        peer = nil
        wasRejected = false
        preferences.placement = nil
    }

    private func searchAndConnect() async {
        guard !isConnected, !isPairing else { return }
        discovered = await Discovery.scan()
        guard !isConnected, !isPairing, !wasRejected, connection == nil, let peer else { return }
        // IP アドレスが変わっていても、ID が同じなら見つけた方へ繋ぐ
        let found = discovered.first { $0.id == peer.id }
        connect(host: found?.host ?? peer.host, port: found?.port ?? peer.port, credential: .key(peer.key, serverID: peer.id))
    }

    private func connect(host: String, port: UInt16, credential: PeerConnection.Credential) {
        disconnect()
        let current = generation
        let connection = PeerConnection(host: host, port: port, credential: credential, clientID: preferences.clientID,
                                        clientName: Host.current().localizedName ?? "Mac") { [weak self] event in
            DispatchQueue.main.async {
                guard let self, self.generation == current else { return }
                self.handle(event, host: host, port: port)
            }
        }
        self.connection = connection
        connection.start()
    }

    private func disconnect() {
        generation += 1
        connection?.cancel()
        connection = nil
        isConnected = false
        monitors = []
        capture.setSink(nil)
        clipboard.stop()
        files.clear()
        refreshLayout()
    }

    private func handle(_ event: PeerConnection.Event, host: String, port: UInt16) {
        switch event {
        case .ready(let id, let name, let newKey):
            guard let key = newKey ?? peer?.key else { return }
            let updated = SavedPeer(id: id, name: name, host: host, port: port, key: key)
            if updated != peer {
                if peer?.id != id { preferences.placement = nil }
                if !PeerStore.save(updated) { pairingError = "キーチェーンに保存できませんでした。次回はペアリングが必要になります。" }
                peer = updated
            }
            isPairing = false
            wasRejected = false
            isConnected = true
            if let connection { capture.setSink { connection.send($0) } }
            if preferences.sharesClipboard { applyClipboardSharing() }
        case .clipboard(let content):
            if preferences.sharesClipboard { clipboard.set(content) }
        case .fileRequest(let request):
            guard let connection else { return }
            files.handle(request) { connection.reply(to: request, $0) }
        case .fileOffer(let offer):
            guard preferences.sharesClipboard, let connection else { return }
            receiveFiles(offer, from: connection)
        case .monitors(let list):
            monitors = list
            refreshLayout()
        case .closed(let failure):
            disconnect()
            if isPairing {
                isPairing = false
                pairingError = message(for: failure)
            } else if failure == .notPaired {
                wasRejected = true
            }
        }
    }

    private func message(for failure: PeerConnection.Failure) -> String {
        switch failure {
        case .unreachable, .timedOut, .lost:
            "接続できませんでした。Windowsでアプリが起動しているか、ファイアウォールで許可されているか確認してください。"
        case .badCode: "コードが違います。Windowsに表示されているコードを確認してください。"
        case .pairingClosed: "Windowsのアプリで「新しいMacを登録する」を押してから、表示されたコードを入力してください。"
        case .notPaired: "登録が見つかりません。ペアリングし直してください。"
        case .incompatible: "両方のアプリを同じバージョンにしてください。"
        case .untrusted: "接続先を確認できなかったため中止しました。"
        }
    }

    // MARK: - 配置

    func place(_ side: DisplayLayout.Side) {
        guard let layout else { return }
        store(layout.placed(side))
    }

    func moveMonitors(by offset: CGVector) {
        guard var layout else { return }
        layout.origin.x += offset.dx
        layout.origin.y += offset.dy
        store(layout.snapped())
    }

    var monitorScale: Double {
        get { layout?.scale ?? 1 }
        set {
            guard var layout, newValue != layout.scale else { return }
            // 中心を保ったまま拡大縮小する
            let bounds = layout.monitors.map(\.frame).union
            layout.origin.x += bounds.width * (layout.scale - newValue) / 2
            layout.origin.y += bounds.height * (layout.scale - newValue) / 2
            layout.scale = newValue
            store(layout.snapped())
        }
    }

    private func store(_ layout: DisplayLayout) {
        preferences.placement = .init(x: layout.origin.x, y: layout.origin.y, scale: layout.scale)
        refreshLayout()
    }

    private func refreshLayout() {
        let screens = CursorControl.screens()
        if monitors.isEmpty || screens.isEmpty {
            layout = nil
        } else if let p = preferences.placement {
            layout = DisplayLayout(macScreens: screens, monitors: monitors, origin: CGPoint(x: p.x, y: p.y), scale: p.scale).snapped()
        } else {
            layout = DisplayLayout(macScreens: screens, monitors: monitors, origin: .zero,
                                   scale: DisplayLayout.defaultScale(for: monitors)).placed(.above)
        }
        capture.update(layout: layout)
    }

    // MARK: - クリップボード

    private func applyClipboardSharing() {
        guard isConnected, let connection else { return }
        connection.setClipboardSharing(preferences.sharesClipboard)
        if preferences.sharesClipboard {
            clipboard.start { connection.send($0) } onFiles: { [files] in connection.sendFileOffer(files.add($0)) }
        } else {
            clipboard.stop()
            files.clear()
        }
    }

    private func receiveFiles(_ offer: UInt32, from connection: PeerConnection) {
        fileError = nil
        let current = generation
        clipboard.setFiles { [weak self] in
            do {
                let listing = try await connection.listFiles(offer: offer)
                return try await RemoteFileStage.make(listing: listing) {
                    try await connection.readFile(offer: offer, index: $0, offset: $1, length: $2)
                }
            } catch {
                await MainActor.run { [weak self] in
                    guard let self, self.generation == current else { return }
                    self.fileError = "Windowsでコピーしたファイルを受け取れませんでした。数が多いとき（\(RemoteFileStage.maxFiles)個まで）は、zipにまとめてからコピーしてください。"
                }
                return nil
            }
        }
    }

    // MARK: - システムの状態

    private func applyOptions() {
        capture.update(options: .init(keyMap: preferences.keyMap, pushThreshold: preferences.pushThreshold,
                                      pointerSpeed: preferences.pointerSpeed, scrollSpeed: preferences.scrollSpeed,
                                      invertScroll: preferences.invertScroll))
    }

    private func checkPermission() {
        let trusted = AXIsProcessTrusted()
        if trusted != hasPermission { hasPermission = trusted }
        // 許可が取り消されたまま入力を握り続けると Mac が操作できなくなるので、すぐに止める
        if trusted { _ = capture.start() } else if capture.isRunning { capture.stop() }
        let secure = IsSecureEventInputEnabled()
        if secure != secureInput { secureInput = secure }
        let denied = NSPasteboard.general.accessBehavior == .alwaysDeny
        if denied != clipboardDenied { clipboardDenied = denied }
    }

    private func observeSystem() {
        NotificationCenter.default.addObserver(forName: NSApplication.didChangeScreenParametersNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.refreshLayout() }
        }
        let goHome: @Sendable (Notification) -> Void = { [weak self] _ in
            MainActor.assumeIsolated { self?.capture.returnToMac() }
        }
        let workspace = NSWorkspace.shared.notificationCenter
        for name in [NSWorkspace.willSleepNotification, NSWorkspace.screensDidSleepNotification, NSWorkspace.sessionDidResignActiveNotification] {
            workspace.addObserver(forName: name, object: nil, queue: .main, using: goHome)
        }
        DistributedNotificationCenter.default().addObserver(forName: .init("com.apple.screenIsLocked"), object: nil, queue: .main, using: goHome)
    }
}
