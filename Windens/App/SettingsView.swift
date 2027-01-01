import SwiftUI

struct SettingsView: View {
    @Bindable var model: AppModel

    var body: some View {
        Form {
            statusSection
            if model.peer == nil || needsPairing { PairingSection(model: model) }
            if let layout = model.layout { arrangementSection(layout) }
            pointerSection
            keyboardSection
            clipboardSection
        }
        .formStyle(.grouped)
        .frame(minWidth: 520, minHeight: 480)
    }

    private var needsPairing: Bool {
        if case .needsPairing = model.status { true } else { false }
    }

    private var statusSection: some View {
        Section {
            HStack {
                Label(model.status.title, systemImage: statusIcon).font(.headline)
                Spacer()
                if model.peer != nil {
                    Button("登録を解除", role: .destructive) { model.forgetPeer() }
                }
            }
            if !model.hasPermission {
                LabeledContent {
                    Button("許可する") { model.requestPermission() }
                } label: {
                    Text("入力をWindowsに送るために必要です。「システム設定 > プライバシーとセキュリティ > アクセシビリティ」でWindensをオンにしてください。")
                }
            }
            if model.secureInput {
                Label("パスワード欄などが入力を保護しているため、今はキーボードをWindowsに送れません。", systemImage: "lock")
            }
        } footer: {
            Text("Windowsの操作中に⌃⌥⌘Mを押すと、いつでもMacに戻れます。")
        }
    }

    private var statusIcon: String {
        switch model.status {
        case .needsPermission: "hand.raised"
        case .unpaired, .needsPairing: "link.badge.plus"
        case .connecting: "magnifyingglass"
        case .connected: "checkmark.circle"
        }
    }

    private func arrangementSection(_ layout: DisplayLayout) -> some View {
        Section {
            ArrangementView(layout: layout) { model.moveMonitors(by: $0) }
                .frame(height: 260)
            LabeledContent("Macに対する位置") {
                ForEach(DisplayLayout.Side.allCases) { side in
                    Button(side.title) { model.place(side) }
                }
            }
            LabeledContent("Windowsの表示サイズ") {
                Slider(value: $model.monitorScale, in: 0.25...2) { Text("表示サイズ") }.labelsHidden()
            }
        } header: {
            Text("モニターの配置")
        } footer: {
            Text("青いWindowsのモニターをドラッグして、実際の位置に合わせてください。Windowsのモニター同士の並びは、Windowsの設定に従います。")
        }
    }

    private var pointerSection: some View {
        Section("カーソル") {
            LabeledContent("画面端で押し込む強さ") {
                Slider(value: $model.preferences.pushThreshold, in: 0...200) { Text("強さ") } minimumValueLabel: {
                    Text("弱")
                } maximumValueLabel: {
                    Text("強")
                }.labelsHidden()
            }
            LabeledContent("カーソルの速さ") {
                Slider(value: $model.preferences.pointerSpeed, in: 0.3...3) { Text("速さ") }.labelsHidden()
            }
            LabeledContent("スクロールの速さ") {
                Slider(value: $model.preferences.scrollSpeed, in: 0.2...3) { Text("速さ") }.labelsHidden()
            }
            Toggle("スクロールの向きを逆にする", isOn: $model.preferences.invertScroll)
        }
    }

    private var keyboardSection: some View {
        Section {
            modifierPicker("⌘ Command", $model.preferences.keyMap.command)
            modifierPicker("⌥ Option", $model.preferences.keyMap.option)
            modifierPicker("⌃ Control", $model.preferences.keyMap.control)
            Picker("英数 / かな", selection: $model.preferences.keyMap.kana) {
                ForEach(KanaKeyBehavior.allCases) { Text($0.title) }
            }
        } header: {
            Text("Windowsでのキー割り当て")
        } footer: {
            Text("Windowsの操作中に⌘⇧4または⌃⌘⇧4を押すと、Windowsのスクリーンショット(Win+Shift+S)になります。⌘⌫はDeleteになります。")
        }
    }

    private var clipboardSection: some View {
        Section {
            Toggle("クリップボードを共有する", isOn: $model.preferences.sharesClipboard)
            if model.preferences.sharesClipboard, model.clipboardDenied {
                Label("Macのコピー内容を読み取れません。「システム設定 > プライバシーとセキュリティ」で、Windensにほかのアプリからのペーストを許可してください。", systemImage: "hand.raised")
            }
            if let error = model.fileError {
                Label(error, systemImage: "exclamationmark.triangle")
            }
        } header: {
            Text("クリップボード")
        } footer: {
            Text("接続中にコピーしたテキストと画像を、もう一方でも貼り付けられます。FinderとWindowsのエクスプローラーの間では、ファイルやフォルダも貼り付けられます。")
        }
    }

