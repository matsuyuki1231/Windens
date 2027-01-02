using System.Runtime.InteropServices;

namespace Windens.Audio;

// Windows の Core Audio (mmdeviceapi.h / audioclient.h) のうち、使うものだけ。メソッドの順番は変えられない

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
internal class DeviceEnumerator;

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDeviceEnumerator
{
    IDeviceCollection EnumAudioEndpoints(int flow, uint states);
    [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IDevice? device);
    [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IDevice? device);
}

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDeviceCollection
{
    uint GetCount();
    IDevice Item(uint index);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDevice
{
    [return: MarshalAs(UnmanagedType.IUnknown)] object Activate(in Guid type, uint context, nint parameters);
    IPropertyStore OpenPropertyStore(uint access);
    [return: MarshalAs(UnmanagedType.LPWStr)] string GetId();
    uint GetState();
}

[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPropertyStore
{
    uint GetCount();
    PropertyKey GetAt(uint index);
    void GetValue(in PropertyKey key, out PropertyValue value);
    void SetValue(in PropertyKey key, in PropertyValue value);
    void Commit();
}

[ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    void Initialize(int shareMode, uint flags, long bufferDuration, long period, in WaveFormat format, nint session);
    uint GetBufferSize();
    long GetStreamLatency();
    uint GetCurrentPadding();
    [PreserveSig] int IsFormatSupported(int shareMode, in WaveFormat format, out nint closest);
    nint GetMixFormat();
    void GetDevicePeriod(out long normal, out long minimum);
    void Start();
    void Stop();
    void Reset();
    void SetEventHandle(nint handle);
    [return: MarshalAs(UnmanagedType.IUnknown)] object GetService(in Guid type);
}

[ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClient
{
    [PreserveSig] int GetBuffer(out nint data, out uint frames, out uint flags, out ulong position, out ulong time);
    void ReleaseBuffer(uint frames);
    uint GetNextPacketSize();
}

[ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioRenderClient
{
    nint GetBuffer(uint frames);
    void ReleaseBuffer(uint frames, uint flags);
}

[StructLayout(LayoutKind.Sequential, Pack = 2)]
internal struct WaveFormat
{
    public ushort Tag, Channels;
    public uint SampleRate, BytesPerSecond;
    public ushort FrameSize, BitsPerSample, ExtraSize;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct PropertyKey(string category, uint id)
{
    public readonly Guid Category = new(category);
    public readonly uint Id = id;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PropertyValue
{
    public const ushort String = 31; // VT_LPWSTR
    public ushort Type;
    private readonly ushort _reserved1, _reserved2, _reserved3;
    public nint Pointer;
    private readonly nint _rest;

    [DllImport("ole32.dll", EntryPoint = "PropVariantClear")]
    public static extern int Clear(ref PropertyValue value);
}
