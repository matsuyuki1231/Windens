using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading.Channels;
using Windens.Core;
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
            var path = Path.Combine(folder, ResourceName);
            await using var resource = typeof(ElevatedAccess).Assembly.GetManifestResourceStream(ResourceName)!;
            await using (var output = File.Create(path)) await resource.CopyToAsync(output);
            // 管理者として起動するまでの間に差し替えられないよう、開いたまま中身を確かめる
            await using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            resource.Position = 0;
            var expected = await SHA256.HashDataAsync(resource);
            var actual = await SHA256.HashDataAsync(locked);
            if (!expected.AsSpan().SequenceEqual(actual))
                return (false, "ファイルを準備できませんでした。");
            return await RunElevatedAsync(path, $"install \"{Environment.ProcessPath}\"");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (false, e.Message);
        }
        finally
        {
            try { Directory.Delete(folder, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public static Task<(bool Done, string? Error)> UninstallAsync() => RunElevatedAsync(Installation.ServicePath, "uninstall");

    private static async Task<(bool, string?)> RunElevatedAsync(string path, string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(path, arguments) { UseShellExecute = true, Verb = "runas" });
            if (process is null) return (false, "起動できませんでした。");
            await process.WaitForExitAsync();
            return process.ExitCode switch
            {
                0 => (true, null),
                2 => (false, "ファイルをコピーできませんでした。ほかのユーザーがWindensを使用中でないか確認してください。"),
                3 => (false, "サービスを変更できませんでした。Windowsを再起動してからもう一度お試しください。"),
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
