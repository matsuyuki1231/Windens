using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading.Channels;
using Windens.Audio;
using Windens.Core;
using Windens.Display;
using Windens.Input;

namespace Windens.App;

internal enum ElevatedState { Disabled, Starting, Ready, NeedsUpdate }

/// <summary>管理者画面を操作するためのサービスの導入と、サービスへの接続を受け持つ。</summary>
internal sealed class ElevatedAccess(ElevatedRouter router) : IDisposable
{
    private const string ResourceName = "Windens.Service.exe";
    private readonly CancellationTokenSource _stop = new();
    private volatile bool _connected;

    public event Action? Changed;

    public static bool RunsFromInstallation => Installation.IsInstalledApp(Environment.ProcessPath);

    /// <summary>サービスを同梱していない開発用ビルドでは false。</summary>
    public static bool CanInstall => typeof(ElevatedAccess).Assembly.GetManifestResourceInfo(ResourceName) is not null;

    internal static Stream OpenService() => typeof(ElevatedAccess).Assembly.GetManifestResourceStream(ResourceName)!;

    public ElevatedState State =>
        !Installation.IsServiceInstalled ? ElevatedState.Disabled
        : !RunsFromInstallation ? ElevatedState.NeedsUpdate
        : _connected ? ElevatedState.Ready : ElevatedState.Starting;

    public void Start() => _ = Task.Run(ConnectLoopAsync);
    public void Dispose() => _stop.Cancel();

