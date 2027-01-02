using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;
using Windens.Core;
using ResultCode = Vortice.MediaFoundation.ResultCode;

namespace Windens.Display;

/// <summary>
/// Media Foundation で圧縮する。GPU の HEVC、GPU の H.264、CPU の H.264 の順に、使えるものを選ぶ。
/// </summary>
internal sealed class VideoEncoder : IDisposable
{
    private const uint FlagSync = 0x1, FlagHardware = 0x4, FlagSortAndFilter = 0x40;
    private const int NeedInput = 601, HaveOutput = 602; // METransformNeedInput, METransformHaveOutput
    private const int ProvidesSamples = 0x100;
    private const int MaxPatience = 30;
    private const long FrameDuration = 10_000_000 / 60;

    private readonly IMFActivate _activate;
    private readonly IMFTransform _transform;
    private readonly CodecSettings? _settings;
    private readonly IMFDXGIDeviceManager? _manager;
    private readonly ID3D11Device _device;
    private readonly bool _isHevc, _isAsync;
    private readonly int _width, _height;
    private readonly object _events = new();
    private ID3D11Texture2D? _staging;
    private IMFMediaEventGenerator? _generator;
    private Thread? _listener;
    private int _inputs, _outputs, _pending;
    private bool _failed;
    private long _time;
    private int _patience = MaxPatience;

