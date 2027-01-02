import AppKit
import ApplicationServices
import AVFoundation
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

    var displayQualitySetting: DisplayQuality?

    private var audioSetting: Bool?
    private var audioVolumeSetting: Double?
    /// 音を鳴らす先。nil なら Mac の設定に従う。
    var audioOutput: String?

    private var microphoneSetting: Bool?
    /// 使うマイク。nil なら Mac の設定に従う。
    var microphoneInput: String?

    /// Mac のマイクを Windows に送るか。
    var usesMicrophone: Bool {
        get { microphoneSetting ?? false }
        set { microphoneSetting = newValue }
    }

    /// Windows の音を Mac で鳴らすか。
    var playsAudio: Bool {
        get { audioSetting ?? false }
        set { audioSetting = newValue }
    }

    var audioVolume: Double {
        get { audioVolumeSetting ?? 1 }
        set { audioVolumeSetting = newValue }
    }

    var displayQuality: DisplayQuality {
        get { displayQualitySetting ?? .standard }
        set { displayQualitySetting = newValue }
    }

    var sharesClipboard: Bool {
        get { clipboardSharing ?? true }
        set { clipboardSharing = newValue }
    }
}

@Observable final class AppModel {
    enum Status: Equatable {
        case needsPermission, unpaired, connecting(String), connected(String, wired: Bool), needsPairing(String)

