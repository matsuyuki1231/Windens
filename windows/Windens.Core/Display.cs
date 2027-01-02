using System.Buffers.Binary;

namespace Windens.Core;

/// <summary>Mac が求める画面。大きさはピクセル。</summary>
public sealed record DisplayRequest(int Width, int Height, int Megabits)
{
    public bool IsValid => Width is >= 640 and <= 8192 && Height is >= 480 and <= 8192 && Megabits is >= 1 and <= 500;
}

/// <summary>続けられない失敗。Code を Mac に送り、Mac が説明を表示する。</summary>
public sealed class DisplayException(string code, Exception? inner = null) : Exception(code, inner)
{
    public const string NoDriver = "no-driver", AttachFailed = "attach-failed", CaptureFailed = "capture-failed", EncoderFailed = "encoder-failed";
    public string Code { get; } = code;
}

/// <summary>解像度の変更や UAC の画面への切り替わりで、取り込みをやり直す必要がある。</summary>
public sealed class DisplayLostException(Exception? inner = null) : Exception("display lost", inner);

public enum MediaKind : byte { Video = 0, Cursor = 1 }

/// <summary>映像 1 フレーム(Annex B)か、カーソルの形(乗算済み BGRA)。</summary>
public sealed record MediaPacket(MediaKind Kind, int Width, int Height, byte[] Data, bool IsKey = false, bool IsHevc = false)
{
    public const int ChunkSize = 32 * 1024;

    public IEnumerable<byte[]> Frames()
    {
        var start = new byte[10];
        start[0] = (byte)Kind;
        start[1] = (byte)((IsKey ? 1 : 0) | (IsHevc ? 2 : 0));
        BinaryPrimitives.WriteUInt16BigEndian(start.AsSpan(2), (ushort)Width);
        BinaryPrimitives.WriteUInt16BigEndian(start.AsSpan(4), (ushort)Height);
        BinaryPrimitives.WriteUInt32BigEndian(start.AsSpan(6), (uint)Data.Length);
        yield return Wire.Encode(FrameType.MediaStart, start);
        for (var offset = 0; offset < Data.Length; offset += ChunkSize)
            yield return Wire.Encode(FrameType.MediaData, Data.AsSpan(offset, Math.Min(ChunkSize, Data.Length - offset)));
    }
}

/// <summary>仮想モニターの中での、カーソルの絵の左上の位置。</summary>
public readonly record struct CursorPosition(bool Visible, int X, int Y)
{
    public byte[] Frame()
    {
        var payload = new byte[9];
        payload[0] = (byte)(Visible ? 1 : 0);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(1), X);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(5), Y);
        return Wire.Encode(FrameType.CursorMove, payload);
    }
}

public sealed record DisplayUpdate(IReadOnlyList<MediaPacket> Media, CursorPosition? Cursor);

/// <summary>仮想モニターの着脱と取り込み。呼び出しは 1 つずつ行われる。</summary>
public interface IDisplaySource
{
    /// <summary>仮想モニターを request に近い解像度でつなぎ、取り込みを始める。既につながっていればそのまま使う。</summary>
    IDisplayStream Open(DisplayRequest request);

    /// <summary>Mac で使い終わった。</summary>
    void Release();
}

public interface IDisplayStream : IDisposable
{
    string MonitorId { get; }
    int Width { get; }
    int Height { get; }

    /// <summary>変化を少しだけ待って返す。最初のフレームと、forceKey のときは必ずキーフレームを作る。</summary>
    DisplayUpdate Read(bool forceKey);
}

/// <summary>1 台の Mac への映像の送信。取り込みと圧縮は専用のスレッドで行う。</summary>
internal sealed class DisplayPump(IDisplaySource source, Lock gate, Func<byte[], Task> send, CancellationToken stop)
{
    /// <summary>Mac が受け取り終えていないフレームがこれだけあれば、次を作らない。回線が遅いときに遅延がたまるのを防ぐ。</summary>
    internal const int MaxInFlight = 3;
    private static readonly TimeSpan RetryTimeout = TimeSpan.FromSeconds(15);

    private readonly AutoResetEvent _wake = new(false);
    private volatile DisplayRequest? _request;
    private volatile bool _paused;
    private int _keyRequested, _inFlight;

