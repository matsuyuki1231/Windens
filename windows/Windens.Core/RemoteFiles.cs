using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace Windens.Core;

/// <summary>Path は貼り付け先からの相対パスで、Windows で使える名前に直してある。</summary>
public sealed record RemoteFile(string Path, bool IsDirectory, long Size, DateTimeOffset Modified);

/// <summary>Mac でコピーされたファイル。一覧も中身も、貼り付けられるまで取りに行かない。</summary>
public sealed class RemoteFiles(FileTransfer transfer, uint offer)
{
    private sealed record Listing(List<Entry> Files);
    private sealed record Entry(string Path, bool Dir, long Size, double Modified);

    private readonly Lock _lock = new();
    private Task<IReadOnlyList<RemoteFile>>? _list;

    public Task<IReadOnlyList<RemoteFile>> ListAsync()
    {
        lock (_lock)
        {
            if (_list is null or { IsFaulted: true } or { IsCanceled: true }) _list = FetchListAsync();
            return _list;
        }
    }

    public RemoteFileReader OpenRead(int index, long size) =>
        new(size, (offset, length) => transfer.ReadAsync(offer, index, offset, length));

    private async Task<IReadOnlyList<RemoteFile>> FetchListAsync() =>
        Parse(await transfer.ListAsync(offer).ConfigureAwait(false));

    public static IReadOnlyList<RemoteFile> Parse(byte[] json)
    {
        var listing = JsonSerializer.Deserialize<Listing>(json, Wire.Json);
        if (listing?.Files is not { Count: > 0 } files) throw new InvalidDataException("empty file list");
        return [.. files.Select(f => new RemoteFile(RemoteFileName.ToWindows(f.Path), f.Dir,
            f.Size >= 0 ? f.Size : throw new InvalidDataException("bad file size"),
            DateTimeOffset.FromUnixTimeSeconds((long)Math.Clamp(f.Modified, 0, 253402300799))))];
    }
}

public static class RemoteFileName
{
    private static readonly HashSet<string> Reserved = new(
        ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
            .. "123456789¹²³".SelectMany(n => new[] { $"COM{n}", $"LPT{n}" })], StringComparer.OrdinalIgnoreCase);

    /// <summary>貼り付け先の外を指すパスは拒否し、Windows で使えない文字や名前は置き換える。</summary>
    public static string ToWindows(string path)
    {
        // Mac では濁点が分かれていることがあるので、Windows で一般的な形にまとめる
        var parts = path.Normalize(NormalizationForm.FormC).Split('/');
        if (parts.Any(p => p is "" or "." or "..")) throw new InvalidDataException("bad file path");
        var result = string.Join('\\', parts.Select(Clean));
        return result.Length <= FileGroupDescriptor.MaxPath ? result : throw new InvalidDataException("file path too long");
    }

    private static string Clean(string name)
    {
        var chars = name.Select(c => c < ' ' || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray();
        // 末尾の点と空白は Windows が取り除いてしまう
        for (var i = chars.Length - 1; i >= 0 && chars[i] is '.' or ' '; i--) chars[i] = '_';
        var clean = new string(chars);
        return Reserved.Contains(clean.Split('.')[0].TrimEnd()) ? "_" + clean : clean;
    }
}

/// <summary>エクスプローラーに渡すファイルの一覧 (FILEGROUPDESCRIPTORW)。</summary>
public static class FileGroupDescriptor
{
    public const int MaxPath = 259;
    private const int EntrySize = 592, NameOffset = 72;
    private const uint HasAttributes = 0x4, HasWriteTime = 0x20, HasSize = 0x40, ShowProgress = 0x4000, Unicode = 0x80000000;

    public static byte[] Build(IReadOnlyList<RemoteFile> files)
    {
        var data = new byte[checked(4 + files.Count * EntrySize)];
        BinaryPrimitives.WriteInt32LittleEndian(data, files.Count);
        for (var i = 0; i < files.Count; i++)
        {
            var entry = data.AsSpan(4 + i * EntrySize, EntrySize);
            var file = files[i];
            BinaryPrimitives.WriteUInt32LittleEndian(entry,
                HasAttributes | HasWriteTime | ShowProgress | Unicode | (file.IsDirectory ? 0 : HasSize));
            BinaryPrimitives.WriteUInt32LittleEndian(entry[36..], file.IsDirectory ? 0x10u : 0x80u);
            BinaryPrimitives.WriteInt64LittleEndian(entry[56..], file.Modified.UtcDateTime.ToFileTimeUtc());
            BinaryPrimitives.WriteUInt32LittleEndian(entry[64..], (uint)(file.Size >> 32));
            BinaryPrimitives.WriteUInt32LittleEndian(entry[68..], (uint)file.Size);
            Encoding.Unicode.GetBytes(file.Path, entry[NameOffset..]);
        }
        return data;
    }
}

