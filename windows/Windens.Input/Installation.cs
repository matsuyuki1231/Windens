using Microsoft.Win32;

namespace Windens.Input;

/// <summary>管理者画面を操作するためのサービスの、名前と置き場所。アプリとサービスの両方から使う。</summary>
public static class Installation
{
    public const string ServiceName = "WindensInput";

    // 一般の権限では書き換えられない場所に置く
    public static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windens");
    public static readonly string AppPath = Path.Combine(Folder, "Windens.exe");
    public static readonly string ServicePath = Path.Combine(Folder, "Windens.Service.exe");

    /// <summary>仮想モニターのドライバを入れるときだけ登録するサービス。実行中の本体と別の名前で置く。</summary>
    public const string DriverSetupName = "WindensDriverSetup";
    public static readonly string DriverSetupPath = Path.Combine(Folder, "Windens.DriverSetup.exe");
    public static readonly string DriverFolder = Path.Combine(Folder, "Driver");
    public static readonly string DriverInfPath = Path.Combine(DriverFolder, "MttVDD.inf");

    /// <summary>仮想モニターを使うときだけ有効にするサービス。使用中は動き続けるので、ほかと別の名前で置く。</summary>
    public const string MonitorSwitchName = "WindensMonitor";
    public static readonly string MonitorSwitchPath = Path.Combine(Folder, "Windens.Monitor.exe");
    public const string EnableMonitor = "on", DisableMonitor = "off", KeepMonitor = "keep";
    public const int DisableCommand = 128, KeepCommand = 129;

    public static bool IsServiceInstalled => IsRegistered(ServiceName);

    /// <summary>Windows の起動時にも動く、今の版のサービスがあるか。</summary>
    public static bool IsMonitorSwitchInstalled => IsRegistered(MonitorSwitchName, automatic: true);

    /// <summary>起動時には動かない、以前の版も含む。</summary>
    public static bool IsAnyMonitorSwitchInstalled => IsRegistered(MonitorSwitchName);

    private static bool IsRegistered(string service, bool automatic = false)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}");
        // 削除待ちの間も項目は残るので、DeleteFlag も見る
        return key is not null && key.GetValue("DeleteFlag") is not 1 && (!automatic || key.GetValue("Start") is 2);
    }

    public static bool IsInstalledApp(string? path) => string.Equals(path, AppPath, StringComparison.OrdinalIgnoreCase);

    public static string PipeName(int session) => $"Windens.Input.{session}";
}
