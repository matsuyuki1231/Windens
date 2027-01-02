import AppKit
import AVFoundation
import Observation
import SwiftUI

/// Windows のサブモニターとしての全画面表示。接続は AppModel が用意し、ここは表示と操作の切り替えを受け持つ。
@Observable final class DisplaySession: NSObject, NSWindowDelegate {
    enum Phase: Equatable { case connecting, showing, failed(String) }

    /// 接続先への働きかけ。
    struct Actions {
        var connect: (_ width: Int, _ height: Int) -> Void
        var disconnect: () -> Void
        var setVisible: (Bool) -> Void
    }

    private(set) var isOpen = false
    private(set) var phase = Phase.connecting
    private(set) var isMenuVisible = false
    /// Windows に Mac の画面と同じ解像度がなく、余白付きで表示している。
    private(set) var hasWrongSize = false

    @ObservationIgnored let video = VideoOutput()
    @ObservationIgnored private let capture: InputCapture
    @ObservationIgnored private let actions: Actions
    @ObservationIgnored private var window: NSWindow?
    @ObservationIgnored private var view: DisplayView?
    @ObservationIgnored private var requested: (width: Int, height: Int)?
    @ObservationIgnored private var monitorID: String?
    @ObservationIgnored private var monitors: [WinMonitor] = []
    @ObservationIgnored private var isFullScreen = false
    @ObservationIgnored private(set) var isOnScreen = false
    @ObservationIgnored private var isCapturing = false
    @ObservationIgnored private var activity: NSObjectProtocol?
    @ObservationIgnored private var spaceObserver: NSObjectProtocol?

    init(capture: InputCapture, actions: Actions) {
        self.capture = capture
        self.actions = actions
    }

    /// 接続し直すときに、いつ求めればよいか。
    var needsConnection: Bool { isOpen && requested != nil && phase == .connecting }

    // MARK: - 開始と終了

