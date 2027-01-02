using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Windens.Core;

public sealed record ServerIdentity(string Id, string Name, X509Certificate2 Certificate)
{
    public static byte[] CreatePfx()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Windens", key, HashAlgorithmName.SHA256);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20));
        return cert.Export(X509ContentType.Pfx);
    }
}

/// <summary>Mac からの接続を受け付け、認証できた 1 台の入力だけを再生する。</summary>
public sealed class WindensServer(ServerIdentity identity, PairingManager pairing, IInputSink sink,
    Func<IReadOnlyList<MonitorInfo>> monitors, int port = Wire.DefaultPort,
    IClipboardBridge? clipboard = null, IDisplaySource? display = null, IAudioSource? audio = null, IMicrophoneSink? microphone = null) : IDisposable
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(5);
    /// <summary>回線が途切れただけなら、ウィンドウの並びが崩れないよう、つなぎ直すまで仮想モニターを残す。</summary>
    private static readonly TimeSpan DisplayGrace = TimeSpan.FromSeconds(15);

    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _handshakes = new(8);
    private readonly SemaphoreSlim _activation = new(1);
    private readonly byte[] _certHash = SHA256.HashData(identity.Certificate.RawData);
    private volatile Session? _active;
    private readonly SemaphoreSlim _displayActivation = new(1);
    private readonly Lock _displayGate = new();
    private volatile Session? _activeDisplay;
    private int _displayGeneration;
    private readonly Slot _audioSlot = new(), _microphoneSlot = new();
    private TcpListener? _listener;
    private UdpClient? _discovery;

    /// <summary>接続中の Mac の名前。未接続なら null。</summary>
    public string? ConnectedClient => _active?.Name;
    /// <summary>仮想モニターを Mac で表示しているか。</summary>
    public bool IsDisplayActive => _activeDisplay is not null;
    /// <summary>音を Mac に送っているか。</summary>
    public bool IsAudioActive => _audioSlot.Current is not null;
    /// <summary>Mac のマイクを使っているか。</summary>
    public bool IsMicrophoneActive => _microphoneSlot.Current is not null;
    public int Port { get; private set; } = port;
    public event Action? StatusChanged;
    public event Action<string>? Log;

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Any, Port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        pairing.ClientRemoved += OnClientRemoved;
        if (clipboard is not null)
        {
            clipboard.Changed += OnClipboardChanged;
            clipboard.FilesCopied += OnFilesCopied;
        }
        _ = AcceptLoopAsync(_listener);
        try
        {
            _discovery = new UdpClient(new IPEndPoint(IPAddress.Any, Port));
            _ = DiscoveryLoopAsync(_discovery);
        }
        catch (SocketException e)
        {
            Log?.Invoke($"自動検出を開始できません: {e.Message}");
        }
    }

    public async Task SendMonitorsAsync()
    {
        if (_active is not { } session) return;
        try { await session.SendAsync(MonitorsMessage(), _stop.Token).ConfigureAwait(false); }
        catch (Exception e) when (IsConnectionError(e)) { }
    }

    public void Dispose()
    {
        pairing.ClientRemoved -= OnClientRemoved;
        if (clipboard is not null)
        {
            clipboard.Changed -= OnClipboardChanged;
            clipboard.FilesCopied -= OnFilesCopied;
        }
        _stop.Cancel();
        _listener?.Dispose();
        _discovery?.Dispose();
        // 終了時にキーが押されたまま残らないよう、後始末を待つ
        _active?.Finished.Task.Wait(TimeSpan.FromSeconds(1));
        _activeDisplay?.Finished.Task.Wait(TimeSpan.FromSeconds(3));
        _audioSlot.Current?.Finished.Task.Wait(TimeSpan.FromSeconds(1));
        _microphoneSlot.Current?.Finished.Task.Wait(TimeSpan.FromSeconds(1));
        ReleaseDisplay(Interlocked.Increment(ref _displayGeneration));
    }

    private void OnClientRemoved(string id)
    {
        if (_active is { } active && active.ClientId == id) active.Cancel();
        if (_activeDisplay is { } shown && shown.ClientId == id) shown.Cancel();
        foreach (var slot in (Slot[])[_audioSlot, _microphoneSlot])
            if (slot.Current is { } session && session.ClientId == id) session.Cancel();
    }

    private async void OnClipboardChanged(ClipboardContent content)
    {
        if (_active is not { ClipboardEnabled: true } session || !content.IsSendable) return;
        try { await session.SendClipboardAsync(content).ConfigureAwait(false); }
        catch (Exception e) when (IsConnectionError(e)) { }
    }

    private async void OnFilesCopied(IReadOnlyList<string> paths)
    {
        if (_active is not { ClipboardEnabled: true } session) return;
        try { await session.SendFileOfferAsync(paths).ConfigureAwait(false); }
        catch (Exception e) when (IsConnectionError(e)) { }
    }

    private async Task AnswerAsync(Session session, Frame request)
    {
        try { await session.Offers.HandleAsync(request, data => session.SendAsync(data, session.Token)).ConfigureAwait(false); }
        catch (InvalidDataException) { session.Cancel(); }
        catch (Exception e) when (IsConnectionError(e)) { }
        catch (Exception e) { Log?.Invoke($"予期しないエラー: {e}"); }
    }

    private async Task AcceptLoopAsync(TcpListener listener)
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                if (_handshakes.Wait(0)) _ = Task.Run(() => HandleAsync(client));
                else client.Dispose();
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException e) { Log?.Invoke(e.Message); }
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        var handshaking = true;
        using var _ = client;
        try
        {
            client.NoDelay = true;
            await using var tls = new SslStream(client.GetStream());
            Session session;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
            {
                timeout.CancelAfter(HandshakeTimeout);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = identity.Certificate,
                    EnabledSslProtocols = OperatingSystem.IsMacOS() ? SslProtocols.Tls12 : SslProtocols.Tls12 | SslProtocols.Tls13,
                }, timeout.Token).ConfigureAwait(false);
                if (await AuthenticateAsync(tls, timeout.Token).ConfigureAwait(false) is not { } authenticated) return;
                session = authenticated;
            }
            _handshakes.Release();
            handshaking = false;
            await (session.Channel switch
            {
                "display" => RunDisplayAsync(session, display!),
                "audio" => RunAudioAsync(session, audio!),
                "microphone" => RunMicrophoneAsync(session, microphone!),
                _ => RunSessionAsync(session),
            }).ConfigureAwait(false);
        }
        catch (Exception e) when (IsConnectionError(e))
        {
            Log?.Invoke($"接続終了: {e.Message}");
        }
        catch (Exception e)
        {
            Log?.Invoke($"予期しないエラー: {e}");
        }
        finally
        {
            if (handshaking) _handshakes.Release();
        }
    }

    private async Task<Session?> AuthenticateAsync(SslStream tls, CancellationToken ct)
    {
        string[] features = [.. display is null ? [] : (string[])["display"], .. audio is null ? [] : (string[])["audio"],
            .. microphone is null ? [] : (string[])["microphone"]];
        var serverNonce = RandomNumberGenerator.GetBytes(32);
        await tls.WriteAsync(Wire.Encode(new ControlMessage
        {
            T = "hello", Version = Wire.Version, Id = identity.Id, Name = identity.Name, Nonce = serverNonce,
            Features = features.Length == 0 ? null : features,
        }), ct).ConfigureAwait(false);

        var auth = Wire.ParseControl(await Wire.ReadFrameAsync(tls, ct).ConfigureAwait(false));
        if (auth is not { T: "auth", Id: { Length: > 0 and <= 64 } id, Nonce: { Length: 32 } clientNonce, Proof: { } proof })
            throw new InvalidDataException("malformed auth");
        var name = auth.Name is { Length: > 0 and <= 128 } given ? given : "Mac";

        async Task<Session?> Reject(string error)
        {
            await tls.WriteAsync(Wire.Encode(new ControlMessage { T = "error", Error = error }), ct).ConfigureAwait(false);
            Log?.Invoke($"認証を拒否しました ({error})");
            return null;
        }

        if (auth.Version != Wire.Version) return await Reject("version").ConfigureAwait(false);

        // 映像用と音声用の接続は、ペアリング済みの Mac だけが使える
        if (auth.Channel is { } channel && (!features.Contains(channel) || auth.Mode == "pair")) return await Reject("version").ConfigureAwait(false);

        byte[] key;
        byte[]? issued = null;
        if (auth.Mode == "pair")
        {
            if (pairing.CurrentCode is not { } code) return await Reject("pairing-closed").ConfigureAwait(false);
            key = Wire.PairingKey(code, serverNonce, clientNonce);
            if (!Verify(key))
            {
                pairing.ReportFailure();
                return await Reject("bad-code").ConfigureAwait(false);
            }
            issued = pairing.Complete(code, id, name);
            if (issued is null) return await Reject("pairing-closed").ConfigureAwait(false);
        }
        else
        {
            if (pairing.KeyFor(id) is not { } known) return await Reject("unknown-client").ConfigureAwait(false);
            key = known;
            if (!Verify(key)) return await Reject("unknown-client").ConfigureAwait(false);
        }

        await tls.WriteAsync(Wire.Encode(new ControlMessage
        {
            T = "ok", Proof = Wire.Proof(key, "server", _certHash, serverNonce, clientNonce), Key = issued,
        }), ct).ConfigureAwait(false);
        return new Session(tls, id, name, auth.Channel, _stop.Token);

        bool Verify(byte[] k) => CryptographicOperations.FixedTimeEquals(
            proof, Wire.Proof(k, "client", _certHash, serverNonce, clientNonce));
    }

    private async Task RunSessionAsync(Session session)
    {
        // 新しい接続を優先する。前の接続がキーを離し終えるのを待ってから交代する
        await _activation.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            if (_active is { } previous)
            {
                previous.Cancel();
                await previous.Finished.Task.ConfigureAwait(false);
            }
            _active = session;
        }
        finally { _activation.Release(); }

        var dispatcher = new InputDispatcher(sink);
        var incoming = new ClipboardReceiver();
        try
        {
            // 認証後、有効になるまでの間に登録解除された場合
            if (pairing.KeyFor(session.ClientId) is null) return;
            StatusChanged?.Invoke();
            await session.SendAsync(MonitorsMessage(), session.Token).ConfigureAwait(false);
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                idle.CancelAfter(IdleTimeout);
                var frame = await Wire.ReadFrameAsync(session.Stream, idle.Token).ConfigureAwait(false);
                switch (frame.Type)
                {
                    case FrameType.Ping:
                        await session.SendAsync(Wire.Encode(FrameType.Pong, []), session.Token).ConfigureAwait(false);
                        break;
                    case FrameType.Json:
                        if (Wire.ParseControl(frame) is { T: "clipboard", Enabled: { } enabled })
                        {
                            session.ClipboardEnabled = enabled;
                            if (!enabled)
                            {
                                clipboard?.ClearFiles();
                                session.Offers.Clear();
                            }
                        }
                        break;
                    case FrameType.ClipboardStart or FrameType.ClipboardData:
                        if (incoming.Handle(frame) is { } content && session.ClipboardEnabled) clipboard?.Set(content);
                        break;
                    case FrameType.FileOffer:
                        if (frame.Payload.Length != 4) throw new InvalidDataException("bad file offer");
                        if (session.ClipboardEnabled)
                            clipboard?.SetFiles(new RemoteFiles(session.Files, BinaryPrimitives.ReadUInt32BigEndian(frame.Payload)));
                        break;
                    case FrameType.FileData:
                        session.Files.Handle(frame);
                        break;
                    case FrameType.FileList or FrameType.FileRead:
                        _ = AnswerAsync(session, frame);
                        break;
                    default:
                        dispatcher.Handle(frame);
                        break;
                }
            }
        }
        finally
        {
            session.Files.Close();
            session.Offers.Dispose();
            try { dispatcher.Release(); }
            finally
            {
                clipboard?.ClearFiles();
                Interlocked.CompareExchange(ref _active, null, session);
                session.Finished.TrySetResult();
                StatusChanged?.Invoke();
            }
        }
    }

    /// <summary>入力の接続とは別の接続で、仮想モニターの映像を送る。</summary>
    private async Task RunDisplayAsync(Session session, IDisplaySource source)
    {
        await _displayActivation.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            if (_activeDisplay is { } previous)
            {
                previous.Cancel();
                await previous.Finished.Task.ConfigureAwait(false);
            }
            _activeDisplay = session;
        }
        finally { _displayActivation.Release(); }

        var generation = Interlocked.Increment(ref _displayGeneration);
        var pump = new DisplayPump(source, _displayGate, frame => session.SendAsync(frame, session.Token), session.Token);
        var pumping = Task.CompletedTask;
        var ended = false;
        try
        {
            if (pairing.KeyFor(session.ClientId) is null) return;
            StatusChanged?.Invoke();
            pumping = Task.Factory.StartNew(() => PumpDisplay(pump, session), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            while (!ended)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                idle.CancelAfter(IdleTimeout);
                var frame = await Wire.ReadFrameAsync(session.Stream, idle.Token).ConfigureAwait(false);
                switch (frame.Type)
                {
                    case FrameType.Ping:
                        await session.SendAsync(Wire.Encode(FrameType.Pong, []), session.Token).ConfigureAwait(false);
                        break;
                    case FrameType.MediaAck:
                        pump.Acknowledge();
                        break;
                    case FrameType.Json:
                        switch (Wire.ParseControl(frame))
                        {
                            case { T: "display", Width: { } width, Height: { } height, Megabits: { } megabits }:
                                var request = new DisplayRequest(width, height, megabits);
                                if (!request.IsValid) throw new InvalidDataException("bad display request");
                                pump.Request(request);
                                break;
                            case { T: "display-visible", Enabled: { } visible }: pump.SetPaused(!visible); break;
                            case { T: "keyframe" }: pump.RequestKey(); break;
                            case { T: "display-end" }: ended = true; break;
                        }
                        break;
                }
            }
        }
        finally
        {
            session.Cancel();
            await pumping.ConfigureAwait(false);
            Interlocked.CompareExchange(ref _activeDisplay, null, session);
            session.Finished.TrySetResult();
            StatusChanged?.Invoke();
            _ = ReleaseDisplayLaterAsync(generation, ended ? TimeSpan.Zero : DisplayGrace);
        }
    }

    private void PumpDisplay(DisplayPump pump, Session session)
    {
        try { pump.Run(); }
        catch (DisplayException e)
        {
            Log?.Invoke($"仮想モニターを表示できません: {e}");
            try { session.SendAsync(Wire.Encode(new ControlMessage { T = "display-error", Error = e.Code }), session.Token).Wait(TimeSpan.FromSeconds(2)); }
            catch (AggregateException) { } // 既に切断されている
        }
        catch (Exception e) when (IsConnectionError(e)) { session.Cancel(); }
        catch (Exception e)
        {
            Log?.Invoke($"予期しないエラー: {e}");
            session.Cancel();
        }
    }

    /// <summary>入力とも映像とも別の接続で、Windows の音を送る。</summary>
    private Task RunAudioAsync(Session session, IAudioSource source)
    {
        var pump = new AudioPump(source, frame => session.SendAsync(frame, session.Token), session.Token);
        return RunSoundAsync(session, _audioSlot, pump.Run, _ => { });
    }

    /// <summary>さらに別の接続で、Mac のマイクの音を受け取る。</summary>
    private Task RunMicrophoneAsync(Session session, IMicrophoneSink sink)
    {
        var pump = new MicrophonePump(sink, frame => session.SendAsync(frame, session.Token), session.Token);
        return RunSoundAsync(session, _microphoneSlot, pump.Run, pump.Receive);
    }

    private async Task RunSoundAsync(Session session, Slot slot, Action pump, Action<byte[]> receive)
    {
        await slot.EnterAsync(session, _stop.Token).ConfigureAwait(false);
        var pumping = Task.CompletedTask;
        try
        {
            if (pairing.KeyFor(session.ClientId) is null) return;
            StatusChanged?.Invoke();
            pumping = Task.Factory.StartNew(() => PumpSound(pump, session), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                idle.CancelAfter(IdleTimeout);
                var frame = await Wire.ReadFrameAsync(session.Stream, idle.Token).ConfigureAwait(false);
                if (frame.Type == FrameType.Ping) await session.SendAsync(Wire.Encode(FrameType.Pong, []), session.Token).ConfigureAwait(false);
                else if (frame.Type == FrameType.AudioData) receive(frame.Payload);
            }
        }
        finally
        {
            session.Cancel();
            await pumping.ConfigureAwait(false);
            slot.Leave(session);
            StatusChanged?.Invoke();
        }
    }

    private void PumpSound(Action pump, Session session)
    {
        try { pump(); }
        catch (Exception e) when (IsConnectionError(e)) { }
        catch (Exception e) { Log?.Invoke($"予期しないエラー: {e}"); }
        finally { session.Cancel(); }
    }

    private async Task ReleaseDisplayLaterAsync(int generation, TimeSpan delay)
    {
        try { await Task.Delay(delay, _stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; } // Dispose が外す
        ReleaseDisplay(generation);
    }

    /// <summary>Mac で表示していなければ、仮想モニターを設定どおりの状態に戻す。起動した直後や、設定を変えたときに使う。</summary>
    public void ReleaseIdleDisplay()
    {
        lock (_displayGate)
        {
            if (IsDisplayActive) return;
            try { display?.Release(); }
            catch (Exception e) { Log?.Invoke($"仮想モニターを外せません: {e}"); }
        }
    }

    private void ReleaseDisplay(int generation)
    {
        lock (_displayGate)
        {
            if (Volatile.Read(ref _displayGeneration) != generation) return; // もう次の接続が使っている
            try { display?.Release(); }
            catch (Exception e) { Log?.Invoke($"仮想モニターを外せません: {e}"); }
        }
    }

    private async Task DiscoveryLoopAsync(UdpClient udp)
    {
        var reply = JsonSerializer.SerializeToUtf8Bytes(new { id = identity.Id, name = identity.Name, port = Port }, Wire.Json);
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var request = await udp.ReceiveAsync(_stop.Token).ConfigureAwait(false);
                if (Encoding.ASCII.GetString(request.Buffer) == Wire.DiscoveryProbe)
                    await udp.SendAsync(reply, request.RemoteEndPoint, _stop.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException) { } // 返信先が既に閉じている場合など
        }
    }

    private byte[] MonitorsMessage() => Wire.Encode(new ControlMessage { T = "monitors", Monitors = monitors() });

    private static bool IsConnectionError(Exception e) =>
        e is IOException or SocketException or OperationCanceledException or ObjectDisposedException
            or AuthenticationException or JsonException or InvalidDataException;

    /// <summary>同時に 1 つだけの接続。新しい接続は、前の接続の後始末を待ってから入れ替わる。</summary>
    private sealed class Slot
    {
        private readonly SemaphoreSlim _entry = new(1);
        private volatile Session? _current;

        public Session? Current => _current;

        public async Task EnterAsync(Session session, CancellationToken stop)
        {
            await _entry.WaitAsync(stop).ConfigureAwait(false);
            try
            {
                if (_current is { } previous)
                {
                    previous.Cancel();
                    await previous.Finished.Task.ConfigureAwait(false);
                }
                _current = session;
            }
            finally { _entry.Release(); }
        }

        public void Leave(Session session)
        {
            Interlocked.CompareExchange(ref _current, null, session);
            session.Finished.TrySetResult();
        }
    }

    private sealed class Session
    {
        private readonly CancellationTokenSource _cts;
        private readonly SemaphoreSlim _write = new(1);
        private int _clipboardVersion;
        private volatile bool _clipboardEnabled;

        public Session(SslStream stream, string clientId, string name, string? channel, CancellationToken stop)
        {
            (Stream, ClientId, Name, Channel) = (stream, clientId, name, channel);
            _cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
            Files = new FileTransfer(frame => SendAsync(frame, Token));
        }

        public SslStream Stream { get; }
        public string ClientId { get; }
        public string Name { get; }
        /// <summary>映像用は display、Windows の音は audio、Mac のマイクは microphone、入力用は null。</summary>
        public string? Channel { get; }
        /// <summary>Mac でコピーされたファイルの取り寄せ。</summary>
        public FileTransfer Files { get; }
        /// <summary>Windows でコピーされ、Mac に渡すファイル。</summary>
        public FileOffers Offers { get; } = new();
        public CancellationToken Token => _cts.Token;
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Mac が共有を有効にするまでは、クリップボードをやり取りしない。</summary>
        public bool ClipboardEnabled { get => _clipboardEnabled; set => _clipboardEnabled = value; }

        public void Cancel() => _cts.Cancel();

        /// <summary>送信中に次の内容が来たら、古い方は途中でやめる。</summary>
        public async Task SendClipboardAsync(ClipboardContent content)
        {
            var version = Interlocked.Increment(ref _clipboardVersion);
            foreach (var frame in content.Frames())
            {
                await _write.WaitAsync(Token).ConfigureAwait(false);
                try
                {
                    // 書き込み権を得てから確かめ、新しい内容の途中に古い断片が混ざらないようにする
                    if (Volatile.Read(ref _clipboardVersion) != version) return;
                    await Stream.WriteAsync(frame, Token).ConfigureAwait(false);
                }
                finally { _write.Release(); }
            }
        }

        /// <summary>ファイルがコピーされたことだけを伝える。送信中だったクリップボードより新しいので、そちらはやめる。</summary>
        public Task SendFileOfferAsync(IReadOnlyList<string> paths)
        {
            Interlocked.Increment(ref _clipboardVersion);
            var payload = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(payload, Offers.Add(paths));
            return SendAsync(Wire.Encode(FrameType.FileOffer, payload), Token);
        }

        public async Task SendAsync(byte[] data, CancellationToken ct)
        {
            await _write.WaitAsync(ct).ConfigureAwait(false);
            try { await Stream.WriteAsync(data, ct).ConfigureAwait(false); }
            finally { _write.Release(); }
        }
    }
}
