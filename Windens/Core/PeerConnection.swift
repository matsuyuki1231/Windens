import CryptoKit
import Foundation
import Network
import Security

/// Windows との 1 本の接続。TLS の上で相互認証し、入力を送る。コールバックは内部キューから呼ばれる。
nonisolated final class PeerConnection: @unchecked Sendable {
    enum Credential: Sendable {
        case code(String)
        case key(Data, serverID: String)
    }

    enum Failure: Error, Equatable, Sendable {
        case unreachable
        case timedOut
        case lost
        case badCode
        case pairingClosed
        case notPaired
        case incompatible
        case untrusted
    }

    enum Event: Sendable {
        /// 認証が済んだ。ペアリング時だけ、次回から使う鍵が付く。
        case ready(serverID: String, name: String, newKey: Data?)
        case monitors([WinMonitor])
        case clipboard(ClipboardContent)
        case fileRequest(FileRequest)
        /// Windows でファイルがコピーされた。
        case fileOffer(UInt32)
        /// 仮想モニターの映像を送り始める。以後の映像とカーソルはこのモニターのもの。
        case display(monitorID: String, width: Int, height: Int)
        case displayFailed(String)
        case media(MediaPacket)
        case cursorMoved(CursorPosition)
        /// Windows の音。形式は AudioFormat。
        case audio(Data)
        /// Windows で音声の機器を開けた。audio では取り込む出力先(isVirtual なら音は Mac だけから出る)、microphone ではアプリが選ぶマイク。
        case audioStarted(device: String, isVirtual: Bool)
        case audioFailed
        case closed(Failure)
    }

    /// 映像と音声は入力を遅らせないよう、それぞれ別の接続でやり取りする。
    enum Channel: String, Sendable { case main, display, audio, microphone }

    struct FileUnavailable: Error {}

    private struct PendingFile {
        var limit: Int
        var data = Data()
        var lastProgress = DispatchTime.now()
        var done: CheckedContinuation<Data, Error>
    }

    /// OneDrive からの取り寄せなどを待つ。
    private static let fileTimeout = 60.0

    private let queue = DispatchQueue(label: "windens.peer", qos: .userInteractive)
    private let channel: Channel
    private let credential: Credential
    private let clientID: String
    private let clientName: String
    private let onEvent: @Sendable (Event) -> Void
    private var connection: NWConnection!

    // 以下は queue 上でのみ触る
    private var decoder = FrameDecoder()
    private var certHash: Data?
    private var server: (id: String, name: String, nonce: Data)?
    private var clientNonce = Wire.randomNonce()
    private var key: Data?
    private var isReady = false
    private var isClosed = false
    private var lastReceived = DispatchTime.now()
    private var lastTransfer: DispatchTime?
    private var timer: DispatchSourceTimer?
    private var incoming = ClipboardReceiver()
    private var outgoing: (content: ClipboardContent, offset: Int)?
    private var fileReplies: [(id: UInt32, data: Data, offset: Int)] = []
    private var sentFileLast = false
    private var isSendingChunk = false
    private var pendingFiles: [UInt32: PendingFile] = [:]
    private var nextFileRequest: UInt32 = 1
    private var media = MediaReceiver()
    private var features: Set<String> = []
    private var unsentAudio = 0

    init(host: String, port: UInt16, channel: Channel = .main, credential: Credential, clientID: String, clientName: String,
         onEvent: @escaping @Sendable (Event) -> Void) {
        self.channel = channel
        self.credential = credential
        self.clientID = clientID
        self.clientName = clientName
        self.onEvent = onEvent

        let tls = NWProtocolTLS.Options()
        sec_protocol_options_set_min_tls_protocol_version(tls.securityProtocolOptions, .TLSv12)
        // 自己署名なので証明書自体は検証せず、ハッシュを後の相互認証に混ぜて相手を確かめる
        sec_protocol_options_set_verify_block(tls.securityProtocolOptions, { [weak self] _, trust, complete in
            let chain = SecTrustCopyCertificateChain(sec_trust_copy_ref(trust).takeRetainedValue()) as? [SecCertificate]
            guard let self, let leaf = chain?.first else { return complete(false) }
            self.certHash = Data(SHA256.hash(data: SecCertificateCopyData(leaf) as Data))
            complete(true)
        }, queue)
        let tcp = NWProtocolTCP.Options()
        tcp.noDelay = true
        tcp.connectionTimeout = 5
        let parameters = NWParameters(tls: tls, tcp: tcp)
        parameters.preferNoProxies = true
        parameters.serviceClass = .interactiveVideo
        connection = NWConnection(host: NWEndpoint.Host(host), port: NWEndpoint.Port(rawValue: port) ?? 1, using: parameters)
    }

    func start() {
        connection.stateUpdateHandler = { [weak self] state in
            switch state {
            case .ready: self?.receive()
            case .failed, .waiting: self?.close(.unreachable)
            default: break
            }
        }
        connection.start(queue: queue)
        queue.async { [self] in
            guard !isClosed else { return }
            lastReceived = .now()
            let timer = DispatchSource.makeTimerSource(queue: queue)
            timer.schedule(deadline: .now() + 1, repeating: 1)
            timer.setEventHandler { [weak self] in self?.tick() }
            timer.resume()
            self.timer = timer
        }
    }

    /// 有線(LAN アダプタ)を通っているか。
    var usesWiredInterface: Bool { connection.currentPath?.usesInterfaceType(.wiredEthernet) ?? false }

    /// クリップボードやファイルを最近やり取りしたか。貼り付け中は要求の合間があるので、少し余裕を見る。
    func isTransferring() async -> Bool {
        await withCheckedContinuation { done in
            queue.async { [self] in
                let recent = lastTransfer.map { Double(DispatchTime.now().uptimeNanoseconds - $0.uptimeNanoseconds) / 1e9 < 10 } ?? false
                done.resume(returning: recent || isSendingChunk || !pendingFiles.isEmpty)
            }
        }
    }

    func send(_ input: RemoteInput) {
        queue.async { [self] in
            if isReady { sendFrame(input.frame) }
        }
    }

    /// クリップボード共有の有無を Windows に伝える。伝えるまで Windows からは送られてこない。
    func setClipboardSharing(_ enabled: Bool) {
        queue.async { [self] in
            guard isReady, let frame = try? Wire.frame(ControlMessage(t: "clipboard", enabled: enabled)) else { return }
            if !enabled { outgoing = nil }
            sendFrame(frame)
        }
    }

    /// 送信中に次の内容が来たら、古い方は途中でやめる。
    func send(_ content: ClipboardContent) {
        queue.async { [self] in
            guard isReady else { return }
            outgoing = (content, 0)
            sendFrame(content.startFrame)
            sendNextChunk()
        }
    }

    /// ファイルがコピーされたことだけを伝える。名前や中身は、貼り付けられたときに要求される。
    func sendFileOffer(_ id: UInt32) {
        queue.async { [self] in
            guard isReady else { return }
            outgoing = nil // 送信中だったものより新しい
            sendFrame(Wire.frame(.fileOffer, Wire.int32(id)))
        }
    }

    /// 要求された内容を返す。応じられないときは nil。
    func reply(to request: FileRequest, _ data: Data?) {
        queue.async { [self] in
            guard isReady else { return }
            guard let data else { return sendFrame(Wire.frame(.fileData, Wire.int32(request.id) + [2])) }
            fileReplies.append((request.id, data, 0))
            sendNextChunk()
        }
    }

    /// Windows でコピーされたファイルの一覧を取り寄せる。
    func listFiles(offer: UInt32) async throws -> Data {
        try await requestFile(.fileList, offer, Data(), limit: ClipboardContent.maxSize)
    }

    func readFile(offer: UInt32, index: Int, offset: Int64, length: Int) async throws -> Data {
        try await requestFile(.fileRead, offer, Wire.int32(index) + Wire.int64(offset) + Wire.int32(length), limit: length)
    }

    /// Windows がその接続に対応しているか。認証が済むまでは false。
    func supports(_ channel: Channel) async -> Bool {
        await withCheckedContinuation { done in
            queue.async { [self] in done.resume(returning: isReady && features.contains(channel.rawValue)) }
        }
    }

    func requestDisplay(width: Int, height: Int, megabits: Int) {
        sendControl(ControlMessage(t: "display", width: width, height: height, megabits: megabits))
    }

    /// 見えていない間は、仮想モニターを残したまま映像だけを止めてもらう。
    func setDisplayVisible(_ visible: Bool) { sendControl(ControlMessage(t: "display-visible", enabled: visible)) }
    func requestKeyframe() { sendControl(ControlMessage(t: "keyframe")) }

    /// 仮想モニターを外してもらってから切断する。
    func endDisplay() {
        queue.async { [self] in
            guard !isClosed else { return }
            guard isReady, let frame = try? Wire.frame(ControlMessage(t: "display-end")) else { return shutDown() }
            connection.send(content: frame, completion: .contentProcessed { [weak self] _ in self?.cancel() })
        }
    }

    /// マイクの音を送る。形式は AudioFormat。回線が詰まっている間の分は、遅れて届かないように捨てる。
    func sendAudio(_ data: Data) {
        queue.async { [self] in
            guard isReady, !data.isEmpty, unsentAudio < 10 else { return }
            unsentAudio += 1
            connection.send(content: Wire.frame(.audioData, data), completion: .contentProcessed { [weak self] error in
                self?.unsentAudio -= 1
                if error != nil { self?.close(.lost) }
            })
        }
    }

    private func sendControl(_ message: ControlMessage) {
        queue.async { [self] in
            if isReady, let frame = try? Wire.frame(message) { sendFrame(frame) }
        }
    }

    private func requestFile(_ type: FrameType, _ offer: UInt32, _ body: Data, limit: Int) async throws -> Data {
        try await withCheckedThrowingContinuation { done in
            queue.async { [self] in
                guard isReady else { return done.resume(throwing: FileUnavailable()) }
                let id = nextFileRequest
                nextFileRequest &+= 1
                pendingFiles[id] = PendingFile(limit: limit, done: done)
                sendFrame(Wire.frame(type, Wire.int32(id) + Wire.int32(offer) + body))
            }
        }
    }

    private func receiveFile(_ payload: Data) throws {
        let bytes = [UInt8](payload)
        guard bytes.count >= 5 else { throw FileRequest.Malformed() }
        let id = bytes[..<4].reduce(0) { $0 << 8 | UInt32($1) }
        guard let pending = pendingFiles[id] else { return } // 待つのをやめた後に届いたもの
        guard bytes[4] <= 1 else {
            pendingFiles[id] = nil
            return pending.done.resume(throwing: FileUnavailable())
        }
        guard pending.data.count + bytes.count - 5 <= pending.limit else { throw FileRequest.Malformed() }
        pendingFiles[id]?.data.append(contentsOf: bytes[5...])
        pendingFiles[id]?.lastProgress = .now()
        if bytes[4] == 1, let finished = pendingFiles.removeValue(forKey: id) { finished.done.resume(returning: finished.data) }
    }

    private func failFiles(where isFailed: (PendingFile) -> Bool) {
        for (id, pending) in pendingFiles where isFailed(pending) {
            pendingFiles[id] = nil
            pending.done.resume(throwing: FileUnavailable())
        }
    }

    private func nextChunk() -> Data? {
        // 両方あるときは交互に送る
        if !sentFileLast, let frame = nextFileChunk() { sentFileLast = true; return frame }
        if let frame = nextClipboardChunk() { sentFileLast = false; return frame }
        return nextFileChunk()
    }

    private func nextClipboardChunk() -> Data? {
        guard let (content, offset) = outgoing else { return nil }
        guard let frame = content.chunkFrame(at: offset) else { outgoing = nil; return nil }
        outgoing?.offset = offset + ClipboardContent.chunkSize
        return frame
    }

    private func nextFileChunk() -> Data? {
        guard let (id, data, offset) = fileReplies.first else { return nil }
        let chunk = data.dropFirst(offset).prefix(ClipboardContent.chunkSize)
        let isLast = offset + chunk.count == data.count
        if isLast { fileReplies.removeFirst() } else { fileReplies[0].offset += chunk.count }
        return Wire.frame(.fileData, Wire.int32(id) + [isLast ? 1 : 0] + chunk)
    }

    /// 1 つ送り終えるたびに次を送る。一度に積むと、その後の入力が待たされる。
    private func sendNextChunk() {
        guard !isSendingChunk, !isClosed, let frame = nextChunk() else { return }
        isSendingChunk = true
        lastTransfer = .now()
        connection.send(content: frame, completion: .contentProcessed { [weak self] error in
            guard let self else { return }
            self.isSendingChunk = false
            if error != nil { self.close(.lost) } else { self.sendNextChunk() }
        })
    }

    /// 通知なしで切断する。
    func cancel() {
        queue.async { [self] in
            guard !isClosed else { return }
            shutDown()
        }
    }

    private func tick() {
        let silence = Double(DispatchTime.now().uptimeNanoseconds - lastReceived.uptimeNanoseconds) / 1e9
        if silence > (isReady ? 4 : 10) { return close(.timedOut) }
        if isReady { sendFrame(Wire.frame(.ping)) }
        let now = DispatchTime.now().uptimeNanoseconds
        failFiles { Double(now - $0.lastProgress.uptimeNanoseconds) / 1e9 > Self.fileTimeout }
    }

    private func sendFrame(_ data: Data) {
        connection.send(content: data, completion: .contentProcessed { [weak self] error in
            if error != nil { self?.close(.lost) }
        })
    }

    private func receive() {
        connection.receive(minimumIncompleteLength: 1, maximumLength: 64 * 1024) { [weak self] data, _, finished, error in
            guard let self, !self.isClosed else { return }
            if let data, !data.isEmpty {
                self.lastReceived = .now()
                self.decoder.append(data)
                do {
                    while !self.isClosed, let frame = try self.decoder.next() { try self.handle(frame) }
                } catch {
                    return self.close(.incompatible)
                }
            }
            if finished || error != nil { return self.close(.lost) }
            self.receive()
        }
    }

    private func handle(_ frame: (type: FrameType, payload: Data)) throws {
        switch frame.type {
        case .clipboardStart, .clipboardData, .fileList, .fileRead, .fileData: lastTransfer = .now()
        default: break
        }
        switch frame.type {
        case .clipboardStart where isReady: return try incoming.start(frame.payload)
        case .clipboardData where isReady:
            if let content = try incoming.append(frame.payload) { onEvent(.clipboard(content)) }
            return
        case .fileList where isReady: return onEvent(.fileRequest(try FileRequest(list: frame.payload)))
        case .fileRead where isReady: return onEvent(.fileRequest(try FileRequest(read: frame.payload)))
        case .fileOffer where isReady:
            guard frame.payload.count == 4 else { throw FileRequest.Malformed() }
            return onEvent(.fileOffer(frame.payload.reduce(0) { $0 << 8 | UInt32($1) }))
        case .fileData where isReady: return try receiveFile(frame.payload)
        case .mediaStart where isReady: return try media.start(frame.payload)
        case .mediaData where isReady:
            guard let packet = try media.append(frame.payload) else { return }
            // 受け取り終えたことを伝えると、次のフレームが作られる
            if case .video = packet.kind { sendFrame(Wire.frame(.mediaAck)) }
            return onEvent(.media(packet))
        case .cursorMove where isReady: return onEvent(.cursorMoved(try CursorPosition(frame.payload)))
        case .audioData where isReady && frame.payload.count % AudioFormat.frameSize == 0: return onEvent(.audio(frame.payload))
        case .json: break
        default: return
        }
        let message = try JSONDecoder().decode(ControlMessage.self, from: frame.payload)
        switch message.t {
        case "hello" where server == nil:
            guard message.version == Wire.version, let id = message.id, let nonce = message.nonce, nonce.count == 32,
                  let certHash else { return close(.incompatible) }
            server = (id, message.name ?? id, nonce)
            features = Set(message.features ?? [])
            if channel != .main, !features.contains(channel.rawValue) { return close(.incompatible) }
            let key: Data, mode: String
            switch credential {
            case .code(let code):
                key = Wire.pairingKey(code: code, serverNonce: nonce, clientNonce: clientNonce)
                mode = "pair"
            case .key(let saved, let serverID):
                guard serverID == id else { return close(.notPaired) }
                key = saved
                mode = "paired"
            }
            self.key = key
            sendFrame(try Wire.frame(ControlMessage(
                t: "auth", version: Wire.version, id: clientID, name: clientName, nonce: clientNonce, mode: mode,
                proof: Wire.proof(key: key, role: "client", certHash: certHash, serverNonce: nonce, clientNonce: clientNonce),
                channel: channel == .main ? nil : channel.rawValue)))
        case "ok" where !isReady:
            guard let server, let key, let certHash, let proof = message.proof,
                  Wire.verify(proof, key: key, role: "server", certHash: certHash, serverNonce: server.nonce, clientNonce: clientNonce)
            else { return close(.untrusted) }
            if case .code = credential, message.key?.count != 32 { return close(.incompatible) }
            isReady = true
            onEvent(.ready(serverID: server.id, name: server.name, newKey: message.key))
        case "error":
            let failure: Failure = switch message.error {
            case "bad-code": .badCode
            case "pairing-closed": .pairingClosed
            case "unknown-client": .notPaired
            default: .incompatible
            }
            close(failure)
        case "monitors" where isReady:
            let valid = (message.monitors ?? []).filter { $0.width > 0 && $0.height > 0 }
            onEvent(.monitors(valid))
        case "display" where isReady:
            guard let id = message.id, let width = message.width, let height = message.height, width > 0, height > 0 else { return }
            onEvent(.display(monitorID: id, width: width, height: height))
        case "display-error" where isReady:
            onEvent(.displayFailed(message.error ?? ""))
        case "audio" where isReady:
            onEvent(.audioStarted(device: message.name ?? "", isVirtual: message.enabled ?? false))
        case "audio-error" where isReady:
            onEvent(.audioFailed)
        default:
            break
        }
    }

    private func close(_ failure: Failure) {
        guard !isClosed else { return }
        shutDown()
        onEvent(.closed(failure))
    }

    private func shutDown() {
        isClosed = true
        isReady = false
        timer?.cancel()
        timer = nil
        failFiles { _ in true }
        connection.stateUpdateHandler = nil
        connection.cancel()
    }
}
