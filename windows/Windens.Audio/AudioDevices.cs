using System.Runtime.InteropServices;

namespace Windens.Audio;

/// <summary>Windows の音声の出力先。Label はサウンド設定で変えられる名前、Driver はドライバが付けた名前。</summary>
public sealed record AudioDevice(string Id, string Label, string Driver)
{
    /// <summary>VB-CABLE の出力先か。名前を変えた後も Driver で見分けられる。</summary>
    public bool IsCable => Driver.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase);
    /// <summary>VB-CABLE、Hi-Fi CABLE、CABLE A など。</summary>
    public bool IsVirtualCable => Driver.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase)
        && Driver.Contains("Cable", StringComparison.OrdinalIgnoreCase);
    public string Name => Driver.Length == 0 || Label.Contains(Driver, StringComparison.Ordinal) ? Label : $"{Label} ({Driver})";
}

public static class AudioDevices
{
    public const string PreferredName = "Windens", MicrophoneName = "Windens マイク";
    private const int Render = 0, Capture = 1, Multimedia = 1;
    private const uint Active = 1, ReadAccess = 0, ReadWriteAccess = 2;
    private static readonly PropertyKey LabelKey = new("a45c254e-df1c-4efd-8020-67d146a850e0", 2);
    private static readonly PropertyKey DriverKey = new("026e516e-b814-414b-83cd-856d6fef4822", 2);

    /// <summary>使える出力先。Windows の音声サービスが止まっている場合などは空。</summary>
    public static IReadOnlyList<AudioDevice> All() => List(Render);

    /// <summary>ケーブルの出口。アプリがマイクとして選ぶ方。</summary>
    public static AudioDevice? OutletOf(AudioDevice cable) =>
        List(Capture).Where(d => d.Driver == cable.Driver).OrderBy(d => d.Label.Contains("16")).FirstOrDefault();

    private static IReadOnlyList<AudioDevice> List(int flow)
    {
        try
        {
            var found = Enumerator().EnumAudioEndpoints(flow, Active);
            return [.. Enumerable.Range(0, (int)found.GetCount()).Select(i => Describe(found.Item((uint)i)))];
        }
        catch (Exception e) when (IsAudioError(e)) { return []; }
    }

    /// <summary>Windows の音が今出る先。</summary>
    public static string? DefaultId()
    {
        try { return Enumerator().GetDefaultAudioEndpoint(Render, Multimedia, out var device) >= 0 ? device?.GetId() : null; }
        catch (Exception e) when (IsAudioError(e)) { return null; }
    }

    /// <summary>VB-CABLE の出力先。新しい版には 16 チャンネル用もあるので、通常の方を選ぶ。</summary>
    public static AudioDevice? Cable(IEnumerable<AudioDevice> devices) => devices.Where(d => d.IsCable)
        .OrderByDescending(d => d.Label == PreferredName).ThenBy(d => d.Label.Contains("16")).FirstOrDefault();

    /// <summary>サウンド設定に出る名前を、Windens のものと分かるように変える。管理者の権限が要る。</summary>
    public static void Rename(string id)
    {
        var label = id.StartsWith("{0.0.1.", StringComparison.Ordinal) ? MicrophoneName : PreferredName;
        Marshal.ThrowExceptionForHR(Enumerator().GetDevice(id, out var device));
        var store = device!.OpenPropertyStore(ReadWriteAccess);
        var value = new PropertyValue { Type = PropertyValue.String, Pointer = Marshal.StringToCoTaskMemUni(label) };
        try
        {
            store.SetValue(LabelKey, value);
            store.Commit();
        }
        finally { PropertyValue.Clear(ref value); }
    }

    internal static IDevice? Find(string id) => Enumerator().GetDevice(id, out var device) >= 0 ? device : null;

    internal static bool IsAudioError(Exception e) =>
        e is COMException or UnauthorizedAccessException or InvalidCastException or ArgumentException or NotImplementedException or IOException;

    private static IDeviceEnumerator Enumerator() => (IDeviceEnumerator)new DeviceEnumerator();

    private static AudioDevice Describe(IDevice device)
    {
        var store = device.OpenPropertyStore(ReadAccess);
        string Read(in PropertyKey key)
        {
            store.GetValue(key, out var value);
            try { return value.Type == PropertyValue.String ? Marshal.PtrToStringUni(value.Pointer) ?? "" : ""; }
            finally { PropertyValue.Clear(ref value); }
        }
        return new AudioDevice(device.GetId(), Read(LabelKey), Read(DriverKey));
    }
}
