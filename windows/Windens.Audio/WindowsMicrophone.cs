using System.Runtime.InteropServices;
using Windens.Core;

namespace Windens.Audio;

/// <summary>Mac のマイクの音を、仮想ケーブルの入口に流す。アプリは出口側をマイクとして選ぶ。</summary>
public sealed class WindowsMicrophone : IMicrophoneSink
{
    private readonly DeviceChoice _choice;
    private readonly WindowsAudioSource _audio;

    /// <summary>audio と同じケーブルを使うと音が混ざって相手に流れるので、互いに避ける。</summary>
    public WindowsMicrophone(string settingsPath, WindowsAudioSource audio)
    {
        (_choice, _audio) = (new DeviceChoice(settingsPath), audio);
        audio.Reserved = () => _choice.Id;
    }

    /// <summary>流す先。null なら自動で、Windows の音に使っていない VB-Audio のケーブル。</summary>
    public string? SelectedId { get => _choice.Id; set => _choice.Id = value; }

    /// <summary>スピーカーに流すと音が回り込むので、仮想ケーブルだけを対象にする。</summary>
    public AudioDevice? Resolve()
    {
        var cables = AudioDevices.All().Where(d => d.IsVirtualCable).ToList();
        if (_choice.Id is { } id) return cables.FirstOrDefault(d => d.Id == id);
        var used = _audio.Resolve()?.Id;
        return cables.FirstOrDefault(d => d.Id != used && !d.IsCable); // VB-CABLE は Windows の音に使うので、選ばれたときだけ使う
    }

    public IMicrophoneStream Open()
    {
        var device = Resolve() ?? throw new AudioException("仮想ケーブルがありません");
        try { return new RenderStream(device, () => Resolve()?.Id); }
        catch (Exception e) when (AudioDevices.IsAudioError(e)) { throw new AudioException("マイクの音を流せません", e); }
    }

    private sealed class RenderStream : IMicrophoneStream
    {
        private const uint EventCallback = 0x00040000, ConvertQuality = 0x08000000, Convert = 0x80000000;
        private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);

        private readonly string _id;
        private readonly Func<string?> _current;
        private readonly IAudioClient _client;
        private readonly IAudioRenderClient _render;
        private readonly AutoResetEvent _ready = new(false);
        private readonly uint _size;
        private readonly float[] _samples;
        private DateTime _nextCheck = DateTime.UtcNow + CheckInterval;

        public RenderStream(AudioDevice device, Func<string?> current)
        {
            (_id, _current) = (device.Id, current);
            Name = AudioDevices.OutletOf(device)?.Name ?? device.Name;
            var endpoint = AudioDevices.Find(device.Id) ?? throw new AudioException("仮想ケーブルがありません");
            _client = (IAudioClient)endpoint.Activate(typeof(IAudioClient).GUID, 0x17, 0);
            var format = new WaveFormat
            {
                Tag = 3, Channels = 2, SampleRate = AudioFormat.SampleRate, BitsPerSample = 32, // 32 ビット浮動小数点
                FrameSize = 8, BytesPerSecond = AudioFormat.SampleRate * 8,
            };
            _client.Initialize(0, EventCallback | Convert | ConvertQuality, 200_000, 0, format, 0);
            _client.SetEventHandle(_ready.SafeWaitHandle.DangerousGetHandle());
            _size = _client.GetBufferSize();
            _samples = new float[_size * 2];
            _render = (IAudioRenderClient)_client.GetService(typeof(IAudioRenderClient).GUID);
            _client.Start();
        }

        public string Name { get; }

        public void Write(AudioBuffer buffer)
        {
            if (DateTime.UtcNow >= _nextCheck)
            {
                if (_current() != _id) throw new AudioException("流す先が変わりました");
                _nextCheck = DateTime.UtcNow + CheckInterval;
            }
            _ready.WaitOne(20);
            try
            {
                var frames = _size - _client.GetCurrentPadding();
                if (frames == 0) return;
                var samples = _samples.AsSpan(0, (int)frames * 2);
                buffer.Read(samples);
                Marshal.Copy(_samples, 0, _render.GetBuffer(frames), samples.Length);
                _render.ReleaseBuffer(frames, 0);
            }
            catch (Exception e) when (AudioDevices.IsAudioError(e)) { throw new AudioException("マイクの音を流せなくなりました", e); }
        }

        public void Dispose()
        {
            try { _client.Stop(); }
            catch (Exception e) when (AudioDevices.IsAudioError(e)) { }
            Marshal.FinalReleaseComObject(_render);
            Marshal.FinalReleaseComObject(_client);
            _ready.Dispose();
        }
    }
}
