namespace Windens.Core;

/// <summary>音声の出力先を開けない、または途中で使えなくなった。少し待てば開けることがある。</summary>
public sealed class AudioException(string message, Exception? inner = null) : Exception(message, inner);

public static class AudioFormat
{
    // Mac 側の Windens/Core/AudioBuffer.swift と対になっている。16 ビット整数、リトルエンディアン、左右交互
    public const int SampleRate = 48_000, Channels = 2, FrameSize = 4;
    /// <summary>1 回に送る最大の長さ (20 ミリ秒)。</summary>
    public const int MaxPacket = SampleRate / 50 * FrameSize;
}

/// <summary>Mac で鳴らす音の取り込み元。</summary>
public interface IAudioSource
{
    IAudioStream Open();
}

/// <summary>開いたスレッドだけから使う。</summary>
public interface IAudioStream : IDisposable
{
    /// <summary>Windows での出力先の名前。</summary>
    string Name { get; }
    /// <summary>Mac だけで鳴るか。false なら PC のスピーカーからも音が出ている。</summary>
    bool IsVirtual { get; }
    /// <summary>次の音を短い時間だけ待つ。何も鳴っていなければ空。</summary>
    ReadOnlyMemory<byte> Read();
}

/// <summary>音を取り込んで送り続ける。取り込み元が変わったり使えなくなったりしたら、開き直す。</summary>
internal sealed class AudioPump(IAudioSource source, Func<byte[], Task> send, CancellationToken stop)
{
    public void Run() => AudioRetry.Run(source.Open, stream =>
    {
        Send(Wire.Encode(new ControlMessage { T = "audio", Name = stream.Name, Enabled = stream.IsVirtual }));
        while (!stop.IsCancellationRequested)
        {
            var data = stream.Read();
            for (var offset = 0; offset < data.Length; offset += AudioFormat.MaxPacket)
                Send(Wire.Encode(FrameType.AudioData, data.Span.Slice(offset, Math.Min(AudioFormat.MaxPacket, data.Length - offset))));
        }
    }, () => Send(Wire.Encode(new ControlMessage { T = "audio-error", Error = "unavailable" })), stop);

    // 回線が詰まれば取り込みも待たされ、古い音は Windows の側で捨てられる
    private void Send(byte[] frame) => send(frame).GetAwaiter().GetResult();
}

/// <summary>Mac のマイクの音を流す先。</summary>
public interface IMicrophoneSink
{
    IMicrophoneStream Open();
}

/// <summary>開いたスレッドだけから使う。</summary>
public interface IMicrophoneStream : IDisposable
{
    /// <summary>アプリのマイクの一覧に出る名前。</summary>
    string Name { get; }
    /// <summary>次に音が要る時まで短い時間だけ待ち、buffer から取り出して流す。</summary>
    void Write(AudioBuffer buffer);
}

/// <summary>届いたマイクの音を流し続ける。流す先が使えなくなったら、開き直す。</summary>
internal sealed class MicrophonePump(IMicrophoneSink sink, Func<byte[], Task> send, CancellationToken stop)
{
    private volatile AudioBuffer _buffer = new();

    public void Receive(byte[] data)
    {
        if (data.Length % AudioFormat.FrameSize != 0) throw new InvalidDataException("bad audio");
        _buffer.Write(data);
    }

    public void Run() => AudioRetry.Run(sink.Open, stream =>
    {
        _buffer = new AudioBuffer();
        Send(new ControlMessage { T = "audio", Name = stream.Name, Enabled = true });
        while (!stop.IsCancellationRequested) stream.Write(_buffer);
    }, () => Send(new ControlMessage { T = "audio-error", Error = "unavailable" }), stop);

    private void Send(ControlMessage message) => send(Wire.Encode(message)).GetAwaiter().GetResult();
}

internal static class AudioRetry
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1), ReopenDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>開いて使うことを、stop まで繰り返す。開けないときは、最初の 1 回だけ unavailable を呼ぶ。</summary>
    public static void Run<T>(Func<T> open, Action<T> use, Action unavailable, CancellationToken stop) where T : IDisposable
    {
        var reported = false;
        while (!stop.IsCancellationRequested)
        {
            var opened = false;
            try
            {
                using var stream = open();
                (opened, reported) = (true, false);
                use(stream);
            }
            catch (AudioException)
            {
                // 使っている途中なら、機器が変わっただけのことが多いので、知らせずに開き直す
                if (!opened && !reported)
                {
                    unavailable();
                    reported = true;
                }
                stop.WaitHandle.WaitOne(opened ? ReopenDelay : RetryInterval);
            }
        }
    }
}
