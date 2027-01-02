using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windens.Core;
using ResultCode = Vortice.DXGI.ResultCode;

namespace Windens.Display;

/// <summary>1 つのモニターを Desktop Duplication で取り込み、GPU 上で NV12 に変換して圧縮する。</summary>
internal sealed class DesktopStream : IDisplayStream
{
    private const uint WaitMilliseconds = 16;
    /// <summary>画面が止まった後に同じ内容を送り直す回数。動いている間に粗くなった画質を戻す。</summary>
    private const int SettleFrames = 6;

    private readonly List<IDisposable> _resources = [];
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11Device _device;
    private readonly IDXGIOutputDuplication _duplication;
    private readonly NV12Converter _converter;
    private readonly VideoEncoder _encoder;
    private byte[] _shape = [];
    private bool _hasFrame, _needsKey = true;
    private int _emptyFrames, _settle;

    public DesktopStream(string monitor, int megabits)
    {
        MonitorId = monitor;
        try
        {
            var (adapter, output) = Find(monitor);
            using (adapter)
            using (output)
            {
                D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                    [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out ID3D11Device? device, out ID3D11DeviceContext? context).CheckError();
                _device = Own(device!);
                _context = Own(context!);
                using (var threading = _device.QueryInterface<ID3D11Multithread>()) threading.SetMultithreadProtected(true); // 圧縮側も同じ GPU を使う
                using var output5 = output.QueryInterface<IDXGIOutput5>();
                _duplication = Own(output5.DuplicateOutput1(_device, [Format.B8G8R8A8_UNorm]));
            }
            var mode = _duplication.Description.ModeDescription;
            (Width, Height) = ((int)mode.Width & ~1, (int)mode.Height & ~1);
            _converter = Own(new NV12Converter(_device, _context, mode.Width, mode.Height, (uint)Width, (uint)Height));
            _encoder = Own(VideoEncoder.Create(_device, Width, Height, megabits));
        }
        catch (SharpGenException e)
        {
            Dispose();
            throw new DisplayLostException(e);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string MonitorId { get; }
    public int Width { get; }
    public int Height { get; }

    public DisplayUpdate Read(bool forceKey)
    {
        _needsKey |= forceKey;
        try { return ReadCore(); }
        catch (SharpGenException e) { throw new DisplayLostException(e); }
    }

    public void Dispose()
    {
        for (var i = _resources.Count - 1; i >= 0; i--) _resources[i].Dispose();
        _resources.Clear();
    }

    private DisplayUpdate ReadCore()
    {
        var media = new List<MediaPacket>();
        CursorPosition? cursor = null;
        var changed = false;

        var result = _duplication.AcquireNextFrame(WaitMilliseconds, out var info, out var resource);
        if (result.Success)
        {
            try
            {
                if (info.LastMouseUpdateTime != 0)
                {
                    var p = info.PointerPosition;
                    cursor = new CursorPosition(p.Visible, p.Position.X, p.Position.Y);
                }
                if (info.PointerShapeBufferSize > 0 && ReadShape(info.PointerShapeBufferSize) is { } shape) media.Add(shape);
                // 最初は、まだ描かれていない真っ黒な画面が届くことがある
                if (info.LastPresentTime != 0 || (!_hasFrame && ++_emptyFrames > 10))
                {
                    using var texture = resource!.QueryInterface<ID3D11Texture2D>();
                    _converter.Load(texture);
                    _hasFrame = changed = true;
                    _settle = SettleFrames;
                }
            }
            finally
            {
                resource?.Dispose();
                _duplication.ReleaseFrame();
            }
        }
        else if (result != ResultCode.WaitTimeout)
        {
            throw new DisplayLostException(new SharpGenException(result));
        }

        if (_hasFrame && !changed && _settle > 0 && result == ResultCode.WaitTimeout)
        {
            _settle--;
            changed = true;
        }
        if (_hasFrame && (changed || _needsKey))
        {
            if (_encoder.Submit(_converter.Convert(), _needsKey)) _needsKey = false;
        }
        media.AddRange(_encoder.TakeOutput());
        return new DisplayUpdate(media, cursor);
    }

    private unsafe MediaPacket? ReadShape(uint size)
    {
        if (_shape.Length < size) _shape = new byte[size];
        fixed (byte* buffer = _shape)
        {
            if (_duplication.GetFramePointerShape((uint)_shape.Length, (nint)buffer, out _, out var info).Failure) return null;
            return CursorShape.Convert((int)info.Type, (int)info.Width, (int)info.Height, (int)info.Pitch, _shape);
        }
    }

    private T Own<T>(T resource) where T : IDisposable
    {
        _resources.Add(resource);
        return resource;
    }

    /// <summary>仮想モニターは、実際に描画している GPU の出力として現れる。</summary>
    private static (IDXGIAdapter1, IDXGIOutput) Find(string monitor)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
            {
                if (output.Description.DeviceName == monitor) return (adapter, output);
                output.Dispose();
            }
            adapter.Dispose();
        }
        throw new DisplayLostException();
    }
}

