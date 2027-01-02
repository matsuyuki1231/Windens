using System.ComponentModel;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using Windens.Input;

namespace Windens.Service;

/// <summary>
/// 仮想モニターのデバイスを作り、導入済みのドライバを割り当てる。Windows の標準コマンドではデバイスを作れないため、
/// 一度だけ起動するサービスとして行う。管理者として直接起動すると、利用者の環境変数を通じて .NET に別のコードを
/// 読み込ませられるが、サービスならその影響を受けない。
/// </summary>
internal sealed class DriverSetup : ServiceBase
{
    private const string HardwareId = MonitorDevice.HardwareId;
    private static readonly Guid DisplayClass = new("4d36e968-e325-11ce-bfc1-08002be10318");

    private const uint GenerateId = 1, HardwareIdProperty = 1, RegisterDevice = 0x19, RemoveDevice = 0x05, NonInteractive = 4;
    private const uint ChangeProperty = 0x12, StateEnable = 1, StateDisable = 2, ScopeGlobal = 1;

    public DriverSetup() => ServiceName = Installation.DriverSetupName;

    /// <summary>失敗を net start に伝えるため、起動処理の中で終わらせる。</summary>
    protected override void OnStart(string[] args)
    {
        RequestAdditionalTime(TimeSpan.FromMinutes(2));
        try
        {
            Install();
            Log.Write("仮想モニターのドライバを導入しました");
        }
        catch (Exception e)
        {
            Log.Write($"仮想モニターのドライバを導入できません: {e.Message}");
            throw;
        }
    }

    private static void Install()
    {
        if (MonitorDevice.InstanceId is not null) { Update(); return; }
        var category = DisplayClass;
        var set = SetupDiCreateDeviceInfoList(ref category, 0);
        if (set == -1) throw new Win32Exception();
        try
        {
            var device = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
            Check(SetupDiCreateDeviceInfo(set, "Display", ref category, null, 0, GenerateId, ref device));
            var ids = Encoding.Unicode.GetBytes(HardwareId + "\0\0");
            Check(SetupDiSetDeviceRegistryProperty(set, ref device, HardwareIdProperty, ids, (uint)ids.Length));
            Check(SetupDiCallClassInstaller(RegisterDevice, set, ref device));
            try { Update(); }
            catch
            {
                SetupDiCallClassInstaller(RemoveDevice, set, ref device); // 動かないデバイスを残さない
                throw;
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    private static void Update() =>
        Check(UpdateDriverForPlugAndPlayDevices(0, HardwareId, Installation.DriverInfPath, NonInteractive, out _));

    /// <summary>再起動しても保たれるよう、全体の設定として変える。</summary>
    public static void SetEnabled(bool enabled)
    {
        var id = MonitorDevice.InstanceId ?? throw new InvalidOperationException("デバイスがありません");
        if (MonitorDevice.IsDisabled == !enabled) return;
        var set = SetupDiCreateDeviceInfoList(0, 0);
        if (set == -1) throw new Win32Exception();
        try
        {
            var device = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
            Check(SetupDiOpenDeviceInfo(set, id, 0, 0, ref device));
            var change = new PropertyChange
            {
                HeaderSize = 2 * sizeof(uint), Function = ChangeProperty, State = enabled ? StateEnable : StateDisable, Scope = ScopeGlobal,
            };
            Check(SetupDiSetClassInstallParams(set, ref device, ref change, (uint)Marshal.SizeOf<PropertyChange>()));
            Check(SetupDiCallClassInstaller(ChangeProperty, set, ref device));
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    private static void Check(bool succeeded)
    {
        if (!succeeded) throw new Win32Exception();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo { public int Size; public Guid Class; public uint Instance; public nint Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyChange { public uint HeaderSize, Function, State, Scope, Profile; }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern nint SetupDiCreateDeviceInfoList(ref Guid category, nint window);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern nint SetupDiCreateDeviceInfoList(nint category, nint window);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiOpenDeviceInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiOpenDeviceInfo(nint set, string id, nint window, uint flags, ref DeviceInfo device);

    [DllImport("setupapi.dll", SetLastError = true, EntryPoint = "SetupDiSetClassInstallParamsW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiSetClassInstallParams(nint set, ref DeviceInfo device, ref PropertyChange change, uint size);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiCreateDeviceInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCreateDeviceInfo(nint set, string name, ref Guid category, string? description, nint window, uint flags, ref DeviceInfo device);

    [DllImport("setupapi.dll", SetLastError = true, EntryPoint = "SetupDiSetDeviceRegistryPropertyW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiSetDeviceRegistryProperty(nint set, ref DeviceInfo device, uint property, byte[] value, uint size);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCallClassInstaller(uint function, nint set, ref DeviceInfo device);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(nint set);

    [DllImport("newdev.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "UpdateDriverForPlugAndPlayDevicesW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateDriverForPlugAndPlayDevices(nint window, string hardwareId, string inf, uint flags, [MarshalAs(UnmanagedType.Bool)] out bool needsRestart);
}
