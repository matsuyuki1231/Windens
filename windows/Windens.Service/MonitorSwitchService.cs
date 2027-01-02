using System.ServiceProcess;
using Microsoft.Win32;
using Windens.Input;

namespace Windens.Service;

/// <summary>
/// 仮想モニターのデバイスを有効か無効にする。つないだまま再起動すると、サインインの画面が見えないモニターに出ることがあるので、
/// 使っている間は動き続け、サインアウトしたら無効にする。電源が切れた場合などに備え、Windows の起動時にも確かめる。
/// 高速スタートアップではサービスが起動し直されないので、起動時の確認だけでは足りない。
/// サインインしている人なら誰でも起動できるので、決まった操作以外は受け付けない。
/// </summary>
internal sealed class MonitorSwitchService : ServiceBase
{
    private readonly ManualResetEvent _done = new(false);
    private readonly AutoResetEvent _wake = new(false);
    private readonly Lock _lock = new();

    public MonitorSwitchService()
    {
        ServiceName = Installation.MonitorSwitchName;
        CanHandleSessionChangeEvent = true;
        CanShutdown = true;
    }

    protected override void OnStart(string[] args)
    {
        RequestAdditionalTime(TimeSpan.FromSeconds(20));
        uint? user = null;
        switch (args)
        {
            case [Installation.EnableMonitor, var text] when uint.TryParse(text, out var session):
                Change(enabled: true, temporary: true);
                user = session;
                break;
            case [Installation.KeepMonitor]: Change(enabled: true, temporary: false); break;
            case [Installation.DisableMonitor]: Change(enabled: false, temporary: false); break;
            case []: // Windows の起動時
                if (MonitorDevice.IsTemporary) Change(enabled: false, temporary: false);
                break;
            default: throw new ArgumentException("操作が正しくありません");
        }
        new Thread(() => Watch(user)) { IsBackground = true }.Start();
    }

    protected override void OnCustomCommand(int command)
    {
        switch (command)
        {
            case Installation.DisableCommand: Finish(enabled: false); break;
            case Installation.KeepCommand: Finish(enabled: true); break;
        }
    }

    protected override void OnSessionChange(SessionChangeDescription change) => _wake.Set();
    protected override void OnStop() => _done.Set();

    protected override void OnShutdown()
    {
        if (MonitorDevice.IsTemporary) Finish(enabled: false);
    }

    private void Watch(uint? user)
    {
        Thread.Sleep(300); // 起動の完了が Windows に伝わってから止める
        if (user is { } session)
        {
            while (WaitHandle.WaitAny([_done, _wake], TimeSpan.FromSeconds(2)) != 0)
            {
                if (IsSignedIn(session)) continue;
                try { Change(enabled: false, temporary: false, onlyTemporary: true); break; }
                catch (Exception) { } // 記録済み。次の回でやり直す
            }
        }
        Stop();
    }

    private void Finish(bool enabled)
    {
        try { Change(enabled, temporary: false); }
        catch (Exception) { return; } // 記録済み。無効にできていなければ見張りを続ける
        _done.Set();
    }

    /// <summary>ロック中や、ほかの人に切り替えている間も true。</summary>
    private static bool IsSignedIn(uint session)
    {
        if (!ServiceNative.WTSQueryUserToken(session, out var token)) return false;
        token.Dispose();
        return true;
    }

    /// <summary>temporary は、サインアウトか再起動で無効に戻すという印。</summary>
    private void Change(bool enabled, bool temporary, bool onlyTemporary = false)
    {
        lock (_lock)
        {
            if (onlyTemporary && !MonitorDevice.IsTemporary) return; // 先に別の操作が済んでいる
            try
            {
                // 途中で電源が切れても次の起動で外せるよう、印は有効にする前に付け、無効にした後に消す
                if (temporary) Mark(true);
                DriverSetup.SetEnabled(enabled);
                if (!temporary) Mark(false);
            }
            catch (Exception e)
            {
                Log.Write($"仮想モニターを切り替えられません: {e.Message}");
                throw;
            }
        }
    }

    private static void Mark(bool temporary)
    {
        using var key = Registry.LocalMachine.CreateSubKey(MonitorDevice.StateKey);
        key.SetValue(MonitorDevice.TemporaryValue, temporary ? 1 : 0);
        key.Flush();
    }
}
