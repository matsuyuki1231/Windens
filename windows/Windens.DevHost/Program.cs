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
using var server = new WindensServer(new ServerIdentity("dev-host", "DevHost", cert), pairing, new ConsoleSink(), () => monitors, port, new EchoClipboard());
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
