import AppKit
import SwiftUI

@main struct WindensApp: App {
    @NSApplicationDelegateAdaptor private var delegate: AppDelegate

    var body: some Scene {
        Window("Windens", id: "main") {
            SettingsView(model: delegate.model)
        }
        .defaultSize(width: 620, height: 820)

        MenuBarExtra {
            MenuContent(model: delegate.model)
        } label: {
            // マイクを送っている間は、いつでも分かるようにする
            Image(systemName: delegate.model.isMicrophoneLive ? "mic.fill" : delegate.model.isRemote ? "display.and.arrow.down" : "display.2")
        }
    }
}

private struct MenuContent: View {
    @Bindable var model: AppModel
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        Text(model.status.title)
        Divider()
        if model.supportsDisplay || model.display.isOpen {
            Button(model.display.isOpen ? "サブモニターに戻る" : "サブモニターとして使う") { model.startDisplay() }
            if model.display.isOpen { Button("サブモニターを終了") { model.display.close() } }
            Divider()
        }
        if model.supportsAudio {
            Toggle("Windowsの音をMacで鳴らす", isOn: $model.preferences.playsAudio)
        }
        if model.supportsMicrophone {
            Toggle("MacのマイクをWindowsで使う", isOn: $model.preferences.usesMicrophone)
        }
        if model.supportsAudio || model.supportsMicrophone { Divider() }
        Button("設定を開く") {
            openWindow(id: "main")
            NSApp.activate()
        }
        Button("Windensを終了") { NSApp.terminate(nil) }
    }
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    let model = AppModel()

    func applicationDidFinishLaunching(_ notification: Notification) { model.start() }
    func applicationWillTerminate(_ notification: Notification) { model.stop() }
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }
}
