using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Windens.Core;

/// <summary>通信仕様は docs/protocol.md を参照。Mac 側の Windens/Core/WireProtocol.swift と対になっている。</summary>
public enum FrameType : byte
{
    Json = 0x01,
    Ping = 0x02,
    Pong = 0x03,
    Enter = 0x10,
    Leave = 0x11,
    MouseMove = 0x12,
    MouseButton = 0x13,
    Wheel = 0x14,
    Key = 0x15,
    ClipboardStart = 0x20,
    ClipboardData = 0x21,
    FileOffer = 0x30,
    FileList = 0x31,
    FileRead = 0x32,
    FileData = 0x33,
    MediaStart = 0x40,
    MediaData = 0x41,
    CursorMove = 0x42,
    MediaAck = 0x43,
    AudioData = 0x50,
}

public readonly record struct Frame(FrameType Type, byte[] Payload);

public sealed record MonitorInfo(string Id, string Name, int X, int Y, int Width, int Height, double Scale, bool Primary,
    bool Virtual = false);

/// <summary>JSON の制御メッセージ。種類ごとに使う項目だけを埋める。</summary>
public sealed record ControlMessage
{
    public required string T { get; init; }
    public int? Version { get; init; }
    public string? Id { get; init; }
    public string? Name { get; init; }
    public byte[]? Nonce { get; init; }
    public string? Mode { get; init; }
    public byte[]? Proof { get; init; }
    public byte[]? Key { get; init; }
    public string? Error { get; init; }
    public bool? Enabled { get; init; }
    public IReadOnlyList<MonitorInfo>? Monitors { get; init; }
    public IReadOnlyList<string>? Features { get; init; }
    public string? Channel { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public int? Megabits { get; init; }
}

public static class Wire
{
    public const int Version = 1;
    public const int DefaultPort = 45820;
    public const int MaxPayload = 64 * 1024;
    public const string DiscoveryProbe = "WINDENS-DISCOVER-1";
    public const int PairingIterations = 200_000;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] Encode(FrameType type, ReadOnlySpan<byte> payload)
    {
        var buffer = new byte[5 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(buffer, (uint)payload.Length);
        buffer[4] = (byte)type;
        payload.CopyTo(buffer.AsSpan(5));
        return buffer;
    }

    public static byte[] Encode(ControlMessage message) =>
        Encode(FrameType.Json, JsonSerializer.SerializeToUtf8Bytes(message, Json));

    public static async Task<Frame> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (length > MaxPayload) throw new InvalidDataException("frame too large");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return new Frame((FrameType)header[4], payload);
    }

    /// <summary>呼び出したスレッドのまま読み取る。画面の切り替えがスレッド単位なので、サービスで使う。</summary>
    public static Frame ReadFrame(Stream stream)
    {
        Span<byte> header = stackalloc byte[5];
        stream.ReadExactly(header);
        var length = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (length > MaxPayload) throw new InvalidDataException("frame too large");
        var payload = new byte[length];
        stream.ReadExactly(payload);
        return new Frame((FrameType)header[4], payload);
    }

    public static ControlMessage ParseControl(Frame frame)
    {
        if (frame.Type != FrameType.Json) throw new InvalidDataException("control message expected");
        return JsonSerializer.Deserialize<ControlMessage>(frame.Payload, Json)
            ?? throw new InvalidDataException("empty control message");
    }

    /// <summary>TLS 証明書のハッシュを含めることで、中間者が証明を中継できないようにする。</summary>
    public static byte[] Proof(byte[] key, string role, byte[] certHash, byte[] serverNonce, byte[] clientNonce) =>
        HMACSHA256.HashData(key, (byte[])[.. Encoding.ASCII.GetBytes($"windens-{role}-v1"), .. certHash, .. serverNonce, .. clientNonce]);

    public static byte[] PairingKey(string code, byte[] serverNonce, byte[] clientNonce) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.ASCII.GetBytes(NormalizeCode(code)), (byte[])[.. serverNonce, .. clientNonce],
            PairingIterations, HashAlgorithmName.SHA256, 32);

    public static string NormalizeCode(string code) =>
        new([.. code.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit)]);
}
