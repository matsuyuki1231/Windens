using Windens.Core;
using Xunit;

namespace Windens.Tests;

public class CoreTests
{
    private sealed class Store : IPairingStore
    {
        public IReadOnlyList<PairedClient> Saved = [];
        public IReadOnlyList<PairedClient> Load() => Saved;
        public void Save(IReadOnlyList<PairedClient> clients) => Saved = clients;
    }

    private sealed class Sink : IInputSink
    {
        public readonly List<string> Log = [];
        public void Enter() => Log.Add("enter");
        public void Leave() => Log.Add("leave");
        public void MoveTo(int x, int y) => Log.Add($"move {x},{y}");
        public void Button(int button, bool down) => Log.Add($"button {button} {down}");
        public void Wheel(int dx, int dy) => Log.Add($"wheel {dx},{dy}");
        public void Key(KeyCode key, bool down) => Log.Add($"key {key.Code} {down}");
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(0, 1920)]
    [InlineData(-1920, 4480)]
    [InlineData(-37, 7683)]
    public void NormalizedCoordinateRoundTripsToTheSamePixel(int origin, int size)
    {
        for (var x = origin; x < origin + size; x++)
        {
            long n = AbsoluteCoordinate.Normalize(x, origin, size);
            Assert.Equal(x, origin + (int)(n * size / 65536));
        }
    }

    [Fact]
    public void ReleaseLiftsEverythingStillHeld()
    {
        var sink = new Sink();
        var d = new InputDispatcher(sink);
        d.Handle(new Frame(FrameType.Enter, [0, 0, 0, 5, 255, 255, 255, 255]));
        d.Handle(new Frame(FrameType.Key, [0, 0x1D, 1]));
        d.Handle(new Frame(FrameType.Key, [0, 0x1E, 1]));
        d.Handle(new Frame(FrameType.Key, [0, 0x1E, 0]));
        d.Handle(new Frame(FrameType.MouseButton, [0, 1]));
        d.Release();
        d.Release();
        Assert.Equal(["enter", "move 5,-1", "key 29 True", "key 30 True", "key 30 False", "button 0 True",
            "key 29 False", "button 0 False", "leave"], sink.Log);
    }

    [Fact]
    public void InputOutsideEnterIsIgnored()
    {
        var sink = new Sink();
        new InputDispatcher(sink).Handle(new Frame(FrameType.Key, [0, 0x1E, 1]));
        Assert.Empty(sink.Log);
    }

    [Fact]
    public void RouterDeliversSameInputThroughService()
    {
        Sink local = new(), remote = new();
        var agent = new InputDispatcher(remote);
        var router = new ElevatedRouter(local);
        router.Attach(bytes => agent.Handle(Wire.ReadFrame(new MemoryStream(bytes))));
        router.Enter();
        router.MoveTo(-5, 7);
        router.MoveTo(1, 2);
        router.Key(new KeyCode(0x15B, true, false), true);
        router.Key(new KeyCode(0x15B, true, false), false);
        router.Button(2, true);
        router.Button(2, false);
        router.Wheel(-120, 240);
        router.Leave();
        Assert.Empty(local.Log);
        Assert.Equal(["enter", "move -5,7", "move 1,2", "key 347 True", "key 347 False", "button 2 True", "button 2 False",
            "wheel -120,240", "leave"], remote.Log);
    }

    [Fact]
    public void RouterNeverLeavesKeysHeldWhenSwitching()
    {
        Sink local = new(), remote = new();
        var agent = new InputDispatcher(remote);
        var router = new ElevatedRouter(local);
        var key = new KeyCode(0x1D, false, false);
        void Connect() => router.Attach(bytes => agent.Handle(Wire.ReadFrame(new MemoryStream(bytes))));

        router.Enter();
        router.MoveTo(0, 0);
        router.Key(key, true);
        Connect(); // 押している間にサービスへ繋がった
        router.MoveTo(1, 1);
        router.Key(key, false);
        Assert.Equal(["enter", "move 0,0", "key 29 True", "leave", "key 29 False"], local.Log);

        router.Key(key, true);
        router.Detach(); // 押している間に切れた
        agent.Release();
        router.MoveTo(2, 2);
        router.Key(key, false);
        router.Leave();
        Assert.Equal(["enter", "move 1,1", "key 29 True", "key 29 False", "leave"], remote.Log);
        Assert.Equal(["enter", "move 2,2", "key 29 False", "leave"], local.Log[5..]);
    }

