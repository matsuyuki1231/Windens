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
| 0x40 | MediaStart | Win→Mac | 種類 (uint8: 0 映像, 1 カーソルの形), フラグ (bit0 キーフレーム, bit1 HEVC), 幅, 高さ (uint16), 全体の長さ (uint32、最大32MiB) |
| 0x41 | MediaData | Win→Mac | 内容の断片。映像はAnnex B形式のH.264かHEVC、カーソルの形は乗算済みBGRA |
| 0x42 | CursorMove | Win→Mac | 表示 (uint8), x, y (int32)。仮想モニター内での、カーソルの絵の左上 |
| 0x43 | MediaAck | Mac→Win | なし。映像を1フレーム受け取り終えた |
| 0x50 | AudioData | 両方向 | 音の断片。48kHz、ステレオ、16ビット整数(リトルエンディアン、左右交互)。最大20ミリ秒 |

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

## サブモニター

仮想モニターの映像は、入力を遅らせないよう別の接続で送る。Windowsが対応していれば`hello`の`features`に`display`が入る。
Macは同じポートにもう1本接続し、`auth`に`channel: "display"`を付けて、発行済みの鍵で認証する。この接続は入力用の接続を置き換えない。

- Mac→Win `display`: `width`, `height`(ピクセル), `megabits`。仮想モニターをつないで送信を始める。途中で送ると設定を変える
- Win→Mac `display`: `id`(`monitors`の`id`), `width`, `height`。実際の大きさ。同じ解像度がなければ、収まる中で最大のものになる
- Win→Mac `display-error`: `error`(`no-driver` / `attach-failed` / `capture-failed` / `encoder-failed`)
- Mac→Win `display-visible`: `enabled`。見えていない間は、仮想モニターを残して映像だけを止める
- Mac→Win `keyframe`: 復号をやり直すために、キーフレームを求める
- Mac→Win `display-end`: 仮想モニターをすぐに外す。これがないまま切断されたときは15秒待って外す

Windowsは、MediaAckが届いていない映像が3フレームあれば次を作らない。`monitors`では、仮想モニターに`virtual: true`が付く。

## 音声

Windowsが対応していれば`features`に`audio`が入る。Macは映像と同じように、`auth`に`channel: "audio"`を付けた接続をもう1本作る。認証が済むと、Windowsは切断されるまで音を送る。

- Win→Mac `audio`: `name`(出力先の名前), `enabled`(仮想の出力先で、音がMacだけから出るなら`true`)。取り込みを始めたときと、出力先が変わったときに送る
- Win→Mac `audio-error`: `error`(`unavailable`)。取り込める出力先がない。Windowsは開けるまで試し続ける

何も鳴っていない間はAudioDataを送らない。Macは30〜150ミリ秒分をためてから鳴らし、両者の時計のずれは再生の速さをわずかに変えて吸収する。

## マイク

Windowsが対応していれば`features`に`microphone`が入る。Macは`auth`に`channel: "microphone"`を付けた接続をもう1本作る。

- Win→Mac `audio`: `name`(アプリがマイクとして選ぶ機器の名前), `enabled: true`。受け取る準備ができた。Macはこれを待ってからマイクを使い始め、AudioDataを送る
- Win→Mac `audio-error`: `error`(`unavailable`)。仮想ケーブルがない。Macはマイクを止める。Windowsは開けるまで試し続ける

回線が詰まっている間の音は、Macが捨てる。Windowsは、Macと同じ方式で音をためてから仮想ケーブルに流す。

## 自動検出

MacがUDP 45820番に`WINDENS-DISCOVER-1`をブロードキャストし、Windowsが`{"id","name","port"}`を返す。

Macはインターフェースごとに送り、返事が届いたインターフェースを指定して接続する。同じ`id`が複数の経路で見つかれば有線を選ぶ。
LANケーブルで直結したときは、両方に自動で割り当てられるリンクローカルアドレス(169.254.0.0/16)で同じことをする。
有線以外で接続中は、有線のインターフェースだけを探し続ける。見つかれば同じ鍵で新しく接続し、認証が済んでから前の接続を閉じる。Windowsは常に新しい接続を優先する。