    public static VideoEncoder Create(ID3D11Device device, int width, int height, int megabits)
    {
        var errors = new List<Exception>();
        try { MediaFactory.MFStartup(false).CheckError(); }
        catch (Exception e) when (e is SharpGenException or DllNotFoundException) { throw new DisplayException(DisplayException.EncoderFailed, e); } // Windows N など

        foreach (var (format, flags) in ((Guid, uint)[])
            [(VideoFormatGuids.Hevc, FlagHardware), (VideoFormatGuids.H264, FlagHardware), (VideoFormatGuids.H264, FlagSync)])
        {
            using var found = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder, flags | FlagSortAndFilter,
                null, new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = format });
            foreach (var activate in found)
            {
                // GPU が複数あると、画面を描いていない方の圧縮機能も並ぶ。使えるものが見つかるまで試す
                try { return new VideoEncoder(activate.QueryInterface<IMFActivate>(), device, format == VideoFormatGuids.Hevc, width, height, megabits); }
                catch (SharpGenException e) { errors.Add(e); }
            }
        }
        MediaFactory.MFShutdown();
        throw new DisplayException(DisplayException.EncoderFailed, new AggregateException(errors));
    }

    private VideoEncoder(IMFActivate activate, ID3D11Device device, bool isHevc, int width, int height, int megabits)
    {
        (_activate, _device, _isHevc, _width, _height) = (activate, device, isHevc, width, height);
        _transform = activate.ActivateObject<IMFTransform>();
        try
        {
            using var attributes = _transform.Attributes;
            _isAsync = MediaFactory.MFGetAttributeUInt32(attributes, TransformAttributeKeys.TransformAsync, 0) == 1;
            if (_isAsync) attributes.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u);
            if (MediaFactory.MFGetAttributeUInt32(attributes, TransformAttributeKeys.D3D11Aware, 0) == 1)
            {
                _manager = MediaFactory.MFCreateDXGIDeviceManager();
                _manager.ResetDevice(device).CheckError();
                _transform.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)_manager.NativePointer);
            }

            var bitrate = (uint)megabits * 1_000_000;
            _settings = CodecSettings.From(_transform);
            _settings?.Set(CodecSettings.LowLatency, true);
            _settings?.Set(CodecSettings.RateControl, 0); // 固定ビットレート
            _settings?.Set(CodecSettings.MeanBitRate, bitrate);
            _settings?.Set(CodecSettings.BFrames, 0);
            _settings?.Set(CodecSettings.GopSize, 600); // 途中から見ることはないので、キーフレームは必要なときだけ作る

            using (var output = CreateType(isHevc ? VideoFormatGuids.Hevc : VideoFormatGuids.H264))
            {
                output.Set(MediaTypeAttributeKeys.AvgBitrate, bitrate);
                output.Set(MediaTypeAttributeKeys.Mpeg2Profile, isHevc ? 1u : 100u); // Main / High
                _transform.SetOutputType(0, output, 0);
            }
            using (var input = CreateType(VideoFormatGuids.NV12)) _transform.SetInputType(0, input, 0);

            _transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
            _transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
            if (_isAsync)
            {
                _generator = _transform.QueryInterface<IMFMediaEventGenerator>();
                _listener = new Thread(Listen) { IsBackground = true, Name = "Windens encoder" };
                _listener.Start();
            }
        }
        catch
        {
            Close();
            throw;
        }
    }

    /// <summary>1 フレームを渡す。圧縮が追いついていなければ false。</summary>
    public bool Submit(ID3D11Texture2D texture, bool forceKey)
    {
        if (_isAsync && !WaitFor(ref _inputs, 100)) return false;
        if (forceKey) _settings?.Set(CodecSettings.ForceKeyFrame, 1);
        using var buffer = _manager is null ? CopyToMemory(texture)
            : MediaFactory.MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, texture, 0, false);
        if (_manager is not null) buffer.CurrentLength = buffer.MaxLength;
        using var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        sample.SampleTime = _time;
        sample.SampleDuration = FrameDuration;
        _time += FrameDuration;
        _transform.ProcessInput(0, sample, 0);
        _pending++;
        return true;
    }

    /// <summary>できあがったフレームを返す。渡した分が終わるのを少しだけ待つ。</summary>
    public List<MediaPacket> TakeOutput()
    {
        var result = new List<MediaPacket>();
        while (_pending > 0)
        {
            if (_isAsync && !WaitFor(ref _outputs, _patience))
            {
                _patience = Math.Max(1, _patience / 2); // 次のフレームを渡すまで出さない圧縮機能では、待っても無駄になる
                break;
            }
            _patience = MaxPatience;
            if (!ReadOutput(result)) break;
        }
        return result;
    }

    public void Dispose()
    {
        try
        {
            _transform.ProcessMessage(TMessageType.MessageCommandFlush, 0);
            _transform.ProcessMessage(TMessageType.MessageNotifyEndStreaming, 0);
        }
        catch (SharpGenException) { } // GPU が失われた後など
        Close();
        MediaFactory.MFShutdown();
    }

    private void Close()
    {
        _activate.ShutdownObject(); // 待っている GetEvent もここで終わる
        _listener?.Join(2000);
        _generator?.Dispose();
        _settings?.Dispose();
        _transform.Dispose();
        _manager?.Dispose();
        _staging?.Dispose();
        _activate.Dispose();
    }

    private IMFMediaType CreateType(Guid format)
    {
        var type = MediaFactory.MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        type.Set(MediaTypeAttributeKeys.Subtype, format);
        type.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
        MediaFactory.MFSetAttributeSize(type, MediaTypeAttributeKeys.FrameSize, (uint)_width, (uint)_height).CheckError();
        MediaFactory.MFSetAttributeRatio(type, MediaTypeAttributeKeys.FrameRate, 60, 1).CheckError();
        MediaFactory.MFSetAttributeRatio(type, MediaTypeAttributeKeys.PixelAspectRatio, 1, 1).CheckError();
        return type;
    }

    private bool ReadOutput(List<MediaPacket> result)
    {
        var info = _transform.GetOutputStreamInfo(0);
        var output = new OutputDataBuffer();
        if ((info.Flags & ProvidesSamples) == 0)
        {
            output.Sample = MediaFactory.MFCreateSample();
            using var memory = MediaFactory.MFCreateMemoryBuffer(Math.Max(info.Size, _width * _height * 2));
            output.Sample.AddBuffer(memory);
        }
        try
        {
            var status = _transform.ProcessOutput(ProcessOutputFlags.None, 1, ref output, out _);
            if (status == ResultCode.TransformNeedMoreInput) return false;
            if (status == ResultCode.TransformStreamChange)
            {
                using var type = _transform.GetOutputAvailableType(0, 0);
                _transform.SetOutputType(0, type, 0);
                return true;
            }
            status.CheckError();
            _pending--;
            if (output.Sample is not { } sample) return true;
            var isKey = MediaFactory.MFGetAttributeUInt32(sample, SampleAttributeKeys.CleanPoint, 0) == 1;
            using var buffer = sample.ConvertToContiguousBuffer();
            buffer.Lock(out var pointer, out _, out var length);
            var data = new byte[length];
            Marshal.Copy(pointer, data, 0, length);
            buffer.Unlock();
            if (length == 0) return true;
            if (isKey && !AnnexB.HasParameterSets(data, _isHevc)) data = [.. SequenceHeader(), .. data];
            result.Add(new MediaPacket(MediaKind.Video, _width, _height, data, isKey, _isHevc));
            return true;
        }
        finally
        {
            output.Sample?.Dispose();
            output.Events?.Dispose();
        }
    }

    private byte[] SequenceHeader()
    {
        using var type = _transform.GetOutputCurrentType(0);
        return type.GetBlobSize(MediaTypeAttributeKeys.MpegSequenceHeader, out var size).Success && size > 0
            ? type.GetBlob(MediaTypeAttributeKeys.MpegSequenceHeader) : [];
    }

    /// <summary>GPU を直接読めない圧縮機能のために、メモリへ写す。</summary>
    private unsafe IMFMediaBuffer CopyToMemory(ID3D11Texture2D texture)
    {
        if (_staging is null)
        {
            var description = texture.Description;
            (description.Usage, description.BindFlags, description.CPUAccessFlags) = (ResourceUsage.Staging, BindFlags.None, CpuAccessFlags.Read);
            _staging = _device.CreateTexture2D(description);
        }
        using var context = _device.ImmediateContext;
        context.CopyResource(_staging, texture);
        var size = _width * _height * 3 / 2;
        var buffer = MediaFactory.MFCreateMemoryBuffer(size);
        var map = context.Map(_staging, 0, MapMode.Read);
        try
        {
            buffer.Lock(out var target, out _, out _);
            for (var y = 0; y < _height * 3 / 2; y++) // 輝度の下に、半分の高さの色差が続く
                Buffer.MemoryCopy((byte*)map.DataPointer + (long)y * map.RowPitch, (byte*)target + (long)y * _width, _width, _width);
            buffer.Unlock();
        }
        finally { context.Unmap(_staging, 0); }
        buffer.CurrentLength = size;
        return buffer;
    }

    private bool WaitFor(ref int count, int milliseconds)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        lock (_events)
        {
            while (count == 0)
            {
                if (_failed) throw new DisplayLostException();
                var left = (int)(deadline - Environment.TickCount64);
                if (left <= 0 || !Monitor.Wait(_events, left)) return false;
            }
            count--;
            return true;
        }
    }

    private void Listen()
    {
        try
        {
            while (true)
            {
                using var e = _generator!.GetEvent(0);
                lock (_events)
                {
                    if (e.Status.Failure) _failed = true;
                    if ((int)e.EventType == NeedInput) _inputs++;
                    if ((int)e.EventType == HaveOutput) _outputs++;
                    Monitor.PulseAll(_events);
                }
            }
        }
        catch (SharpGenException)
        {
            lock (_events) { _failed = true; Monitor.PulseAll(_events); }
        }
    }
}

