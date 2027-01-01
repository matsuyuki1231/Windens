# Windens

MacのカーソルをそのままWindowsの画面へ移動させ、Macのマウスとキーボードで両方を操作するアプリです。

## 使い方

1. Windowsで`Windens.exe`を起動する。ファイアウォールの確認が出たら「プライベート ネットワーク」を許可する
2. Macで`Windens.app`を起動し、アクセシビリティとローカルネットワークを許可する
3. Windowsに表示されたペアリングコードをMacに入力する
4. Macの「モニターの配置」で、Windowsのモニターを実際の位置に合わせる

カーソルを画面の端で少し押し込むと隣へ移ります。⌃⌥⌘Mでいつでも Macに戻れます。

## ビルド

- Mac: `Windens.xcodeproj`をXcodeで開いて実行
- Windows: .NET 10 SDKを入れて`windows/publish.sh`を実行(Macでも可)。`windows/dist/Windens.exe`ができる

Xcodeの「Signing & Capabilities」で自分のTeamを選んでおくと、ビルドし直してもアクセシビリティの許可が維持されます。

## テスト

```sh
dotnet test windows/Windens.Tests
dotnet build windows/Windens.DevHost   # 結合テスト用のホスト(入力は再生しない)
swift test
```

結合テストは`.dotnet/dotnet`にSDKがあるときだけ実行されます。通信仕様は[docs/protocol.md](docs/protocol.md)にあります。

## 制限

- UACの確認画面とロック画面は操作できません。管理者として動くアプリを操作するには、Windens.exeも管理者として起動してください
- Macでパスワード欄などが入力を保護している間は、キーボードをWindowsに送れません
- 音量などのメディアキーと、トラックパッドの複数指ジェスチャは、常にMac側で働きます
- 両方のキーボード配列の種類(JIS/US)が違うと、記号の位置はWindows側の設定に従います
