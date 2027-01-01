using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Windens.Core;
using Windens.Input;

namespace Windens.Service;

/// <summary>アプリからパイプで入力を受け取り、今表示されている画面 (UAC やロック画面を含む) に再生する。</summary>
internal static class Agent
{
    public static int Run(int parentId, string user)
    {
        using (var identity = WindowsIdentity.GetCurrent())
            if (!identity.IsSystem) return 1;

        // サービスが異常終了したら道連れに終わる
        Process parent;
        try { parent = Process.GetProcessById(parentId); }
        catch (ArgumentException) { return 1; }
        new Thread(() => { parent.WaitForExit(); Environment.Exit(0); }) { IsBackground = true }.Start();

        // 画面の切り替えはスレッド単位なので、受信から再生までを 1 つのスレッドで行う
        var worker = new Thread(() => Serve(user)) { Priority = ThreadPriority.AboveNormal };
        worker.Start();
        worker.Join();
        return 0;
    }

    private static void Serve(string user)
    {
        using var self = Process.GetCurrentProcess();
        var session = self.SessionId;
        NamedPipeServerStream pipe;
        try { pipe = CreatePipe(session, user); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write($"パイプを作成できません: {e.Message}");
            return; // サービスが起動し直す
        }

        using (pipe)
        using (var sink = new DesktopSink())
        {
            while (true)
            {
                var dispatcher = new InputDispatcher(sink);
                try
                {
                    pipe.WaitForConnection();
                    if (!IsGenuineApp(pipe, session))
                    {
                        Log.Write("正規のアプリではない接続を拒否しました");
                        continue;
                    }
                    Log.Write("アプリが接続しました");
                    pipe.Write(Wire.Encode(FrameType.Pong, [])); // 受け付けたことを伝える
                    while (true) dispatcher.Handle(Wire.ReadFrame(pipe));
                }
                catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException)
                {
                    Log.Write($"接続が終わりました: {e.Message}");
                }
                finally
                {
                    dispatcher.Release();
                    try { pipe.Disconnect(); }
                    catch (Exception e) when (e is IOException or InvalidOperationException) { }
                }
            }
        }
    }

    private static NamedPipeServerStream CreatePipe(int session, string user)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var security = new PipeSecurity();
        security.SetOwner(system); // アプリは所有者を見て、本物のエージェントだと確かめる
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(user), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(Installation.PipeName(session), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.FirstPipeInstance, 4096, 4096, security);
    }

    private static bool IsGenuineApp(NamedPipeServerStream pipe, int session)
    {
        if (!ServiceNative.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var id)) return false;
        if (!ServiceNative.ProcessIdToSessionId(id, out var clientSession) || clientSession != session) return false;
        using var process = ServiceNative.OpenProcess(ServiceNative.ProcessQueryLimitedInformation, false, id);
        if (process.IsInvalid) return false;
        var name = new char[1024];
        var length = name.Length;
        return ServiceNative.QueryFullProcessImageName(process, 0, name, ref length)
            && Installation.IsInstalledApp(new string(name, 0, length));
    }
}

/// <summary>入力のたびに、今表示されているデスクトップへ乗り換えてから再生する。</summary>
internal sealed class DesktopSink : IInputSink, IDisposable
{
    private readonly WindowsInputSink _sink = new();
    private readonly char[] _buffer = new char[256];
    private nint _desktop;
    private string _name = "";

    public void Enter() { Follow(); _sink.Enter(); }
    public void Leave() { Follow(); _sink.Leave(); }
    public void MoveTo(int x, int y) { Follow(); _sink.MoveTo(x, y); }
    public void Button(int button, bool down) { Follow(); _sink.Button(button, down); }
    public void Wheel(int dx, int dy) { Follow(); _sink.Wheel(dx, dy); }
    public void Key(KeyCode key, bool down) { Follow(); _sink.Key(key, down); }

    public void Dispose()
    {
        if (_desktop != 0) ServiceNative.CloseDesktop(_desktop);
    }

    private void Follow()
    {
        var desktop = ServiceNative.OpenInputDesktop(0, false, ServiceNative.MaximumAllowed);
        if (desktop == 0) return; // 切り替わりの最中。次の入力でやり直す
        var name = ServiceNative.GetUserObjectInformation(desktop, ServiceNative.UoiName, _buffer, _buffer.Length * sizeof(char), out var bytes)
            ? new string(_buffer, 0, Math.Max(0, bytes / sizeof(char) - 1)) : "";
        if ((name == _name && _desktop != 0) || !ServiceNative.SetThreadDesktop(desktop))
        {
            ServiceNative.CloseDesktop(desktop);
            return;
        }
        if (_desktop != 0) ServiceNative.CloseDesktop(_desktop);
        (_desktop, _name) = (desktop, name);
    }
}
