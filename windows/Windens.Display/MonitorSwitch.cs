using System.ComponentModel;
using System.Diagnostics;
using System.ServiceProcess;
using Windens.Input;

namespace Windens.Display;

/// <summary>
/// 仮想モニターのデバイスを有効・無効にする。「切断」しただけのモニターは Windows の設定に残るので、使わない間は無効にする。
/// デバイスの操作には管理者の権限が要るため、一般の権限でも起動できるよう登録したサービスに頼む。
/// </summary>
internal static class MonitorSwitch
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>サインアウトするまでの間だけ有効にする。サービスは、外すまで動き続ける。</summary>
    public static bool Use()
    {
        using var self = Process.GetCurrentProcess();
        var session = self.SessionId.ToString();
        return Run(service =>
        {
            if (MonitorDevice.IsTemporary && !MonitorDevice.IsDisabled && service.Status == ServiceControllerStatus.Running) return true;
            service.WaitForStatus(ServiceControllerStatus.Stopped, Timeout); // 直前の切り替えが終わるまで待つ
            service.Start([Installation.EnableMonitor, session]);
            // Start は状態を読み直さないので、Refresh しないと起動前の「停止」が見え、有効になる前に失敗とみなしてしまう
            var clock = Stopwatch.StartNew();
            service.Refresh();
            while (service.Status == ServiceControllerStatus.StartPending && clock.Elapsed < Timeout)
            {
                Thread.Sleep(100);
                service.Refresh();
            }
            return !MonitorDevice.IsDisabled;
        });
    }

    /// <summary>有効にし、再起動しても外さない。</summary>
    public static bool Keep() => Finish(Installation.KeepMonitor, Installation.KeepCommand) && !MonitorDevice.IsDisabled;

    public static bool Disable() => Finish(Installation.DisableMonitor, Installation.DisableCommand) && MonitorDevice.IsDisabled;

    private static bool Finish(string argument, int command) => Run(service =>
    {
        if (MonitorDevice.IsTemporary && service.Status == ServiceControllerStatus.Running) service.ExecuteCommand(command);
        else
        {
            service.WaitForStatus(ServiceControllerStatus.Stopped, Timeout);
            service.Start([argument]);
        }
        service.WaitForStatus(ServiceControllerStatus.Stopped, Timeout);
        return true;
    });

    private static bool Run(Func<ServiceController, bool> action)
    {
        if (!Installation.IsMonitorSwitchInstalled) return false;
        try
        {
            using var service = new ServiceController(Installation.MonitorSwitchName);
            return action(service);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or System.ServiceProcess.TimeoutException) { return false; }
    }
}
