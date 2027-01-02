import SwiftUI

struct SettingsView: View {
    @Bindable var model: AppModel

    var body: some View {
        Form {
            statusSection
            if model.peer == nil || needsPairing { PairingSection(model: model) }
            if let layout = model.layout { arrangementSection(layout) }
            displaySection
            audioSection
            microphoneSection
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

    private var displaySection: some View {
        Section {
            LabeledContent("Windowsのサブモニターにする") {
                Button(model.display.isOpen ? "表示に戻る" : "全画面で始める") { model.startDisplay() }
                    .disabled(!model.supportsDisplay && !model.display.isOpen)
            }
            Picker("画質", selection: $model.preferences.displayQuality) {
                ForEach(DisplayQuality.allCases) { Text($0.title) }
            }
        } header: {
            Text("サブモニター")
        } footer: {
            Text(model.isConnected && !model.supportsDisplay
                 ? "Windowsのアプリが古いため使えません。新しい版に更新してください。"
                 : "Macの画面を、Windowsの追加のモニターとして使います。Escの長押しでメニューが開きます。3本指で左右にスワイプすると、接続したままほかの画面に移れます。")
        }
    }

    private var audioSection: some View {
        Section {
            Toggle("Windowsの音をMacで鳴らす", isOn: $model.preferences.playsAudio)
            if model.preferences.playsAudio {
                Picker("鳴らす先", selection: $model.preferences.audioOutput) {
                    Text("Macの設定に従う").tag(String?.none)
                    ForEach(model.audio.outputs) { Text($0.name).tag(Optional($0.id)) }
                    if let id = model.preferences.audioOutput, !model.audio.outputs.contains(where: { $0.id == id }) {
                        Text("選んだ機器（未接続）").tag(Optional(id))
                    }
                }
                LabeledContent("音量") {
                    Slider(value: $model.preferences.audioVolume, in: 0...1) { Text("音量") }.labelsHidden()
                }
                if let error = model.audio.error { Label(error, systemImage: "exclamationmark.triangle") }
            }
        } header: {
            Text("音声")
        } footer: {
            Text(audioMessage)
        }
    }

    private var audioMessage: String {
        if model.isConnected && !model.supportsAudio { return "Windowsのアプリが古いため使えません。新しい版に更新してください。" }
        return switch model.audioState {
        case .playing(let device, true): "Windowsの出力先「\(device)」の音を鳴らしています。音が出ないときは、Windowsのサウンド設定でこの出力先を選んでください。"
        case .playing(let device, false): "「\(device)」と同じ音を鳴らしています。PCからも音が出ます。Macだけで鳴らすには、WindowsのWindensの「音声」の案内に従ってください。"
        case .unavailable: "Windowsに音声の出力先がありません。WindowsのWindensの「音声」の案内に従ってください。"
        case .connecting: "接続しています…"
        case .off: "Macのスピーカーや、Macにつないだイヤホンなどで、Windowsの音を聞けます。"
        }
    }

    private var microphoneSection: some View {
        Section {
            Toggle("MacのマイクをWindowsで使う", isOn: $model.preferences.usesMicrophone)
            if model.preferences.usesMicrophone {
                Picker("マイク", selection: $model.preferences.microphoneInput) {
                    Text("Macの設定に従う").tag(String?.none)
                    ForEach(model.microphone.inputs) { Text($0.name).tag(Optional($0.id)) }
                    if let id = model.preferences.microphoneInput, !model.microphone.inputs.contains(where: { $0.id == id }) {
                        Text("選んだ機器（未接続）").tag(Optional(id))
                    }
                }
                if model.microphoneDenied {
                    LabeledContent {
                        Button("設定を開く") { model.openMicrophoneSettings() }
                    } label: {
                        Text("「システム設定 > プライバシーとセキュリティ > マイク」でWindensをオンにしてください。")
                    }
                }
                if let error = model.microphone.error { Label(error, systemImage: "exclamationmark.triangle") }
            }
        } header: {
            Text("マイク")
        } footer: {
            Text(microphoneMessage)
        }
    }

    private var microphoneMessage: String {
        if model.isConnected && !model.supportsMicrophone { return "Windowsのアプリが古いため使えません。新しい版に更新してください。" }
        return switch model.microphoneState {
        case .live(let device): "Windowsに送っています。Windowsのアプリでは、マイクに「\(device)」を選んでください。Bluetoothイヤホンのマイクを使うと、聞こえる音の質が下がります。"
        case .unavailable: "Windowsにマイク用の仮想ケーブルがありません。WindowsのWindensの「マイク」の案内に従ってください。"
        case .connecting: "接続しています…"
        case .off: "Macや、Macにつないだ機器のマイクを、Discordなどで使えます。オンの間は、Windowsに音を送り続けます。"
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

    private var selected: DiscoveredPC? { model.discovered.first { $0.id == selectedID } }
    private var host: String { selected?.host ?? manualHost.trimmingCharacters(in: .whitespaces) }

    var body: some View {
        Section {
            Picker("接続先", selection: $selectedID) {
                Text("IPアドレスを入力").tag(String?.none)
                ForEach(model.discovered) { Text("\($0.name) (\($0.host)\($0.isWired ? "、有線" : ""))").tag(Optional($0.id)) }
            }
            if selected == nil {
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
            Text("WindowsでWindensを起動し、表示されたコードを入力してください。同じネットワークにあるか、LANアダプタとLANケーブルで直結していれば、自動で見つかります。")
        }
        .onChange(of: model.discovered, initial: true) { _, found in
            if selectedID == nil, manualHost.isEmpty { selectedID = found.first?.id }
        }
    }

    private var canPair: Bool { !host.isEmpty && Wire.normalizeCode(code).count == 8 && !model.isPairing }

    private func pair() {
        guard canPair else { return }
        model.pair(host: host, pc: selected, code: code)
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
