using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Windens.Core;

/// <summary>
/// Windows でコピーしたファイルを、Mac からの要求に応じて読み出す。Mac 側の Windens/Core/FileOffers.swift と同じ規則に従う。
/// 渡すのは直前にコピーしたものだけ。ただし、貼り付けの途中で別のファイルをコピーしても、その貼り付けは続けられる。
/// </summary>
public sealed class FileOffers : IDisposable
{
    private sealed record Entry(string Path, bool Dir, long Size, double Modified);

    private sealed class Offer(uint id, IReadOnlyList<string> roots)
    {
        public uint Id => id;
        public IReadOnlyList<string> Roots => roots;
        public List<(string Path, bool IsFile)> Files { get; set; } = [];
        public long? LastUsed { get; set; }
    }

    private const int MaxRead = 1024 * 1024, MaxEntries = 20_000, MaxQueued = 64;
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);

    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _turn = new(1);
    private readonly List<Offer> _offers = [];
    private uint _next = 1;
    private int _queued;
    private (uint Offer, int Index, SafeFileHandle Handle)? _opened;

    /// <summary>新しくコピーされたファイルを登録し、Mac に伝える番号を返す。</summary>
    public uint Add(IReadOnlyList<string> paths)
    {
        lock (_lock)
        {
            Prune();
            _offers.Add(new Offer(_next, paths));
            return _next++;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _offers.Clear();
            CloseFile();
        }
    }

    public void Dispose() => Clear();

    /// <summary>要求に応じる。読み取りには時間がかかるので、受信を止めないよう別のスレッドで順に行う。</summary>
    public Task HandleAsync(Frame frame, Func<byte[], Task> send)
    {
        var p = frame.Payload;
        if (p.Length != (frame.Type == FrameType.FileList ? 8 : 24)) throw new InvalidDataException("bad file request");
        var (id, offer) = (BinaryPrimitives.ReadUInt32BigEndian(p), BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(4)));
        Func<Offer, byte[]> action = List;
        if (frame.Type == FrameType.FileRead)
        {
            var index = BinaryPrimitives.ReadInt32BigEndian(p.AsSpan(8));
            var offset = BinaryPrimitives.ReadInt64BigEndian(p.AsSpan(12));
            var length = BinaryPrimitives.ReadInt32BigEndian(p.AsSpan(20));
            if (offset < 0 || length is < 1 or > MaxRead) throw new InvalidDataException("bad file request");
            action = o => Read(o, index, offset, length);
        }
        if (Interlocked.Increment(ref _queued) > MaxQueued) throw new InvalidDataException("too many file requests");
        return Task.Run(async () =>
        {
            await _turn.WaitAsync().ConfigureAwait(false);
            try { await ReplyAsync(id, Run(offer, action), send).ConfigureAwait(false); }
            finally
            {
                _turn.Release();
                Interlocked.Decrement(ref _queued);
            }
        });
    }

    /// <summary>応じられなければ null。</summary>
    private byte[]? Run(uint id, Func<Offer, byte[]> action)
    {
        Offer? offer;
        lock (_lock)
        {
            Prune();
            offer = _offers.Find(o => o.Id == id);
            if (offer is null) return null;
            offer.LastUsed = Environment.TickCount64;
        }
        try { return action(offer); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException or ObjectDisposedException) { return null; }
        // 一覧や読み取りに時間がかかっても、続きの要求を受けられるようにする
        finally { lock (_lock) offer.LastUsed = Environment.TickCount64; }
    }

    private static async Task ReplyAsync(uint id, byte[]? data, Func<byte[], Task> send)
    {
        var offset = 0;
        while (true)
        {
            var count = Math.Min(ClipboardContent.ChunkSize, (data?.Length ?? 0) - offset);
            var payload = new byte[5 + count];
            BinaryPrimitives.WriteUInt32BigEndian(payload, id);
            data?.AsSpan(offset, count).CopyTo(payload.AsSpan(5));
            offset += count;
            var isLast = data is null || offset == data.Length;
            payload[4] = (byte)(data is null ? 2 : isLast ? 1 : 0);
            await send(Wire.Encode(FrameType.FileData, payload)).ConfigureAwait(false);
            if (isLast) return;
        }
    }

    /// <summary>最新のものと、貼り付けの途中のもの以外を捨てる。</summary>
    private void Prune()
    {
        var now = Environment.TickCount64;
        var latest = _offers.LastOrDefault();
        _offers.RemoveAll(o => o != latest && !(o.LastUsed is { } used && now - used <= Grace.TotalMilliseconds));
    }

    private static byte[] List(Offer offer)
    {
        var found = new List<(string Path, Entry Entry)>();
        foreach (var root in offer.Roots)
        {
            var path = Path.TrimEndingDirectorySeparator(root);
            // ドライブそのものには、ファイルとしての名前がない
            if (Path.GetFileName(path) is not { Length: > 0 } name) throw new IOException("no file name");
            Walk(path, name, found);
        }
        var data = JsonSerializer.SerializeToUtf8Bytes(new { files = found.Select(f => f.Entry) }, Wire.Json);
        if (found.Count == 0 || data.Length > ClipboardContent.MaxSize) throw new IOException("cannot list files");
        offer.Files = [.. found.Select(f => (f.Path, !f.Entry.Dir))];
        return data;
    }

    /// <summary>読めないものがあれば、黙って抜かさずに全体を失敗させる。リンクは、コピーした範囲の外を指せるので渡さない。</summary>
    private static void Walk(string path, string name, List<(string, Entry)> found)
    {
        if (found.Count >= MaxEntries) throw new IOException("too many files");
        var isDirectory = Directory.Exists(path);
        FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException(null, path);
        if (info.LinkTarget is not null) return;
        var modified = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds();
        found.Add((path, new Entry(name, isDirectory, isDirectory ? 0 : ((FileInfo)info).Length, modified)));
        if (!isDirectory) return;
        foreach (var child in Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal))
        {
            var childName = Path.GetFileName(child);
            if (childName.ToLowerInvariant() is not ("desktop.ini" or "thumbs.db")) Walk(child, $"{name}/{childName}", found);
        }
    }

    private byte[] Read(Offer offer, int index, long offset, int length)
    {
        if (index < 0 || index >= offer.Files.Count || !offer.Files[index].IsFile) throw new IOException("not a listed file");
        lock (_lock)
        {
            if (!_offers.Contains(offer)) throw new IOException("offer withdrawn");
            if (_opened is not { } current || current.Offer != offer.Id || current.Index != index)
            {
                CloseFile();
                var path = offer.Files[index].Path;
                if (new FileInfo(path).LinkTarget is not null) throw new IOException("replaced by a link");
                _opened = (offer.Id, index, File.OpenHandle(path, share: FileShare.ReadWrite | FileShare.Delete));
            }
            var handle = _opened.Value.Handle;
            var data = new byte[length];
            var count = 0;
            while (count < length && RandomAccess.Read(handle, data.AsSpan(count), offset + count) is var n and > 0) count += n;
            // 読み終えたら閉じ、ファイルの移動やディスクの取り出しを妨げないようにする
            if (offset + count >= RandomAccess.GetLength(handle)) CloseFile();
            return count == length ? data : data[..count];
        }
    }

    private void CloseFile()
    {
        _opened?.Handle.Dispose();
        _opened = null;
    }
}
