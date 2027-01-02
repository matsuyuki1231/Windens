using System.Runtime.InteropServices;
using Windens.Core;

namespace Windens.Audio;

/// <summary>出力先で鳴っている音を取り込む。settingsPath に、選ばれた出力先を保存する。</summary>
public sealed class WindowsAudioSource(string settingsPath) : IAudioSource
{
    private readonly DeviceChoice _choice = new(settingsPath);

    /// <summary>取り込む出力先。null なら自動で、VB-CABLE があればそれ、なければ Windows の既定の出力先。</summary>
    public string? SelectedId { get => _choice.Id; set => _choice.Id = value; }

    /// <summary>マイク用に選ばれていて、使ってはいけない出力先。</summary>
    internal Func<string?> Reserved { get; set; } = () => null;

    /// <summary>今の設定で取り込む出力先。</summary>
    public AudioDevice? Resolve()
    {
        var reserved = Reserved();
        var devices = AudioDevices.All().Where(d => d.Id != reserved).ToList();
        if (_choice.Id is { } id && devices.FirstOrDefault(d => d.Id == id) is { } selected) return selected;
        if (AudioDevices.Cable(devices) is { } cable) return cable;
        var current = AudioDevices.DefaultId();
        return devices.FirstOrDefault(d => d.Id == current);
    }

    public IAudioStream Open()
    {
        var device = Resolve() ?? throw new AudioException("音声の出力先がありません");
        try { return new LoopbackStream(device, () => Resolve()?.Id); }
        catch (Exception e) when (AudioDevices.IsAudioError(e)) { throw new AudioException("音声を取り込めません", e); }
    }

    /// <summary>
    /// 録音側の「CABLE Output」ではなく出力側から取り込む。録音側を使うには、Windows のマイクの許可が必要になる。
    /// </summary>
    private sealed class LoopbackStream : IAudioStream
    {
        private const uint Loopback = 0x00020000, EventCallback = 0x00040000, ConvertQuality = 0x08000000, Convert = 0x80000000;
        private const uint Silent = 2;
        private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);

        private readonly string _id;
        private readonly Func<string?> _current;
        private readonly IAudioClient _client;
        private readonly IAudioCaptureClient _capture;
        private readonly AutoResetEvent _ready = new(false);
        private byte[] _buffer = new byte[AudioFormat.MaxPacket];
        private DateTime _nextCheck = DateTime.UtcNow + CheckInterval;

        public LoopbackStream(AudioDevice device, Func<string?> current)
        {
            (_id, _current, Name, IsVirtual) = (device.Id, current, device.Name, device.IsVirtualCable);
            var endpoint = AudioDevices.Find(device.Id) ?? throw new AudioException("音声の出力先がありません");
            _client = (IAudioClient)endpoint.Activate(typeof(IAudioClient).GUID, 0x17, 0);
            var format = new WaveFormat
            {
                Tag = 1, Channels = AudioFormat.Channels, SampleRate = AudioFormat.SampleRate, BitsPerSample = 16,
                FrameSize = AudioFormat.FrameSize, BytesPerSecond = AudioFormat.SampleRate * AudioFormat.FrameSize,
            };
            // 出力先の形式が何であっても、Windows に 48kHz ステレオへ変換してもらう
            _client.Initialize(0, Loopback | EventCallback | Convert | ConvertQuality, 2_000_000, 0, format, 0);
            _client.SetEventHandle(_ready.SafeWaitHandle.DangerousGetHandle());
            _capture = (IAudioCaptureClient)_client.GetService(typeof(IAudioCaptureClient).GUID);
            _client.Start();
        }

        public string Name { get; }
        public bool IsVirtual { get; }

        public ReadOnlyMemory<byte> Read()
        {
            if (DateTime.UtcNow >= _nextCheck)
            {
                // 既定の出力先や設定が変わったら、開き直してもらう
                if (_current() != _id) throw new AudioException("出力先が変わりました");
                _nextCheck = DateTime.UtcNow + CheckInterval;
            }
            _ready.WaitOne(20); // 何も鳴っていない間は通知が来ない
            try
            {
                var length = 0;
                while (_capture.GetNextPacketSize() > 0)
                {
                    var status = _capture.GetBuffer(out var data, out var frames, out var flags, out _, out _);
                    Marshal.ThrowExceptionForHR(status);
                    if (status != 0) break; // 空だった
                    var size = (int)frames * AudioFormat.FrameSize;
                    if (_buffer.Length < length + size) Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, length + size));
                    if ((flags & Silent) != 0) Array.Clear(_buffer, length, size);
                    else Marshal.Copy(data, _buffer, length, size);
                    length += size;
                    _capture.ReleaseBuffer(frames);
                }
                return _buffer.AsMemory(0, length);
            }
            catch (Exception e) when (AudioDevices.IsAudioError(e)) { throw new AudioException("音声の取り込みが止まりました", e); }
        }

        public void Dispose()
        {
            try { _client.Stop(); }
            catch (Exception e) when (AudioDevices.IsAudioError(e)) { }
            Marshal.FinalReleaseComObject(_capture);
            Marshal.FinalReleaseComObject(_client);
            _ready.Dispose();
        }
    }
}
