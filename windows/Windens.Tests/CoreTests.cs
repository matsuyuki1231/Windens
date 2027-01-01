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
}