    public void Request(DisplayRequest request) { _request = request; _wake.Set(); }
    public void SetPaused(bool paused) { _paused = paused; _wake.Set(); }
    public void RequestKey() { Interlocked.Exchange(ref _keyRequested, 1); _wake.Set(); }

    public void Acknowledge()
    {
        if (Interlocked.Decrement(ref _inFlight) < 0) Interlocked.Exchange(ref _inFlight, 0);
        _wake.Set();
    }

    /// <summary>取り消されるまで続ける。続けられなければ DisplayException を投げる。</summary>
    public void Run()
    {
        using var registration = stop.Register(() => _wake.Set());
        IDisplayStream? stream = null;
        DisplayRequest? opened = null;
        DateTime? lostSince = null;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (_request is not { } request || _paused)
                {
                    Close(ref stream); // モニターはつないだまま、取り込みだけを止める
                    _wake.WaitOne(500);
                    continue;
                }
                try
                {
                    if (stream is null || request != opened)
                    {
                        Close(ref stream);
                        lock (gate)
                        {
                            stop.ThrowIfCancellationRequested();
                            stream = source.Open(request);
                        }
                        opened = request;
                        Interlocked.Exchange(ref _keyRequested, 0);
                        Send(Wire.Encode(new ControlMessage { T = "display", Id = stream.MonitorId, Width = stream.Width, Height = stream.Height }));
                    }
                    if (Volatile.Read(ref _inFlight) >= MaxInFlight)
                    {
                        _wake.WaitOne(100);
                        continue;
                    }
                    var update = stream.Read(Interlocked.Exchange(ref _keyRequested, 0) == 1);
                    lostSince = null;
                    foreach (var packet in update.Media)
                    {
                        if (packet.Kind == MediaKind.Video) Interlocked.Increment(ref _inFlight);
                        foreach (var frame in packet.Frames()) Send(frame);
                    }
                    if (update.Cursor is { } cursor) Send(cursor.Frame());
                }
                catch (Exception e) when (e is DisplayLostException || (e is DisplayException && opened is not null))
                {
                    // 解像度の変更やドライバの読み込み直しは、しばらくすれば終わる。
                    // 一度表示できていれば、UAC の画面やロック中は戻るまで待つ
                    Close(ref stream);
                    lostSince ??= DateTime.UtcNow;
                    if ((opened is null || e is DisplayException) && DateTime.UtcNow - lostSince > RetryTimeout)
                        throw e as DisplayException ?? new DisplayException(DisplayException.CaptureFailed, e);
                    stop.WaitHandle.WaitOne(200);
                }
            }
        }
        finally { Close(ref stream); }
    }

    private void Send(byte[] frame) => send(frame).GetAwaiter().GetResult();

    private static void Close(ref IDisplayStream? stream)
    {
        stream?.Dispose();
        stream = null;
    }
}

public readonly record struct DisplayMode(int Width, int Height, int Hertz);

public static class DisplayModes
{
    /// <summary>同じ大きさがあればそれを、なければ収まる中で最大のものを選ぶ。周波数は 60Hz に近いものにする。</summary>
    public static DisplayMode? Choose(IEnumerable<DisplayMode> modes, int width, int height)
    {
        var all = modes.Distinct().ToList();
        if (all.Count == 0) return null;
        var size = all.Where(m => m.Width <= width && m.Height <= height).DefaultIfEmpty(all.MinBy(m => (long)m.Width * m.Height))
            .MaxBy(m => (long)m.Width * m.Height);
        return all.Where(m => (m.Width, m.Height) == (size.Width, size.Height)).MinBy(m => Math.Abs(m.Hertz - 60));
    }
}

/// <summary>Annex B 形式の映像を調べる。</summary>
public static class AnnexB
{
    /// <summary>復号に必要な情報(SPS)が含まれているか。</summary>
    public static bool HasParameterSets(ReadOnlySpan<byte> data, bool hevc)
    {
        for (var i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) continue;
            var type = hevc ? data[i + 3] >> 1 & 0x3F : data[i + 3] & 0x1F;
            if (type == (hevc ? 33 : 7)) return true;
            i += 3;
        }
        return false;
    }
}
