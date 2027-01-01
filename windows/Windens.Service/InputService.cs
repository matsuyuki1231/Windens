using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32.SafeHandles;
using Windens.Input;

namespace Windens.Service;

/// <summary>
/// サービスは画面に触れられないため、PC の前で使われているセッションに、入力を再生するエージェントを起動する。
/// サインインしている人がいない間は何も起動しない。
/// </summary>
internal sealed class InputService : ServiceBase
{
    private sealed record Target(uint Session, string User);

    private readonly ManualResetEvent _stop = new(false);
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _thread;

    public InputService()
    {
        ServiceName = Installation.ServiceName;
        CanHandleSessionChangeEvent = true;
    }

    protected override void OnStart(string[] args)
    {
        _thread = new Thread(Supervise) { IsBackground = true };
        _thread.Start();
    }

    protected override void OnStop()
    {
        _stop.Set();
        _thread?.Join(TimeSpan.FromSeconds(5));
    }

    protected override void OnSessionChange(SessionChangeDescription change) => _wake.Set();

    private void Supervise()
    {
        Log.Write("サービスを開始しました");
        SafeProcessHandle? agent = null;
        Target? current = null;
        string? lastError = null;
        do
        {
            try
            {
                var target = FindTarget();
                var alive = agent is not null && ServiceNative.WaitForSingleObject(agent, 0) != 0;
                if (!alive || target != current)
                {
                    Stop(ref agent);
                    current = target;
                    if (target is not null)
                    {
                        agent = Launch(target);
                        Log.Write($"セッション {target.Session} でエージェントを起動しました");
                    }
                }
                lastError = null;
            }
            catch (Exception e)
            {
                if (e.Message != lastError) Log.Write($"エージェントを起動できません: {lastError = e.Message}");
            }
        }
        while (WaitHandle.WaitAny([_stop, _wake], TimeSpan.FromSeconds(2)) != 0);
        Stop(ref agent);
        Log.Write("サービスを停止しました");
    }

    private static Target? FindTarget()
    {
        var session = ServiceNative.WTSGetActiveConsoleSessionId();
        if (session == ServiceNative.NoSession || !ServiceNative.WTSQueryUserToken(session, out var token)) return null;
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            return identity.User is { } user ? new Target(session, user.Value) : null;
    }

    private static SafeProcessHandle Launch(Target target)
    {
        // 自分 (SYSTEM) のトークンの複製を、対象のセッションに付け替えて使う
        Check(ServiceNative.OpenProcessToken(ServiceNative.GetCurrentProcess(), ServiceNative.TokenAccess, out var own));
        using var _ = own;
        Check(ServiceNative.DuplicateTokenEx(own, ServiceNative.TokenAccess, 0, ServiceNative.SecurityImpersonation,
            ServiceNative.TokenPrimary, out var token));
        using var __ = token;
        var session = target.Session;
        Check(ServiceNative.SetTokenInformation(token, ServiceNative.TokenSessionId, ref session, sizeof(uint)));

        var startup = new ServiceNative.StartupInfo { Size = Marshal.SizeOf<ServiceNative.StartupInfo>(), Desktop = @"winsta0\default" };
        var command = $"\"{Installation.ServicePath}\" agent {Environment.ProcessId} {target.User}\0".ToCharArray();
        Check(ServiceNative.CreateProcessAsUser(token, Installation.ServicePath, command, 0, 0, false,
            ServiceNative.CreateNoWindow, 0, Installation.Folder, ref startup, out var process));
        ServiceNative.CloseHandle(process.Thread);
        return new SafeProcessHandle(process.Process, true);
    }

    private static void Stop(ref SafeProcessHandle? agent)
    {
        if (agent is null) return;
        ServiceNative.TerminateProcess(agent, 0);
        ServiceNative.WaitForSingleObject(agent, 2000);
        agent.Dispose();
        agent = null;
    }

    private static void Check(bool succeeded)
    {
        if (!succeeded) throw new Win32Exception();
    }
}