    func open(menu: some View) {
        guard !isOpen else {
            window?.makeKeyAndOrderFront(nil) // 別の画面にいれば、そこへ移る
            return NSApp.activate()
        }
        isOpen = true
        phase = .connecting
        isMenuVisible = false
        hasWrongSize = false
        let screen = NSScreen.main ?? NSScreen.screens[0]
        let window = NSWindow(contentRect: screen.visibleFrame, styleMask: [.titled, .closable, .resizable, .fullSizeContentView],
                              backing: .buffered, defer: false, screen: screen)
        window.title = "Windens サブモニター"
        window.titlebarAppearsTransparent = true
        window.isReleasedWhenClosed = false
        window.isRestorable = false
        window.collectionBehavior = [.fullScreenPrimary]
        window.backgroundColor = .black
        window.delegate = self
        let view = DisplayView(video: video, menu: menu)
        window.contentView = view
        self.window = window
        self.view = view
        spaceObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.activeSpaceDidChangeNotification, object: nil, queue: .main) { [weak self] _ in
                MainActor.assumeIsolated { self?.spaceChanged() }
            }
        window.makeKeyAndOrderFront(nil)
        NSApp.activate()
        window.toggleFullScreen(nil)
    }

    func close() {
        guard isOpen else { return }
        isOpen = false
        stopCapture()
        actions.disconnect()
        if let spaceObserver { NSWorkspace.shared.notificationCenter.removeObserver(spaceObserver) }
        spaceObserver = nil
        setActivity(false)
        requested = nil
        monitorID = nil
        isOnScreen = false
        let window = window
        self.window = nil
        view = nil
        window?.delegate = nil
        isFullScreen = false
        window?.close()
    }

    func resume() {
        isMenuVisible = false
        updateCapture()
    }

    func retry() {
        phase = .connecting
        isMenuVisible = false
        connect()
    }

    /// 次に接続できるときに、AppModel から呼ばれる。
    func connect() {
        guard let requested, isOpen else { return }
        video.reset()
        actions.connect(requested.width, requested.height)
    }

    // MARK: - Windows からの通知

    func started(monitorID: String, width: Int, height: Int) {
        guard isOpen else { return }
        self.monitorID = monitorID
        phase = .showing
        hasWrongSize = requested.map { $0 != (width, height) } ?? false
        view?.setVideoSize(CGSize(width: width, height: height))
        setActivity(isOnScreen)
        updateCapture()
    }

    func failed(_ message: String) {
        guard isOpen else { return }
        phase = .failed(message)
        stopCapture()
    }

    /// 回線が切れた。画面は閉じず、つなぎ直すのを待つ。
    func disconnected() {
        guard isOpen else { return }
        if phase == .showing { phase = .connecting }
        monitorID = nil
        stopCapture()
    }

    func update(monitors: [WinMonitor]) {
        self.monitors = monitors
        updateCapture()
    }

    func show(cursor: MediaPacket) { view?.setCursor(cursor) }
    func move(cursor: CursorPosition) { view?.moveCursor(cursor) }

    /// 操作が Mac に戻った。Esc の長押しや ⌃⌥⌘M による場合だけ、メニューを出す。
    func controlReturned() {
        guard isCapturing, !capture.isShowingDisplay else { return } // すぐ後に操作を再開していれば、古い通知
        isCapturing = false
        isMenuVisible = true
    }

    // MARK: - 操作の切り替え

    private func updateCapture() {
        guard isOpen, isFullScreen, isOnScreen, !isMenuVisible, phase == .showing, let window, window.isKeyWindow, let view,
              let monitor = monitors.first(where: { $0.id == monitorID }), let screen = window.screen else { return stopCapture() }
        let layout = DisplayLayout(macScreens: [], monitors: monitors, origin: .zero, scale: view.videoRect.width / Double(monitor.width))
        // CoreGraphics の座標は、メイン画面の左上が原点
        let top = NSScreen.screens[0].frame.maxY
        let park = CGPoint(x: screen.frame.midX.rounded(), y: (top - screen.frame.midY).rounded())
        guard layout.scale > 0 else { return stopCapture() }
        isCapturing = true
        if !capture.enterDisplay(monitor, layout: layout, park: park) { isCapturing = false }
    }

    private func stopCapture() {
        guard isCapturing else { return }
        isCapturing = false
        capture.returnToMac()
    }

    private func spaceChanged() {
        guard isFullScreen, let window else { return }
        let visible = window.isOnActiveSpace
        guard visible != isOnScreen else { return }
        isOnScreen = visible
        setActivity(visible && phase == .showing)
        actions.setVisible(visible)
        if visible {
            NSApp.activate()
            window.makeKey()
        }
        updateCapture()
    }

    /// 表示中は、操作しなくても Mac の画面を消さない。
    private func setActivity(_ active: Bool) {
        if active, activity == nil {
            activity = ProcessInfo.processInfo.beginActivity(options: [.userInitiated, .idleDisplaySleepDisabled], reason: "Windowsのサブモニターを表示中")
        } else if !active, let current = activity {
            ProcessInfo.processInfo.endActivity(current)
            activity = nil
        }
    }

    // MARK: - NSWindowDelegate

    func windowDidEnterFullScreen(_ notification: Notification) {
        guard let window, let view else { return }
        isFullScreen = true
        isOnScreen = window.isOnActiveSpace
        let size = view.convertToBacking(view.bounds).size
        requested = (Int(size.width) & ~1, Int(size.height) & ~1) // 映像の圧縮には偶数が要る
        connect()
    }

    func windowDidFailToEnterFullScreen(_ window: NSWindow) { close() }
    func windowWillClose(_ notification: Notification) { close() }
    func windowDidBecomeKey(_ notification: Notification) { updateCapture() }
    func windowDidResignKey(_ notification: Notification) { updateCapture() }

    func windowDidExitFullScreen(_ notification: Notification) {
        isFullScreen = false
        close()
    }
}

/// 映像を復号して表示する。描画の都合で入力や通信を待たせないよう、受信したスレッドのまま渡す。
nonisolated final class VideoOutput: @unchecked Sendable {
    @MainActor let layer = AVSampleBufferDisplayLayer()
    private let renderer: AVSampleBufferVideoRenderer
    private let lock = NSLock()
    private var builder = VideoSampleBuilder()
    private var waitsForKey = true
    private var lastRequest = Date.distantPast

    @MainActor init() {
        renderer = layer.sampleBufferRenderer
        layer.videoGravity = .resizeAspect
        layer.backgroundColor = .black
    }

    func reset() {
        lock.withLock {
            builder = VideoSampleBuilder()
            waitsForKey = true
        }
    }

    /// 復号をやり直す必要があれば true。Windows にキーフレームを求める。
    func show(_ packet: MediaPacket) -> Bool {
        guard case .video(let isKey, _) = packet.kind else { return false }
        return lock.withLock {
            if renderer.status == .failed || renderer.requiresFlushToResumeDecoding {
                renderer.flush()
                waitsForKey = true
            }
            if isKey { waitsForKey = false }
            if !waitsForKey, let sample = builder.sample(from: packet) {
                renderer.enqueue(sample)
                return false
            }
            waitsForKey = true
            guard Date().timeIntervalSince(lastRequest) > 0.5 else { return false }
            lastRequest = Date()
            return true
        }
    }
}

/// 映像の上に、Windows のカーソルとメニューを重ねる。
private final class DisplayView: NSView {
    private let videoView = NSView()
    private let video: VideoOutput
    private let cursor = CALayer()
    private var videoSize = CGSize.zero
    private var cursorSize = CGSize.zero
    private var cursorPosition = CursorPosition(isVisible: false, x: 0, y: 0)