    /// <summary>導入済みの場所に同じ版があるか。あればそちらを起動すればよい。</summary>
    public static bool SameVersionIsInstalled()
    {
        try
        {
            if (!Installation.IsServiceInstalled || !File.Exists(Installation.AppPath)) return false;
            using var own = File.OpenRead(Environment.ProcessPath!);
            using var installed = File.OpenRead(Installation.AppPath);
            return own.Length == installed.Length && SHA256.HashData(own).AsSpan().SequenceEqual(SHA256.HashData(installed));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>失敗したら理由を返す。成功または本人が取り消した場合は null。</summary>
    public static async Task<(bool Done, string? Error)> InstallAsync()
    {
        var folder = Directory.CreateTempSubdirectory("Windens-").FullName;
        try
        {
            // 管理者としてコピーし終えるまでに差し替えられないよう、どちらも開いたままにする
            await using var service = await StageAsync(
                OpenService(), Path.Combine(folder, ResourceName));
            var files = new List<(string, string)> { (service.Name, Path.GetFileName(Installation.ServicePath)) };
            if (RunsFromInstallation) return await RunElevatedAsync(Script.Install([.. files]));

            // ダウンロード元の印を引き継がないよう、中身だけを写したものを渡す
            await using var app = await StageAsync(File.OpenRead(Environment.ProcessPath!), Path.Combine(folder, "Windens.exe"));
            files.Add((app.Name, Path.GetFileName(Installation.AppPath)));
            return await RunElevatedAsync(Script.Install([.. files]));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (false, e.Message);
        }
        finally
        {
            try { Directory.Delete(folder, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public static Task<(bool Done, string? Error)> UninstallAsync() => RunElevatedAsync(Script.Uninstall());

    /// <summary>仮想モニターのドライバに、Mac の画面に合う解像度を加える。</summary>
    public static async Task<(bool Done, string? Error)> AddResolutionAsync(int width, int height)
    {
        var folder = Directory.CreateTempSubdirectory("Windens-").FullName;
        try
        {
            var path = VirtualMonitor.SettingsPath;
            if (MonitorDevice.InstanceId is not { } device) return (false, "仮想モニターのドライバが見つかりませんでした。");
            // 既に書かれていても、ドライバがまだ読み込んでいないことがあるので、読み込み直しは必ず行う
            var current = await File.ReadAllBytesAsync(path);
            var content = DriverSettings.AddResolution(current, width, height) ?? current;
            await using var file = await StageAsync(new MemoryStream(content), Path.Combine(folder, "settings.xml"));
            return await RunElevatedAsync(Script.UpdateDriver(file.Name, path, MonitorDevice.IsDisabled ? null : device));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Xml.XmlException)
        {
            return (false, $"ドライバの設定を変更できませんでした。{e.Message}");
        }
        finally
        {
            try { Directory.Delete(folder, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>使わない間は、仮想モニターが Windows の設定に出ないようにする。</summary>
    public static async Task<(bool Done, string? Error)> InstallMonitorSwitchAsync()
    {
        var folder = Directory.CreateTempSubdirectory("Windens-").FullName;
        try
        {
            await using var setup = await StageAsync(OpenService(), Path.Combine(folder, Path.GetFileName(Installation.MonitorSwitchPath)));
            return await RunElevatedAsync(Script.InstallMonitorSwitch(Installation.MonitorSwitchName, (setup.Name, Installation.MonitorSwitchPath)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return (false, e.Message); }
        finally
        {
            try { Directory.Delete(folder, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>サウンド設定に出る名前を Windens に変える。</summary>
    public static async Task<(bool Done, string? Error)> NameAudioDeviceAsync(string deviceId)
    {
        const string manual = "名前を変えられませんでした。Windowsの「設定 > システム > サウンド」で機器を開くと、名前を変更できます。このままの名前でも使えます。";
        if (!CanInstall) return (false, manual);
        var folder = Directory.CreateTempSubdirectory("Windens-").FullName;
        try
        {
            await using var setup = await StageAsync(OpenService(), Path.Combine(folder, Path.GetFileName(Installation.DriverSetupPath)));
            var (done, error) = await RunElevatedAsync(Script.NameAudioDevice(
                Installation.DriverSetupName, (setup.Name, Installation.DriverSetupPath), deviceId));
            return (done, error is null ? null : manual);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return (false, manual); }
        finally
        {
            try { Directory.Delete(folder, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static InstallScript Script => new(Environment.SystemDirectory, Installation.Folder, Installation.ServiceName);

    /// <summary>path に写し、書き換えも削除もできない状態で開いて、中身が同じことを確かめてから返す。</summary>
    internal static async Task<FileStream> StageAsync(Stream source, string path)
    {
        await using var _ = source;
        await using (var output = File.Create(path)) await source.CopyToAsync(output);
        var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        source.Position = 0;
        var (expected, actual) = (await SHA256.HashDataAsync(source), await SHA256.HashDataAsync(locked));
        if (expected.AsSpan().SequenceEqual(actual)) return locked;
        await locked.DisposeAsync();
        throw new IOException("ファイルを準備できませんでした。");
    }

    internal static async Task<(bool Done, string? Error)> RunElevatedAsync(string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), arguments)
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (process is null) return (false, "起動できませんでした。");
            await process.WaitForExitAsync();
            return process.ExitCode switch
            {
                0 => (true, null),
                InstallScript.CopyFailed => (false, "ファイルをコピーできませんでした。ほかのユーザーがWindensを使用中でないか確認してください。"),
                InstallScript.ServiceFailed => (false, "サービスを変更できませんでした。Windowsを再起動してからもう一度お試しください。"),
                InstallScript.DriverFailed => (false, "ドライバを読み込み直せませんでした。Windowsを再起動すると反映されます。"),
                InstallScript.PublisherRejected => (false, "ドライバを入れませんでした。発行元の確認画面が出たら「インストール」を選んでください。"),
                InstallScript.DeviceFailed => (false, $"仮想モニターを作成できませんでした。記録は {Path.Combine(Installation.Folder, "service.log")} にあります。"),
                var code => (false, $"失敗しました ({code})。"),
            };
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { return (false, null); } // UAC で「いいえ」
        catch (Win32Exception e) { return (false, e.Message); }
    }

    private async Task ConnectLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                if (RunsFromInstallation && Installation.IsServiceInstalled) await RunConnectionAsync(_stop.Token);
            }
            catch (Exception e) when (e is IOException or System.TimeoutException or UnauthorizedAccessException
                or OperationCanceledException or InvalidOperationException) { }
            try { await Task.Delay(1000, _stop.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task RunConnectionAsync(CancellationToken stop)
    {
        using var self = Process.GetCurrentProcess();
        await using var pipe = new NamedPipeClientStream(".", Installation.PipeName(self.SessionId), PipeAccessRights.ReadWrite,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
        await pipe.ConnectAsync(1000, stop);
        // 同じ名前のパイプを用意した別のプログラムに、キー入力を渡さないようにする
        if (pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner
            || !owner.IsWellKnown(WellKnownSidType.LocalSystemSid)) return;

        using var closed = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using (var greeting = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            greeting.CancelAfter(3000);
            await Wire.ReadFrameAsync(pipe, greeting.Token);
        }

        // 相手が固まってもネットワーク側を止めないよう、送信は別に行う
        var queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(2000) { SingleReader = true });
        var watch = WatchAsync(pipe, closed);
        try
        {
            router.Attach(frame => { if (!queue.Writer.TryWrite(frame)) closed.Cancel(); });
            SetConnected(true);
            await foreach (var frame in queue.Reader.ReadAllAsync(closed.Token)) await pipe.WriteAsync(frame, closed.Token);
        }
        finally
        {
            router.Detach();
            SetConnected(false);
            await closed.CancelAsync();
            await watch;
        }
    }

    /// <summary>入力がない間でも、相手の終了に気付けるようにする。</summary>
    private static async Task WatchAsync(NamedPipeClientStream pipe, CancellationTokenSource closed)
    {
        try { while (await pipe.ReadAsync(new byte[64], closed.Token) > 0) { } }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        await closed.CancelAsync();
    }

    private void SetConnected(bool value)
    {
        _connected = value;
        Changed?.Invoke();
    }
}
