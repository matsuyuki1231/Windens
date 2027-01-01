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

    public static bool IsServiceInstalled
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}");
            // 削除待ちの間も項目は残るので、DeleteFlag も見る
            return key is not null && key.GetValue("DeleteFlag") is not 1;
        }
    }

    public static bool IsInstalledApp(string? path) => string.Equals(path, AppPath, StringComparison.OrdinalIgnoreCase);

    public static string PipeName(int session) => $"Windens.Input.{session}";
}