    [Fact]
    public void ClipboardSurvivesSplittingAndRestart()
    {
        static async Task<List<Frame>> Parse(ClipboardContent c)
        {
            var frames = new List<Frame>();
            foreach (var bytes in c.Frames()) frames.Add(await Wire.ReadFrameAsync(new MemoryStream(bytes), default));
            return frames;
        }
        var data = Enumerable.Range(0, 100_000).Select(i => (byte)i).ToArray();
        var frames = Parse(new ClipboardContent(ClipboardKind.Png, data)).Result;
        Assert.Equal(5, frames.Count);
        var receiver = new ClipboardReceiver();
        Assert.Null(receiver.Handle(frames[0]));
        Assert.Null(receiver.Handle(frames[1])); // 途中で打ち切り、最初から送り直す
        var results = frames.Select(receiver.Handle).ToList();
        Assert.All(results[..^1], Assert.Null);
        Assert.Equal(data, results[^1]!.Data);
        Assert.Throws<InvalidDataException>(() => receiver.Handle(new Frame(FrameType.ClipboardStart, [1, 127, 0, 0, 0])));
    }

    [Fact]
    public void PairingCodeIsSingleUseAndExpires()
    {
        var clock = new Clock();
        var store = new Store();
        var p = new PairingManager(store, clock);
        Assert.Null(p.CurrentCode);
        var code = p.OpenPairing();
        Assert.NotNull(p.Complete(code, "a", "Mac"));
        Assert.Null(p.Complete(code, "b", "Other"));
        Assert.Single(store.Saved);
        p.OpenPairing();
        clock.Now += PairingManager.CodeLifetime;
        Assert.Null(p.CurrentCode);
    }

    [Fact]
    public void RepeatedFailuresReplaceTheCode()
    {
        var p = new PairingManager(new Store());
        var code = p.OpenPairing();
        p.ReportFailure();
        p.ReportFailure();
        Assert.Equal(code, p.CurrentCode);
        p.ReportFailure();
        Assert.NotEqual(code, p.CurrentCode);
    }