    private func modifierPicker(_ title: String, _ selection: Binding<WinModifier>) -> some View {
        Picker(title, selection: selection) {
            ForEach(WinModifier.allCases) { Text($0.title) }
        }
    }
}

private struct PairingSection: View {
    let model: AppModel
    @State private var selectedID: String?
    @State private var manualHost = ""
    @State private var code = ""

    private var host: (address: String, port: UInt16)? {
        if let pc = model.discovered.first(where: { $0.id == selectedID }) { return (pc.host, pc.port) }
        let address = manualHost.trimmingCharacters(in: .whitespaces)
        return address.isEmpty ? nil : (address, Wire.defaultPort)
    }

    var body: some View {
        Section {
            Picker("接続先", selection: $selectedID) {
                Text("IPアドレスを入力").tag(String?.none)
                ForEach(model.discovered) { Text("\($0.name) (\($0.host))").tag(Optional($0.id)) }
            }
            if !model.discovered.contains(where: { $0.id == selectedID }) {
                TextField("IPアドレス", text: $manualHost, prompt: Text("192.168.1.10"))
            }
            TextField("ペアリングコード", text: $code, prompt: Text("ABCD-EFGH"))
                .onSubmit(pair)
            HStack {
                if let error = model.pairingError { Text(error).foregroundStyle(.red) }
                Spacer()
                if model.isPairing { ProgressView().controlSize(.small) }
                Button("ペアリング", action: pair).disabled(!canPair)
            }
        } header: {
            Text("Windows PCを登録")
        } footer: {
            Text("WindowsでWindensを起動し、表示されたコードを入力してください。同じネットワークにあれば自動で見つかります。")
        }
        .onChange(of: model.discovered, initial: true) { _, found in
            if selectedID == nil, manualHost.isEmpty { selectedID = found.first?.id }
        }
    }

    private var canPair: Bool { host != nil && Wire.normalizeCode(code).count == 8 && !model.isPairing }

    private func pair() {
        guard canPair, let host else { return }
        model.pair(host: host.address, port: host.port, code: code)
    }
}

/// Mac の画面(灰)と Windows のモニター(青)を縮小して表示し、ドラッグで動かす。
private struct ArrangementView: View {
    let layout: DisplayLayout
    let onMove: (CGVector) -> Void
    @State private var drag = CGSize.zero

    var body: some View {
        GeometryReader { proxy in
            let windows = layout.monitors.map { ($0, layout.macRect(of: $0)) }
            // 動かす余地が残るよう、周囲に余白をとって収める
            let all = (layout.macScreens + windows.map(\.1)).union
            let bounds = all.insetBy(dx: -all.width * 0.15, dy: -all.height * 0.15)
            let ratio = min(proxy.size.width / bounds.width, proxy.size.height / bounds.height)
            let center = CGPoint(x: proxy.size.width / 2, y: proxy.size.height / 2)

            ZStack {
                ForEach(Array(layout.macScreens.enumerated()), id: \.offset) { _, rect in
                    tile("Mac", rect, color: .gray, ratio, bounds, center)
                }
                ForEach(windows, id: \.0.id) { monitor, rect in
                    tile(monitor.name + (monitor.primary ? "\n(メイン)" : ""), rect, color: .blue, ratio, bounds, center)
                        .offset(drag)
                        .gesture(DragGesture(coordinateSpace: .global)
                            .onChanged { drag = $0.translation }
                            .onEnded {
                                drag = .zero
                                onMove(CGVector(dx: $0.translation.width / ratio, dy: $0.translation.height / ratio))
                            })
                }
            }
        }
        .clipped()
    }

    private func tile(_ title: String, _ rect: CGRect, color: Color, _ ratio: Double, _ bounds: CGRect, _ center: CGPoint) -> some View {
        RoundedRectangle(cornerRadius: 4)
            .fill(color.opacity(0.25))
            .strokeBorder(color, lineWidth: 1.5)
            .overlay { Text(title).font(.caption).multilineTextAlignment(.center).minimumScaleFactor(0.5) }
            .contentShape(Rectangle())
            .frame(width: rect.width * ratio, height: rect.height * ratio)
            .position(x: center.x + (rect.midX - bounds.midX) * ratio, y: center.y + (rect.midY - bounds.midY) * ratio)
    }
}