    init(video: VideoOutput, menu: some View) {
        self.video = video
        super.init(frame: .zero)
        let root = CALayer()
        root.backgroundColor = .black
        root.masksToBounds = true
        root.addSublayer(video.layer)
        root.addSublayer(cursor)
        cursor.isHidden = true
        videoView.layer = root
        videoView.wantsLayer = true
        let overlay = NSHostingView(rootView: menu)
        for view in [videoView, overlay] {
            view.frame = bounds
            view.autoresizingMask = [.width, .height]
            addSubview(view)
        }
    }

    @available(*, unavailable) required init?(coder: NSCoder) { fatalError() }

    var videoRect: CGRect {
        videoSize == .zero || bounds.isEmpty ? .zero : AVMakeRect(aspectRatio: videoSize, insideRect: bounds)
    }

    override func layout() {
        super.layout()
        withoutAnimation {
            video.layer.frame = bounds
            placeCursor()
        }
    }

    func setVideoSize(_ size: CGSize) {
        videoSize = size
        withoutAnimation(placeCursor)
    }

    func setCursor(_ packet: MediaPacket) {
        let info = CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedFirst.rawValue).union(.byteOrder32Little)
        guard let provider = CGDataProvider(data: packet.data as CFData),
              let image = CGImage(width: packet.width, height: packet.height, bitsPerComponent: 8, bitsPerPixel: 32, bytesPerRow: packet.width * 4,
                                  space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: info, provider: provider, decode: nil,
                                  shouldInterpolate: true, intent: .defaultIntent) else { return }
        cursorSize = CGSize(width: packet.width, height: packet.height)
        withoutAnimation {
            cursor.contents = image
            placeCursor()
        }
    }

    func moveCursor(_ position: CursorPosition) {
        cursorPosition = position
        withoutAnimation(placeCursor)
    }

    private func placeCursor() {
        let rect = videoRect
        cursor.isHidden = !cursorPosition.isVisible || rect.isEmpty
        guard !rect.isEmpty else { return }
        let scale = rect.width / videoSize.width
        // レイヤーは左下が原点
        cursor.frame = CGRect(x: rect.minX + Double(cursorPosition.x) * scale,
                              y: rect.maxY - (Double(cursorPosition.y) + cursorSize.height) * scale,
                              width: cursorSize.width * scale, height: cursorSize.height * scale)
    }

    private func withoutAnimation(_ body: () -> Void) {
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        body()
        CATransaction.commit()
    }
}

/// 接続中の案内と、Esc の長押しで開くメニュー。
struct DisplayMenu: View {
    @Bindable var model: AppModel
    private var display: DisplaySession { model.display }

    var body: some View {
        ZStack {
            switch display.phase {
            case .showing:
                if display.isMenuVisible { panel { menu } }
            case .connecting:
                panel {
                    ProgressView()
                    Text(model.isConnected ? "Windowsの画面を準備しています…" : "Windowsに接続し直しています…")
                    endButton
                }
            case .failed(let message):
                panel {
                    Label("表示できませんでした", systemImage: "exclamationmark.triangle").font(.headline)
                    Text(message).multilineTextAlignment(.center)
                    HStack {
                        endButton
                        Button("もう一度試す") { display.retry() }.keyboardShortcut(.defaultAction)
                    }
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    @ViewBuilder private var menu: some View {
        Text("サブモニター").font(.title2.bold())
        if display.hasWrongSize {
            Text("Macの画面に合う解像度がWindowsにないため、余白が付いています。WindowsのWindensで「解像度を追加する」を押してください。")
                .font(.callout).foregroundStyle(.secondary).multilineTextAlignment(.center)
        }
        Picker("画質", selection: $model.preferences.displayQuality) {
            ForEach(DisplayQuality.allCases) { Text($0.title) }
        }
        .pickerStyle(.segmented)
        HStack {
            endButton
            Button("再開する") { display.resume() }.keyboardShortcut(.cancelAction).buttonStyle(.borderedProminent)
        }
        Text("3本指の左右スワイプで、接続したままほかの画面に移れます。").font(.footnote).foregroundStyle(.secondary)
    }

    private var endButton: some View { Button("終了する") { display.close() } }

    private func panel(@ViewBuilder _ content: () -> some View) -> some View {
        VStack(spacing: 16, content: content)
            .padding(28)
            .frame(width: 420)
            .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 18))
            .controlSize(.large)
    }
}

enum DisplayQuality: String, Codable, CaseIterable, Identifiable {
    case low, standard, high
    var id: Self { self }
    var title: String {
        switch self {
        case .low: "軽い"
        case .standard: "標準"
        case .high: "高画質"
        }
    }
    var megabits: Int {
        switch self {
        case .low: 15
        case .standard: 40
        case .high: 100
        }
    }
}
