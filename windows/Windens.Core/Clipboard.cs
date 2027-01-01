using System.Buffers.Binary;

namespace Windens.Core;

public enum ClipboardKind : byte { Text = 1, Png = 2 }

/// <summary>テキストは UTF-8 で、改行は LF に揃える。</summary>
public sealed record ClipboardContent(ClipboardKind Kind, byte[] Data)
{
    public const int MaxSize = 32 * 1024 * 1024;
    public const int ChunkSize = 32 * 1024;

    public bool IsSendable => Data.Length is > 0 and <= MaxSize;

    /// <summary>入力や Pong を間に挟めるよう、小さなフレームに分ける。</summary>
    public IEnumerable<byte[]> Frames()
    {
        var header = new byte[5];
        header[0] = (byte)Kind;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), Data.Length);
        yield return Wire.Encode(FrameType.ClipboardStart, header);
        for (var offset = 0; offset < Data.Length; offset += ChunkSize)
            yield return Wire.Encode(FrameType.ClipboardData, Data.AsSpan(offset, Math.Min(ChunkSize, Data.Length - offset)));
    }
}

/// <summary>OS のクリップボード。Changed は、Set による変更では発生させない。</summary>
public interface IClipboardBridge
{
    event Action<ClipboardContent>? Changed;

    /// <summary>Windows でファイルがコピーされた。SetFiles による変更では発生させない。</summary>
    event Action<IReadOnlyList<string>>? FilesCopied;
    void Set(ClipboardContent content);

    /// <summary>Mac でファイルがコピーされた。貼り付けられたときに取り寄せる。</summary>
    void SetFiles(RemoteFiles files);

    /// <summary>取り寄せられなくなったので、SetFiles の内容が残っていれば取り下げる。</summary>
    void ClearFiles();
}

/// <summary>分割されたフレームを組み立てる。途中で次の内容が始まったら、前の分は捨てる。</summary>
public sealed class ClipboardReceiver
{
    private MemoryStream? _buffer;
    private ClipboardKind _kind;
    private int _expected;

    public ClipboardContent? Handle(Frame frame)
    {
        if (frame.Type == FrameType.ClipboardStart)
        {
            _buffer = null;
            if (frame.Payload.Length != 5) throw new InvalidDataException("bad clipboard header");
            _kind = (ClipboardKind)frame.Payload[0];
            _expected = BinaryPrimitives.ReadInt32BigEndian(frame.Payload.AsSpan(1));
            if (_expected is <= 0 or > ClipboardContent.MaxSize) throw new InvalidDataException("bad clipboard size");
            _buffer = new MemoryStream();
            return null;
        }
        if (_buffer is null) return null;
        if (_buffer.Length + frame.Payload.Length > _expected) throw new InvalidDataException("clipboard overflow");
        _buffer.Write(frame.Payload);
        if (_buffer.Length < _expected) return null;
        var data = _buffer.ToArray();
        _buffer = null;
        return Enum.IsDefined(_kind) ? new ClipboardContent(_kind, data) : null;
    }
}
