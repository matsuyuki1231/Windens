// 受信した入力を標準出力に書くだけの開発用ホスト。入力は再生しないので、Mac 上でも通信を確認できる。
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Windens.Core;

var port = args.Length > 0 ? int.Parse(args[0]) : Wire.DefaultPort;
var cert = X509CertificateLoader.LoadPkcs12(ServerIdentity.CreatePfx(), null);
var pairing = new PairingManager(new MemoryStore());
MonitorInfo[] monitors =
[
    new("1", "DISPLAY1", 0, 0, 1920, 1080, 1, true),
    new("2", "DISPLAY2", 1920, 0, 2560, 1440, 1.25, false),
];
using var server = new WindensServer(new ServerIdentity("dev-host", "DevHost", cert), pairing, new ConsoleSink(), () => monitors, port, new EchoClipboard(), new FakeDisplay(), new FakeAudio(), new FakeMicrophone());
server.Log += m => Say($"log {m}");
server.Start();
Say($"port {server.Port}");
Say($"code {pairing.OpenPairing()}");
await Task.Delay(Timeout.Infinite);

static void Say(string line) { Console.WriteLine(line); Console.Out.Flush(); }

sealed class MemoryStore : IPairingStore
{
    public IReadOnlyList<PairedClient> Load() => [];
    public void Save(IReadOnlyList<PairedClient> clients) { }
}

/// 受け取った内容を、Windows 側でコピーされたものとしてそのまま送り返す。
sealed class EchoClipboard : IClipboardBridge
{
    public event Action<ClipboardContent>? Changed;
    public event Action<IReadOnlyList<string>>? FilesCopied;
    public void Set(ClipboardContent content)
    {
        Console.WriteLine($"clipboard {content.Kind} {content.Data.Length}");
        // 「copy:パス」が届いたら、そのファイルが Windows 側でコピーされたことにする
        if (content.Kind == ClipboardKind.Text && System.Text.Encoding.UTF8.GetString(content.Data) is var text && text.StartsWith("copy:"))
        {
            FilesCopied?.Invoke([text[5..]]);
            return;
        }
        Changed?.Invoke(content);
    }

    /// すぐに全部を貼り付けたことにして、届いた内容のハッシュを書く。
    public void SetFiles(RemoteFiles files) => _ = Task.Run(async () =>
    {
        try
        {
            var list = await files.ListAsync();
            for (var i = 0; i < list.Count; i++)
            {
                var (file, hash, buffer) = (list[i], IncrementalHash.CreateHash(HashAlgorithmName.SHA256), new byte[100_000]);
                var (reader, position) = (files.OpenRead(i, file.Size), 0L);
                while (await reader.ReadAsync(position, buffer) is var n and > 0)
                {
                    hash.AppendData(buffer, 0, n);
                    position += n;
                }
                Console.WriteLine($"file {file.Path} {(file.IsDirectory ? "dir" : Convert.ToHexStringLower(hash.GetHashAndReset()))}");
            }
            Console.WriteLine("files done");
        }
        catch (Exception e) { Console.WriteLine($"files failed {e.GetType().Name}"); }
    });

    public void ClearFiles() => Console.WriteLine("files cleared");
}

sealed class ConsoleSink : IInputSink
{
    public void Enter() => Console.WriteLine("enter");
    public void Leave() => Console.WriteLine("leave");
    public void MoveTo(int x, int y) => Console.WriteLine($"move {x} {y}");
    public void Button(int button, bool down) => Console.WriteLine($"button {button} {down}");
    public void Wheel(int dx, int dy) => Console.WriteLine($"wheel {dx} {dy}");
    public void Key(KeyCode key, bool down) => Console.WriteLine($"key {key.Code:x} ext={key.Extended} vk={key.IsVirtualKey} {down}");
}

/// 送ったフレームの番号を中身に書くだけの画面。
sealed class FakeDisplay : IDisplaySource
{
    public IDisplayStream Open(DisplayRequest request)
    {
        Console.WriteLine($"display open {request.Width}x{request.Height} {request.Megabits}Mbps");
        if (request.Width == 666) throw new DisplayException(DisplayException.NoDriver);
        return new Stream(request);
    }

    public void Release() => Console.WriteLine("display released");

    private sealed class Stream(DisplayRequest request) : IDisplayStream
    {
        private int _count;
        public string MonitorId => "9";
        public int Width => request.Width;
        public int Height => request.Height;

        public DisplayUpdate Read(bool forceKey)
        {
            Thread.Sleep(2);
            var isKey = forceKey || _count == 0;
            var data = new byte[100_000];
            BitConverter.TryWriteBytes(data, _count);
            var media = new List<MediaPacket> { new(MediaKind.Video, Width, Height, data, isKey, true) };
            if (_count == 0) media.Add(new(MediaKind.Cursor, 2, 1, [1, 2, 3, 4, 5, 6, 7, 8]));
            if (isKey) Console.WriteLine($"display key {_count}");
            _count++;
            return new DisplayUpdate(media, new CursorPosition(true, -3, _count));
        }

        public void Dispose() => Console.WriteLine($"display closed after {_count}");
    }
}

/// 番号を振った音を 10 ミリ秒ずつ流す。最初の 1 回は開けず、100 個目で出力先が変わる。
sealed class FakeAudio : IAudioSource
{
    private int _opened;

    public IAudioStream Open()
    {
        _opened++;
        Console.WriteLine($"audio open {_opened}");
        if (_opened == 1) throw new AudioException("まだ開けない");
        return new Stream(_opened == 2);
    }

    private sealed class Stream(bool isVirtual) : IAudioStream
    {
        private int _count;
        public string Name => isVirtual ? "Windens" : "スピーカー";
        public bool IsVirtual => isVirtual;

        public ReadOnlyMemory<byte> Read()
        {
            Thread.Sleep(10);
            if (isVirtual && _count == 100) throw new AudioException("出力先が変わった");
            // 大きな塊は分けて送られる
            var data = new byte[_count == 0 ? 10_000 : 1920];
            BitConverter.TryWriteBytes(data, _count++);
            return data;
        }

        public void Dispose() => Console.WriteLine($"audio closed after {_count}");
    }
}

/// 届いた音の大きさの最大値を、0.1 秒分ごとに書く。
sealed class FakeMicrophone : IMicrophoneSink
{
    public IMicrophoneStream Open()
    {
        Console.WriteLine("mic open");
        return new Stream();
    }

    private sealed class Stream : IMicrophoneStream
    {
        private readonly float[] _samples = new float[960];
        private float _peak;
        private int _count;
        public string Name => "Windens マイク";

        public void Write(AudioBuffer buffer)
        {
            Thread.Sleep(10);
            buffer.Read(_samples);
            _peak = Math.Max(_peak, _samples.Max());
            if (++_count % 10 != 0) return;
            Console.WriteLine($"mic peak {_peak:0.0}");
            _peak = 0;
        }

        public void Dispose() => Console.WriteLine("mic closed");
    }
}