        var title: String {
            switch self {
            case .needsPermission: "アクセシビリティの許可が必要です"
            case .unpaired: "Windows PCが登録されていません"
            case .connecting(let name): "「\(name)」を探しています…"
            case .connected(let name, let wired): "「\(name)」と接続中" + (wired ? "（有線）" : "")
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
    /// 接続中の Windows が、仮想モニターの表示に対応しているか。
    private(set) var supportsDisplay = false
    private(set) var supportsAudio = false
    enum AudioState: Equatable { case off, connecting, playing(device: String, isVirtual: Bool), unavailable }
    private(set) var audioState = AudioState.off
    let audio = AudioPlayer()
    private(set) var supportsMicrophone = false
    enum MicrophoneState: Equatable { case off, connecting, live(device: String), unavailable }
    private(set) var microphoneState = MicrophoneState.off
    private(set) var microphoneDenied = false
    let microphone = MicrophoneCapture()

    /// マイクの音を Windows に送っている最中か。
    var isMicrophoneLive: Bool { if case .live = microphoneState { microphone.isRunning } else { false } }

    var preferences: Preferences {
        didSet {
            guard preferences != oldValue else { return }
            if let data = try? JSONEncoder().encode(preferences) { UserDefaults.standard.set(data, forKey: "preferences") }
            applyOptions()
            if preferences.sharesClipboard != oldValue.sharesClipboard { applyClipboardSharing() }
            if preferences.displayQuality != oldValue.displayQuality { requestDisplay() }
            applyAudio()
            applyMicrophone()
        }
    }

    private let clipboard = ClipboardMonitor()
    private let files = FileOffers()
    private(set) var isConnected = false
    private var isWired = false
    private var wasRejected = false
    private var connection: PeerConnection?
    /// 古い接続から遅れて届いた通知を見分けるための番号。未接続なら 0。
    private var generation = 0
    private var lastGeneration = 0
    private struct Route { var host: String; var scopedHost: String; var port: UInt16; var isWired: Bool }
    /// Wi-Fi で接続したまま試している有線の接続。認証が済んだら乗り換える。
    private var candidate: (connection: PeerConnection, generation: Int, route: Route)?
    private var nextUpgrade = Date.distantPast
    /// Mac で最後にコピーされ、まだ貼り付けられるファイル。
    private var offeredFiles: (urls: [URL], changeCount: Int)?
    private var monitors: [WinMonitor] = []
    private var route: Route?
    private var displayConnection: PeerConnection?
    private var displaySize: (width: Int, height: Int)?
    private var nextDisplayAttempt = Date.distantPast
    private var audioConnection: PeerConnection?
    private var nextAudioAttempt = Date.distantPast
    private var microphoneConnection: PeerConnection?
    private var nextMicrophoneAttempt = Date.distantPast
    private var loop: Task<Void, Never>?
    @ObservationIgnored private var capture: InputCapture!
    @ObservationIgnored private(set) var display: DisplaySession!

    init() {
        let saved = UserDefaults.standard.data(forKey: "preferences")
        preferences = saved.flatMap { try? JSONDecoder().decode(Preferences.self, from: $0) } ?? Preferences()
        capture = InputCapture { [weak self] remote in
            DispatchQueue.main.async {
                self?.isRemote = remote
                if remote { self?.clipboard.checkNow() } else { self?.display.controlReturned() }
            }
        }
        display = DisplaySession(capture: capture, actions: .init(
            connect: { [weak self] in self?.connectDisplay(width: $0, height: $1) },
            disconnect: { [weak self] in self?.disconnectDisplay(ending: true) },
            setVisible: { [weak self] in self?.displayConnection?.setDisplayVisible($0) }))
    }

    var status: Status {
        if !hasPermission { return .needsPermission }
        guard let peer else { return .unpaired }
        if isConnected { return .connected(peer.name, wired: isWired) }
        return wasRejected ? .needsPairing(peer.name) : .connecting(peer.name)
    }

    func start() {
        guard loop == nil else { return }
        // clientID を確定させる
        if let data = try? JSONEncoder().encode(preferences) { UserDefaults.standard.set(data, forKey: "preferences") }
        peer = PeerStore.load()
        applyOptions()
        applyAudio()
        applyMicrophone()
        observeSystem()
        RemoteFileStage.removeLeftovers()
        if !hasPermission { requestPermission() }
        loop = Task { [weak self] in
            var tick = 0
            while !Task.isCancelled {
                guard let self else { return }
                self.checkPermission()
                if tick % 3 == 0 {
                    await self.searchAndConnect()
                    await self.switchToWired()
                }
                if self.isConnected, self.displayConnection == nil, self.display.needsConnection, Date() >= self.nextDisplayAttempt {
                    self.display.connect()
                }
                self.connectAudio()
                self.connectMicrophone()
                tick += 1
                try? await Task.sleep(for: .seconds(1))
            }
        }
    }

    func stop() {
        loop?.cancel()
        disconnectAudio()
        disconnectMicrophone()
        display.close()
        capture.stop()
        connection?.cancel()
        candidate?.connection.cancel()
        clipboard.stopAndWait()
    }

    func requestPermission() {
        _ = AXIsProcessTrustedWithOptions(["AXTrustedCheckOptionPrompt": true] as CFDictionary)
    }

    // MARK: - ペアリングと接続

    /// `pc` は自動検出で見つけた PC。アドレスを直接入力したときは nil。
    func pair(host: String, pc: DiscoveredPC?, code: String) {
        pairingError = nil
        isPairing = true
        cancelCandidate()
        connect(pc.map(route) ?? Route(host: host, scopedHost: host, port: Wire.defaultPort, isWired: false), credential: .code(code))
    }

    func forgetPeer() {
        display.close()
        cancelCandidate()
        disconnect()
        PeerStore.delete()
        peer = nil
        wasRejected = false
        preferences.placement = nil
    }

    private func searchAndConnect() async {
        guard !isConnected, !isPairing else { return }
        discovered = await Discovery.scan()
        guard !isConnected, !isPairing, !wasRejected, connection == nil, candidate == nil, let peer else { return }
        // IP アドレスが変わっていても、ID が同じなら見つけた方へ繋ぐ
        let found = discovered.first { $0.id == peer.id }
        connect(found.map(route) ?? Route(host: peer.host, scopedHost: peer.host, port: peer.port, isWired: false),
                credential: .key(peer.key, serverID: peer.id))
    }

    /// Wi-Fi で接続中に LAN アダプタでも繋がるようになったら、そちらへ乗り換える。操作中や転送中は待つ。
    private func switchToWired() async {
        func canSwitch() -> Bool { isConnected && !isWired && !isRemote && !isPairing && candidate == nil && Date() >= nextUpgrade }
        guard canSwitch(), let peer, let current = connection else { return }
        guard let found = await Discovery.scan(wiredOnly: true).first(where: { $0.id == peer.id }),
              await !current.isTransferring(), canSwitch(), connection === current, self.peer == peer else { return }
        nextUpgrade = Date().addingTimeInterval(60) // 失敗したときに繰り返さない
        let route = route(found)
        let new = open(route, credential: .key(peer.key, serverID: peer.id))
        candidate = (new, lastGeneration, route)
        new.start()
    }

    private func cancelCandidate() {
        candidate?.connection.cancel()
        candidate = nil
    }

    private func handleCandidate(_ event: PeerConnection.Event) {
        guard let new = candidate else { return }
        candidate = nil
        guard case .ready = event else {
            if !isConnected { offeredFiles = nil }
            return new.connection.cancel()
        }
        let files = offeredFiles
        disconnect()
        generation = new.generation
        connection = new.connection
        handle(event, route: new.route)
        // 乗り換える前にコピーしたファイルも、引き続き貼り付けられるようにする
        if preferences.sharesClipboard, let files, files.changeCount == NSPasteboard.general.changeCount {
            offeredFiles = files
            new.connection.sendFileOffer(self.files.add(files.urls))
        }
    }

    private func route(_ pc: DiscoveredPC) -> Route {
        Route(host: pc.host, scopedHost: pc.scopedHost, port: pc.port, isWired: pc.isWired)
    }

    private func connect(_ route: Route, credential: PeerConnection.Credential) {
        disconnect()
        let connection = open(route, credential: credential)
        generation = lastGeneration
        self.connection = connection
        connection.start()
    }

    private func open(_ route: Route, credential: PeerConnection.Credential) -> PeerConnection {
        lastGeneration += 1
        let current = lastGeneration
        return PeerConnection(host: route.scopedHost, port: route.port, credential: credential, clientID: preferences.clientID,
                              clientName: Host.current().localizedName ?? "Mac") { [weak self] event in
            DispatchQueue.main.async {
                guard let self else { return }
                if self.generation == current {
                    self.handle(event, route: route)
                } else if self.candidate?.generation == current {
                    self.handleCandidate(event)
                }
            }
        }
    }

    private func disconnect() {
        generation = 0
        supportsDisplay = false
        supportsAudio = false
        supportsMicrophone = false
        disconnectAudio()
        disconnectMicrophone()
        disconnectDisplay(ending: false)
        if candidate == nil { offeredFiles = nil } // 乗り換え中なら、新しい接続に引き継ぐ
        isWired = false
        connection?.cancel()
        connection = nil
        isConnected = false
        monitors = []
        capture.setSink(nil)
        clipboard.stop()
        files.clear()
        refreshLayout()
    }

    private func handle(_ event: PeerConnection.Event, route: Route) {
        switch event {
        case .ready(let id, let name, let newKey):
            guard let key = newKey ?? peer?.key else { return }
            let updated = SavedPeer(id: id, name: name, host: route.host, port: route.port, key: key)
            if updated != peer {
                if peer?.id != id { preferences.placement = nil }
                if !PeerStore.save(updated) { pairingError = "キーチェーンに保存できませんでした。次回はペアリングが必要になります。" }
                peer = updated
            }
            isPairing = false
            wasRejected = false
            isConnected = true
            self.route = route
            if let connection {
                Task {
                    let (display, audio, microphone) = (await connection.supports(.display), await connection.supports(.audio), await connection.supports(.microphone))
                    guard self.connection === connection else { return }
                    (supportsDisplay, supportsAudio, supportsMicrophone) = (display, audio, microphone)
                    (nextAudioAttempt, nextMicrophoneAttempt) = (.distantPast, .distantPast)
                    connectAudio()
                    connectMicrophone()
                }
            }
            isWired = route.isWired || connection?.usesWiredInterface == true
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
            display.update(monitors: list)
        case .display, .displayFailed, .media, .cursorMoved: break // 映像用の接続にだけ届く
        case .audio, .audioStarted, .audioFailed: break // 音声用の接続にだけ届く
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

    // MARK: - サブモニター

    func startDisplay() {
        guard isConnected, supportsDisplay || display.isOpen else { return }
        display.open(menu: DisplayMenu(model: self))
    }

    private func connectDisplay(width: Int, height: Int) {
        displaySize = (width, height)
        guard isConnected, let route, let peer else { return } // つながり次第、start の繰り返しから呼ばれる
        disconnectDisplay(ending: false)
        nextDisplayAttempt = Date().addingTimeInterval(3)
        let video = display.video
        let box = ConnectionBox()
        let new = PeerConnection(host: route.scopedHost, port: route.port, channel: .display, credential: .key(peer.key, serverID: peer.id),
                                 clientID: preferences.clientID, clientName: Host.current().localizedName ?? "Mac") { [weak self] event in
            // 映像は、画面の描画を待たずに受信したスレッドで処理する
            if case .media(let packet) = event, packet.kind != .cursor {
                if video.show(packet) { box.connection?.requestKeyframe() }
                return
            }
            DispatchQueue.main.async {
                guard let self, let connection = box.connection, self.displayConnection === connection else { return }
                self.handleDisplay(event)
            }
        }
        box.connection = new
        displayConnection = new
        new.start()
    }

    private func disconnectDisplay(ending: Bool) {
        guard let current = displayConnection else { return }
        displayConnection = nil
        if ending { current.endDisplay() } else { current.cancel() }
        display.disconnected()
    }

    private func requestDisplay() {
        guard let displaySize else { return }
        displayConnection?.requestDisplay(width: displaySize.width, height: displaySize.height, megabits: preferences.displayQuality.megabits)
    }

    private func handleDisplay(_ event: PeerConnection.Event) {
        switch event {
        case .ready:
            displayConnection?.setDisplayVisible(display.isOnScreen)
            requestDisplay()
        case .display(let id, let width, let height): display.started(monitorID: id, width: width, height: height)
        case .displayFailed(let code):
            displayConnection?.cancel()
            displayConnection = nil
            display.failed(displayMessage(for: code))
        case .media(let packet): display.show(cursor: packet)
        case .cursorMoved(let position): display.move(cursor: position)
        case .closed:
            displayConnection = nil
            display.disconnected()
        default: break
        }
    }

    // MARK: - 音声

    private func applyAudio() {
        audio.outputID = preferences.audioOutput
        audio.volume = preferences.audioVolume
        if preferences.playsAudio { connectAudio() } else { disconnectAudio() }
    }

    /// つながっていなければ始める。切れたときは、start の繰り返しから呼ばれてつなぎ直す。
    private func connectAudio() {
        guard preferences.playsAudio, isConnected, supportsAudio, audioConnection == nil, Date() >= nextAudioAttempt,
              let route, let peer else { return }
        nextAudioAttempt = Date().addingTimeInterval(3)
        audio.start()
        audioState = .connecting
        let buffer = audio.buffer
        let box = ConnectionBox()
        let new = PeerConnection(host: route.scopedHost, port: route.port, channel: .audio, credential: .key(peer.key, serverID: peer.id),
                                 clientID: preferences.clientID, clientName: Host.current().localizedName ?? "Mac") { [weak self] event in
            if case .audio(let data) = event { return buffer.write(data) }
            DispatchQueue.main.async {
                guard let self, let connection = box.connection, self.audioConnection === connection else { return }
                switch event {
                case .audioStarted(let device, let isVirtual): self.audioState = .playing(device: device, isVirtual: isVirtual)
                case .audioFailed: self.audioState = .unavailable
                case .closed: self.disconnectAudio()
                default: break
                }
            }
        }
        box.connection = new
        audioConnection = new
        new.start()
    }

    private func disconnectAudio() {
        guard let current = audioConnection else { return }
        audioConnection = nil
        current.cancel()
        audio.stop()
        audioState = .off
    }

    // MARK: - マイク

    private func applyMicrophone() {
        microphone.inputID = preferences.microphoneInput
        guard preferences.usesMicrophone else { return disconnectMicrophone() }
        if AVCaptureDevice.authorizationStatus(for: .audio) == .notDetermined {
            AVCaptureDevice.requestAccess(for: .audio) { @Sendable [weak self] _ in
                DispatchQueue.main.async { self?.connectMicrophone() }
            }
        } else {
            connectMicrophone()
        }
    }

    private func connectMicrophone() {
        let status = AVCaptureDevice.authorizationStatus(for: .audio)
        let denied = status == .denied || status == .restricted
        if denied != microphoneDenied { microphoneDenied = denied }
        guard preferences.usesMicrophone, status == .authorized, isConnected, supportsMicrophone, microphoneConnection == nil,
              Date() >= nextMicrophoneAttempt, let route, let peer else { return }
        nextMicrophoneAttempt = Date().addingTimeInterval(3)
        microphoneState = .connecting
        let box = ConnectionBox()
        let new = PeerConnection(host: route.scopedHost, port: route.port, channel: .microphone, credential: .key(peer.key, serverID: peer.id),
                                 clientID: preferences.clientID, clientName: Host.current().localizedName ?? "Mac") { [weak self] event in
            DispatchQueue.main.async {
                guard let self, let connection = box.connection, self.microphoneConnection === connection else { return }
                switch event {
                case .audioStarted(let device, _): // Windows で受け取れるようになるまでは、マイクを使わない
                    self.microphoneState = .live(device: device)
                    self.microphone.start { connection.sendAudio($0) }
                case .audioFailed:
                    self.microphoneState = .unavailable
                    self.microphone.stop()
                case .closed: self.disconnectMicrophone()
                default: break
                }
            }
        }
        box.connection = new
        microphoneConnection = new
        new.start()
    }

    private func disconnectMicrophone() {
        guard let current = microphoneConnection else { return }
        microphoneConnection = nil
        microphone.stop()
        current.cancel()
        microphoneState = .off
    }

    func openMicrophoneSettings() {
        NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone")!)
    }

    private func displayMessage(for code: String) -> String {
        switch code {
        case "no-driver": "Windowsに仮想モニターのドライバがありません。WindowsでWindensを開き、「サブモニター」の案内に従って入れてください。"
        case "attach-failed": "Windowsで仮想モニターを有効にできませんでした。Windowsのディスプレイの設定を確認してください。"
        case "encoder-failed": "Windowsで映像を圧縮できませんでした。グラフィックスドライバを更新してください。Windowsの「N」エディションでは、メディア機能パックも必要です。"
        default: "Windowsの画面を取り込めませんでした。"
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
        let monitors = monitors.filter { !$0.isVirtual } // 仮想モニターは Mac の中に映るので、周りには並べない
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
            clipboard.start { connection.send($0) } onFiles: { [weak self, files] urls in
                let changeCount = NSPasteboard.general.changeCount
                connection.sendFileOffer(files.add(urls))
                DispatchQueue.main.async {
                    guard let self, self.connection === connection else { return }
                    self.offeredFiles = (urls, changeCount)
                }
            }
        } else {
            clipboard.stop()
            files.clear()
            offeredFiles = nil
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

/// コールバックから、作ったばかりの接続を参照するための入れ物。start より前に設定する。
private nonisolated final class ConnectionBox: @unchecked Sendable {
    weak var connection: PeerConnection?
}
