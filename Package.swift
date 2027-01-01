// swift-tools-version: 6.0
// アプリ本体は Windens.xcodeproj でビルドする。これは中核ロジックを `swift test` で検証するためのもの。
import PackageDescription

let package = Package(
    name: "WindensCore",
    platforms: [.macOS(.v15)],
    targets: [
        .target(name: "WindensCore", path: "Windens/Core", swiftSettings: [.swiftLanguageMode(.v5)]),
        .testTarget(name: "WindensCoreTests", dependencies: ["WindensCore"], path: "CoreTests",
                    swiftSettings: [.swiftLanguageMode(.v5)]),
    ]
)
