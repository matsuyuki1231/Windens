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
            Image(systemName: delegate.model.isRemote ? "display.and.arrow.down" : "display.2")
        }
    }
}

private struct MenuContent: View {
    let model: AppModel
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        Text(model.status.title)
        Divider()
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
