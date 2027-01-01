using System.ComponentModel;
using System.Diagnostics;
using System.ServiceProcess;
using Windens.Input;

namespace Windens.Service;

/// <summary>管理者権限で実行される導入と削除。終了コードはアプリの ElevatedAccess が解釈する。</summary>
internal static class Installer
{
    private const int CopyFailed = 2, ServiceFailed = 3;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public static int Install(string app)
    {
        try
        {
            StopService();
            Directory.CreateDirectory(Installation.Folder);
            Copy(Environment.ProcessPath!, Installation.ServicePath);
            Copy(app, Installation.AppPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            Log.Write($"導入に失敗しました: {e.Message}");
            return CopyFailed;
        }

        try
        {
            // 空白を含むパスなので、必ず引用符で囲んで登録する
            var path = $"\"{Installation.ServicePath}\"";
            if (Exists()) Sc("config", Installation.ServiceName, "binPath=", path, "start=", "auto", "obj=", "LocalSystem");
            else Sc("create", Installation.ServiceName, "binPath=", path, "start=", "auto", "DisplayName=", "Windens 管理者画面の操作");
            Sc("description", Installation.ServiceName, "ペアリング済みのMacから、管理者の確認画面とロック画面を操作できるようにします。");
            Sc("failure", Installation.ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/60000");
            using var service = new ServiceController(Installation.ServiceName);
            service.Start();
            service.WaitForStatus(ServiceControllerStatus.Running, Timeout);
            return 0;
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or System.ServiceProcess.TimeoutException)
        {
            Log.Write($"サービスを登録できません: {e.Message}");
            return ServiceFailed;
        }
    }

    /// <summary>サービスだけを消す。アプリ本体は Program Files から通常の権限で動き続ける。</summary>
    public static int Uninstall()
    {
        try
        {
            StopService();
            if (Exists()) Sc("delete", Installation.ServiceName);
            return 0;
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or System.ServiceProcess.TimeoutException)
        {
            Log.Write($"サービスを削除できません: {e.Message}");
            return ServiceFailed;
        }
    }

    private static bool Exists() =>
        ServiceController.GetServices().Any(s => s.ServiceName.Equals(Installation.ServiceName, StringComparison.OrdinalIgnoreCase));

    private static void StopService()
    {
        if (!Exists()) return;
        using var service = new ServiceController(Installation.ServiceName);
        if (service.Status == ServiceControllerStatus.Stopped) return;
        if (service.Status != ServiceControllerStatus.StopPending) service.Stop();
        service.WaitForStatus(ServiceControllerStatus.Stopped, Timeout);
    }

    /// <summary>途中で失敗しても壊れたファイルを残さない。ダウンロード元の印は引き継がない。</summary>
    private static void Copy(string source, string destination)
    {
        if (string.Equals(Path.GetFullPath(source), destination, StringComparison.OrdinalIgnoreCase)) return;
        var temporary = destination + ".new";
        using (var input = File.OpenRead(source))
        using (var output = File.Create(temporary))
            input.CopyTo(output);
        for (var attempt = 0; ; attempt++)
        {
            // 停止した直後は、まだファイルが使用中のことがある
            try { File.Move(temporary, destination, true); return; }
            catch (Exception e) when (attempt < 10 && (e is IOException or UnauthorizedAccessException)) { Thread.Sleep(300); }
        }
    }

    private static void Sc(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"), arguments) { CreateNoWindow = true };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("sc.exe を起動できません");
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"sc {arguments[0]} が失敗しました ({process.ExitCode})");
    }
}