    [Fact]
    public void InstallScriptRunsOnlySystemProgramsByFullPath()
    {
        var script = new InstallScript(@"C:\Windows\system32", @"C:\Program Files\Windens", "WindensInput");
        var install = script.Install((@"C:\Temp\a & b\s.exe", "Windens.Service.exe"), (@"C:\Temp\a & b\w.exe", "Windens.exe"));
        Assert.StartsWith("/d /e:on /v:off /s /c \"", install);
        Assert.Contains(@"binPath= ""\""C:\Program Files\Windens\Windens.Service.exe\"""" start= auto", install);
        foreach (var arguments in new[] { install, script.Uninstall() })
        {
            // 実行するのは System32 のプログラムか cmd の組み込みコマンドだけで、コピー元は実行しない
            var programs = System.Text.RegularExpressions.Regex.Matches(arguments, @"(?:[&|] |/c "")\(*""([^""]+)""").Select(m => m.Groups[1].Value).ToList();
            Assert.NotEmpty(programs);
            Assert.All(programs, p => Assert.StartsWith(@"C:\Windows\system32\", p));
            Assert.Equal(0, arguments.Count(c => c == '"') % 2);
            Assert.True(arguments.Length < 8000); // cmd の上限は 8191 文字
        }
        Assert.Throws<ArgumentException>(() => script.Install((@"C:\%TEMP%\s.exe", "s.exe")));
    }

    [Theory]
    [InlineData("a/b.txt", @"a\b.txt")]
    [InlineData("a:b\\c?.txt", "a_b_c_.txt")]
    [InlineData("..\\..\\x", ".._.._x")]
    [InlineData("con.txt/end. ", @"_con.txt\end__")]
    [InlineData("か\u3099", "が")]
    public void FileNamesBecomeValidOnWindows(string path, string expected) => Assert.Equal(expected, RemoteFileName.ToWindows(path));

    [Theory]
    [InlineData("../x")]
    [InlineData("a/../../x")]
    [InlineData("/x")]
    [InlineData("a//x")]
    [InlineData("")]
    public void FileNamesCannotEscapeTheDestination(string path) =>
        Assert.Throws<InvalidDataException>(() => RemoteFileName.ToWindows(path));

    [Fact]
    public void BuildsFileGroupDescriptor()
    {
        var time = new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var data = FileGroupDescriptor.Build([new("d", true, 0, time), new(@"d\x", false, 0x1_0000_0002, time)]);
        Assert.Equal(4 + 2 * 592, data.Length);
        Assert.Equal(2, BitConverter.ToInt32(data));
        Assert.Equal(0x10u, BitConverter.ToUInt32(data, 4 + 36));
        var second = 4 + 592;
        Assert.Equal(0x80004064u, BitConverter.ToUInt32(data, second));
        Assert.Equal(time.UtcDateTime, DateTime.FromFileTimeUtc(BitConverter.ToInt64(data, second + 56)));
        Assert.Equal((1u, 2u), (BitConverter.ToUInt32(data, second + 64), BitConverter.ToUInt32(data, second + 68)));
        Assert.Equal("d\\x\0", System.Text.Encoding.Unicode.GetString(data, second + 72, 8));
    }

    [Fact]
    public async Task FileReaderHandlesSeeksAndRejectsShortData()
    {
        var content = new byte[RemoteFileReader.BlockSize * 3 + 10];
        new Random(1).NextBytes(content);
        var reader = new RemoteFileReader(content.Length, (o, n) => Task.FromResult(content.AsSpan((int)o, n).ToArray()));
        foreach (var position in new[] { 0, RemoteFileReader.BlockSize * 3 - 5, 7, content.Length })
        {
            var buffer = new byte[RemoteFileReader.BlockSize + 100];
            var n = await reader.ReadAsync(position, buffer);
            Assert.Equal(Math.Min(buffer.Length, content.Length - position), n);
            Assert.Equal(content.AsSpan(position, n).ToArray(), buffer[..n]);
        }
        var shrunk = new RemoteFileReader(10, (_, _) => Task.FromResult(new byte[3]));
        await Assert.ThrowsAsync<IOException>(() => shrunk.ReadAsync(0, new byte[10]));
    }

    [Fact]
    public async Task FileTransferFailsPendingRequestsOnClose()
    {
        var transfer = new FileTransfer(_ => Task.CompletedTask);
        var waiting = transfer.ListAsync(1);
        transfer.Close();
        await Assert.ThrowsAsync<IOException>(() => waiting);
        await Assert.ThrowsAsync<IOException>(() => transfer.ListAsync(1));
    }

    [Fact]
    public async Task FileOffersServeOnlyWhatWasCopied()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var folder = Path.Combine(root, "f");
            var file = Path.Combine(folder, "sub", "a.txt");
            var secret = Path.Combine(root, "secret");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(secret, "secret");
            File.WriteAllText(file, "hello");
            File.CreateSymbolicLink(Path.Combine(folder, "link"), secret);
            using var offers = new FileOffers();

            async Task<byte[]?> Ask(FrameType type, params uint[] values)
            {
                var payload = values.SelectMany(v => BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder((int)v))).ToArray();
                using var data = new MemoryStream();
                var status = 0;
                await offers.HandleAsync(new Frame(type, payload), f => { status = f[9]; data.Write(f, 10, f.Length - 10); return Task.CompletedTask; });
                return status == 1 ? data.ToArray() : null;
            }

            var first = offers.Add([folder]);
            Assert.Null(await Ask(FrameType.FileRead, 1, first, 2, 0, 0, 5)); // 一覧を取る前
            var list = System.Text.Encoding.UTF8.GetString((await Ask(FrameType.FileList, 1, first))!);
            Assert.Contains("f/sub/a.txt", list);
            Assert.DoesNotContain("link", list);
            Assert.Equal("ello"u8.ToArray(), await Ask(FrameType.FileRead, 1, first, 2, 0, 1, 100));
            Assert.Null(await Ask(FrameType.FileRead, 1, first, 1, 0, 0, 5)); // フォルダ
            Assert.Null(await Ask(FrameType.FileRead, 1, first, 9, 0, 0, 5));
            File.Delete(file);
            File.CreateSymbolicLink(file, secret);
            Assert.Null(await Ask(FrameType.FileRead, 1, first, 2, 0, 0, 5)); // リンクへの差し替え

            var second = offers.Add([secret]);
            Assert.NotNull(await Ask(FrameType.FileList, 1, first)); // 貼り付けの途中
            var third = offers.Add([folder]);
            Assert.Null(await Ask(FrameType.FileList, 1, second)); // 使われないまま置き換えられた
            offers.Clear();
            Assert.Null(await Ask(FrameType.FileList, 1, third));
            await Assert.ThrowsAsync<InvalidDataException>(() => Ask(FrameType.FileRead, 1, third, 0, 0, 0, uint.MaxValue));
        }
        finally { Directory.Delete(root, true); }
    }
}