/// <summary>取り込んだ画面を手元に写し、圧縮に使う NV12(BT.709)へ変換する。</summary>
internal sealed class NV12Converter : IDisposable
{
    /// <summary>圧縮側が前のフレームを読み終える前に上書きしないよう、順番に使い回す。</summary>
    private const int PoolSize = 8;

    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11VideoContext1 _video;
    private readonly ID3D11VideoProcessorEnumerator _enumerator;
    private readonly ID3D11VideoProcessor _processor;
    private readonly ID3D11Texture2D _copy;
    private readonly ID3D11VideoProcessorInputView _input;
    private readonly (ID3D11Texture2D Texture, ID3D11VideoProcessorOutputView View)[] _pool;
    private int _next;

    public NV12Converter(ID3D11Device device, ID3D11DeviceContext context, uint width, uint height, uint outputWidth, uint outputHeight)
    {
        _context = context;
        _video = context.QueryInterface<ID3D11VideoContext1>();
        using var videoDevice = device.QueryInterface<ID3D11VideoDevice>();
        _enumerator = videoDevice.CreateVideoProcessorEnumerator(new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational(60, 1), OutputFrameRate = new Rational(60, 1),
            InputWidth = width, InputHeight = height, OutputWidth = outputWidth, OutputHeight = outputHeight,
            Usage = VideoUsage.OptimalSpeed,
        });
        _processor = videoDevice.CreateVideoProcessor(_enumerator, 0);
        _video.VideoProcessorSetStreamAutoProcessingMode(_processor, 0, false);
        // 大きさが奇数のときに、引き伸ばさず端の 1 列を落とす
        _video.VideoProcessorSetStreamSourceRect(_processor, 0, true, new Vortice.RawRect(0, 0, (int)outputWidth, (int)outputHeight));
        _video.VideoProcessorSetStreamColorSpace1(_processor, 0, ColorSpaceType.RgbFullG22NoneP709);
        _video.VideoProcessorSetOutputColorSpace1(_processor, ColorSpaceType.YcbcrStudioG22LeftP709);

        var description = new Texture2DDescription
        {
            Width = width, Height = height, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget,
        };
        _copy = device.CreateTexture2D(description);
        _input = videoDevice.CreateVideoProcessorInputView(_copy, _enumerator,
            new VideoProcessorInputViewDescription { ViewDimension = VideoProcessorInputViewDimension.Texture2D });
        (description.Width, description.Height, description.Format) = (outputWidth, outputHeight, Format.NV12);
        _pool = [.. Enumerable.Range(0, PoolSize).Select(_ =>
        {
            var texture = device.CreateTexture2D(description);
            return (texture, videoDevice.CreateVideoProcessorOutputView(texture, _enumerator,
                new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D }));
        })];
    }

    public void Load(ID3D11Texture2D frame) => _context.CopyResource(_copy, frame);

    public ID3D11Texture2D Convert()
    {
        var (texture, view) = _pool[_next];
        _next = (_next + 1) % PoolSize;
        _video.VideoProcessorBlt(_processor, view, 0, [new VideoProcessorStream { Enable = true, InputSurface = _input }]).CheckError();
        return texture;
    }

    public void Dispose()
    {
        foreach (var (texture, view) in _pool) { view.Dispose(); texture.Dispose(); }
        _input.Dispose();
        _copy.Dispose();
        _processor.Dispose();
        _enumerator.Dispose();
        _video.Dispose();
    }
}