/// <summary>ICodecAPI。Vortice に含まれないので、使う分だけ直接呼ぶ。対応していない設定は無視する。</summary>
internal sealed unsafe class CodecSettings : IDisposable
{
    public static readonly Guid RateControl = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid MeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid GopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid BFrames = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    public static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid ForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");

    private const int SetValueSlot = 9;
    private static readonly Guid InterfaceId = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Variant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public uint UInt;
        [FieldOffset(8)] public short Bool;
    }

    private nint _pointer;

    public static CodecSettings? From(ComObject transform) =>
        Marshal.QueryInterface(transform.NativePointer, in InterfaceId, out var pointer) >= 0 ? new CodecSettings { _pointer = pointer } : null;

    public void Set(Guid key, uint value) => Set(key, new Variant { Type = 19, UInt = value }); // VT_UI4
    public void Set(Guid key, bool value) => Set(key, new Variant { Type = 11, Bool = (short)(value ? -1 : 0) }); // VT_BOOL

    private void Set(Guid key, Variant value) =>
        ((delegate* unmanaged[Stdcall]<nint, Guid*, Variant*, int>)(*(void***)_pointer)[SetValueSlot])(_pointer, &key, &value);

    public void Dispose()
    {
        if (_pointer != 0) Marshal.Release(_pointer);
        _pointer = 0;
    }
}
