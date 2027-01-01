# 通信仕様 (バージョン 1)

MacがクライアントとしてTCP 45820番に接続し、TLS 1.2以上で通信する。Windowsの証明書は自己署名。

## フレーム

`ペイロード長 (uint32) | 種類 (uint8) | ペイロード`。整数はすべてビッグエンディアン、ペイロードは最大64KiB。

| 種類 | 名前 | 向き | ペイロード |
|---|---|---|---|
| 0x01 | Json | 双方向 | UTF-8のJSON。`t`で種類を表す |
| 0x02 / 0x03 | Ping / Pong | Mac→Win / Win→Mac | なし |
| 0x10 | Enter | Mac→Win | x, y (int32) |
| 0x11 | Leave | Mac→Win | なし。押下中のキーとボタンをすべて離す |
| 0x12 | MouseMove | Mac→Win | x, y (int32)。Windowsの仮想デスクトップのピクセル座標 |
| 0x13 | MouseButton | Mac→Win | ボタン (0左 1右 2中 3戻る 4進む), 押下 (uint8) |
| 0x14 | Wheel | Mac→Win | dx, dy (int32)。120で1目盛り |
| 0x15 | Key | Mac→Win | コード (uint16), フラグ (bit0 押下, bit1 拡張キー, bit2 仮想キーコード) |
| 0x20 | ClipboardStart | 双方向 | 種類 (uint8: 1 テキスト, 2 PNG), 全体の長さ (uint32、最大32MiB) |
| 0x21 | ClipboardData | 双方向 | 内容の断片。32KiBごとに分け、間に他のフレームを挟める |
| 0x30 | FileOffer | 双方向 | 提供番号 (uint32)。送った側でファイルがコピーされた |
| 0x31 | FileList | 双方向 | 要求番号, 提供番号 (uint32) |
| 0x32 | FileRead | 双方向 | 要求番号, 提供番号, 一覧での位置 (uint32), 開始位置 (uint64), 長さ (uint32、最大1MiB) |
| 0x33 | FileData | 双方向 | 要求番号 (uint32), 状態 (uint8: 0 続きあり, 1 終わり, 2 失敗), 内容の断片 |

Macは1秒ごとにPingを送る。Macは4秒、Windowsは5秒受信がなければ切断とみなす。

## 認証

1. Win→Mac `hello`: `version`, `id`, `name`, `nonce`(32バイト)
2. Mac→Win `auth`: `version`, `id`, `name`, `nonce`(32バイト), `mode`(`pair` / `paired`), `proof`
3. Win→Mac `ok`: `proof`、ペアリング時は`key`(次回から使う32バイトの鍵)。失敗時は`error`
4. Win→Mac `monitors`: 接続直後と、モニター構成が変わるたびに送る

`proof = HMAC-SHA256(鍵, "windens-client-v1" または "windens-server-v1" | SHA256(サーバー証明書) | サーバーnonce | クライアントnonce)`

鍵は、ペアリング時は`PBKDF2-SHA256(コード, サーバーnonce | クライアントnonce, 200000回)`、以後は発行済みの鍵。
証明書のハッシュを含むため、途中で別の証明書に差し替える中間者がいると認証に失敗する。
コードは1回限り・5分間有効で、3回間違えると作り直される。

## クリップボード

Macが`{"t":"clipboard","enabled":true}`を送ると共有が始まる。それまでWindowsは送信も反映もしない。
以後は、どちらかでコピーされるたびに相手へ送る。テキストはUTF-8で、改行はLFに揃える。
送信中に新しいClipboardStartが届いたら、受信側は途中の内容を捨てる。

## ファイル

クリップボード共有が有効な間、片方でファイルがコピーされると、FileOfferで番号だけを送る。
受け取った側がFileListで一覧を、FileReadで中身を少しずつ要求する。提供番号と要求番号は、向きごとに別々に数える。
一覧は`{"files":[{"path","dir","size","modified"}]}`で、`path`は`/`区切りの相対パス、`modified`はUNIX時間の秒。フォルダは中身より先に並べる。
要求に応じるのは最新の提供番号と、30秒以内に要求のあった番号だけ。切断や共有の無効化ですべて取り消す。
受け取った側は、貼り付け先の外を指すパスを拒否する。

- Mac→Windows: 一覧も中身も、貼り付けられたときに要求する。Windowsで使えない文字と名前は置き換える
- Windows→Mac: 一覧はすぐに要求し、同じ名前と大きさの仮のファイルを一時フォルダに置く。中身は、Finderが読もうとしたとき(NSFilePresenter)に要求する。取り寄せられなければ仮のファイルを消し、コピーをエラーにする

## 自動検出

MacがUDP 45820番に`WINDENS-DISCOVER-1`をブロードキャストし、Windowsが`{"id","name","port"}`を返す。
