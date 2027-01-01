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
}