/// <summary>
/// ファイルを少しずつ取り寄せる。要求した分しか届かないので、大きなファイルでも入力の通信を詰まらせない。
/// 一度に使うのは 1 つのスレッドだけにすること。
/// </summary>
public sealed class RemoteFileReader(long size, Func<long, int, Task<byte[]>> fetch)
{
    public const int BlockSize = 256 * 1024;
    private readonly Dictionary<long, Task<byte[]>> _blocks = [];

    public long Size => size;

    /// <summary>position からの内容を写し、写した長さを返す。終わりまで読んでいれば 0。</summary>
    public async Task<int> ReadAsync(long position, Memory<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length && position >= 0 && position < size)
        {
            var number = position / BlockSize;
            foreach (var old in _blocks.Keys.Where(n => n != number && n != number + 1).ToList()) _blocks.Remove(old);
            var current = Block(number);
            if ((number + 1) * BlockSize < size) _ = Block(number + 1); // 次を先に頼んでおく
            byte[] block;
            try { block = await current.ConfigureAwait(false); }
            catch { _blocks.Remove(number); throw; }
            var start = (int)(position - number * BlockSize);
            var count = Math.Min(block.Length - start, buffer.Length - total);
            block.AsMemory(start, count).CopyTo(buffer[total..]);
            total += count;
            position += count;
        }
        return total;
    }

    private Task<byte[]> Block(long number) =>
        _blocks.TryGetValue(number, out var block) ? block : _blocks[number] = FetchAsync(number * BlockSize);

    private async Task<byte[]> FetchAsync(long offset)
    {
        var length = (int)Math.Min(BlockSize, size - offset);
        var data = await fetch(offset, length).ConfigureAwait(false);
        // 途中でファイルが短くなったときに、壊れたファイルを作らない
        return data.Length == length ? data : throw new IOException("file changed while copying");
    }
}

/// <summary>1 つの接続での、ファイルの要求と返事の対応を取る。</summary>
public sealed class FileTransfer(Func<byte[], Task> send)
{
    private sealed class Pending(int limit)
    {
        public readonly TaskCompletionSource<byte[]> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly MemoryStream Data = new();
        public int Limit => limit;
    }

    private const int MaxListing = 32 * 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60); // iCloud からの取り寄せなどを待つ

    private readonly ConcurrentDictionary<uint, Pending> _pending = new();
    private volatile bool _closed;
    private uint _next;

    public Task<byte[]> ListAsync(uint offer) => RequestAsync(FrameType.FileList, MaxListing, offer, []);

    public Task<byte[]> ReadAsync(uint offer, int index, long offset, int length)
    {
        var body = new byte[16];
        BinaryPrimitives.WriteInt32BigEndian(body, index);
        BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(4), offset);
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(12), length);
        return RequestAsync(FrameType.FileRead, length, offer, body);
    }

    public void Handle(Frame frame)
    {
        var p = frame.Payload.AsSpan();
        if (p.Length < 5) throw new InvalidDataException("bad file data");
        var id = BinaryPrimitives.ReadUInt32BigEndian(p);
        if (!_pending.TryGetValue(id, out var pending)) return; // 待つのをやめた後に届いたもの
        if (p[4] > 1) { pending.Result.TrySetException(new IOException("file unavailable")); return; }
        if (pending.Data.Length + p.Length - 5 > pending.Limit) throw new InvalidDataException("file data overflow");
        pending.Data.Write(p[5..]);
        if (p[4] == 1) pending.Result.TrySetResult(pending.Data.ToArray());
    }

    /// <summary>切断されたとき、待っている貼り付けを失敗させる。</summary>
    public void Close()
    {
        _closed = true;
        foreach (var pending in _pending.Values) pending.Result.TrySetException(new IOException("disconnected"));
    }

    private async Task<byte[]> RequestAsync(FrameType type, int limit, uint offer, byte[] body)
    {
        var id = Interlocked.Increment(ref _next);
        var pending = _pending[id] = new Pending(limit);
        try
        {
            if (_closed) throw new IOException("disconnected");
            var payload = new byte[8 + body.Length];
            BinaryPrimitives.WriteUInt32BigEndian(payload, id);
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4), offer);
            body.CopyTo(payload, 8);
            await send(Wire.Encode(type, payload)).ConfigureAwait(false);
            return await pending.Result.Task.WaitAsync(Timeout).ConfigureAwait(false);
        }
        finally { _pending.TryRemove(id, out _); }
    }
}
