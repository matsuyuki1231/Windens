# Windens

MacのカーソルをそのままWindowsの画面へ移動させ、Macのマウスとキーボードで両方を操作するアプリです。

## 使い方

1. Windows(64bit)に[.NET 10 デスクトップ ランタイム](https://dotnet.microsoft.com/ja-jp/download/dotnet/10.0)のx64版を入れ、`Windens.exe`を起動する。ファイアウォールの確認が出たら「プライベート ネットワーク」を許可する
2. Macで`Windens.app`を起動し、アクセシビリティとローカルネットワークを許可する
3. Windowsに表示されたペアリングコードをMacに入力する
4. Macの「モニターの配置」で、Windowsのモニターを実際の位置に合わせる

カーソルを画面の端で少し押し込むと隣へ移ります。⌃⌥⌘Mでいつでも Macに戻れます。

接続中は、片方でコピーしたテキストと画像をもう片方で貼り付けられます。設定でオフにできます。

Windowsの操作中に⌘⇧4または⌃⌘⇧4を押すと、Windowsの範囲指定スクリーンショット(Win+Shift+S)になります。

### 管理者画面の操作

UACの確認画面、管理者として動くアプリ、ロック画面もMacから操作したい場合は、Windowsの画面で「管理者画面の操作を有効にする」を押します。

- 確認画面には「Windows コマンド プロセッサ」と表示されます。Windowsの標準コマンドで、ファイルのコピーとサービスの登録をするためです
- アプリとサービスを`C:\Program Files\Windens`に置き、以後はそこから起動します。再起動しても、無効にするまで有効なままです
- サインイン後だけ働きます。再起動直後のサインインはWindows側で行ってください
- 無効にするとサービスを削除します。ファイルは残ります
- 新しい版にするときは、古い方をトレイから終了し、新しい`Windens.exe`を起動して「更新する」を押します
- 動かないときの記録は`C:\Program Files\Windens\service.log`にあります(入力の内容は記録しません)

有効にすると、ペアリング済みのMacから管理者の操作を許可できるようになります。また、サービスは`Program Files`の`Windens.exe`からの入力だけを受け付けますが、同じユーザーで既に動いている悪意あるプログラムが`Windens.exe`を乗っ取ることまでは防げません。有効にする操作の最中にファイルやアプリを乗っ取られた場合も同様です。信頼できないプログラムが動いている可能性のあるPCでは、有効にしないでください。

## ビルド

- Mac: `Windens.xcodeproj`をXcodeで開いて実行
- Windows: .NET 10 SDKを入れて`windows/publish.sh`を実行(Macでも可)。`windows/dist`に`Windens.exe`と配布用のzipができる

Xcodeの「Signing & Capabilities」で自分のTeamを選んでおくと、ビルドし直してもアクセシビリティの許可が維持されます。

## テスト

```sh
dotnet test windows/Windens.Tests
dotnet build windows/Windens.DevHost   # 結合テスト用のホスト(入力は再生しない)
swift test
```

結合テストは`.dotnet/dotnet`にSDKがあるときだけ実行されます。通信仕様は[docs/protocol.md](docs/protocol.md)にあります。

## 制限

- UACの確認画面、管理者として動くアプリ、ロック画面の操作には「管理者画面の操作」を有効にする必要があります。再起動直後のサインイン画面とCtrl+Alt+Delには対応していません
- Macでパスワード欄などが入力を保護している間は、キーボードをWindowsに送れません
- クリップボード共有はテキストと画像(32MBまで)だけで、ファイルや文字の書式は送りません。パスワード管理アプリが秘密の印を付けた内容も送りません
- 音量などのメディアキーと、トラックパッドの複数指ジェスチャは、常にMac側で働きます
- 両方のキーボード配列の種類(JIS/US)が違うと、記号の位置はWindows側の設定に従います

## ライセンス

[The Unlicense](LICENSE)です。Windows版の実行ファイルに含まれる.NETの部品には、それぞれのライセンスが適用されます([THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt))。

個人が作ったもので、MicrosoftやAppleとは関係ありません。
