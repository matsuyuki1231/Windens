using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using Windens.Core;
using Windens.Display;
using Windens.Input;

namespace Windens.App;

/// <summary>仮想モニターのドライバを、公式の配布ページから取得して導入する。</summary>
internal static class DriverInstaller
{
    /// <summary>x64 以外や、サービスを同梱していない開発用ビルドでは、配布ページを案内する。</summary>
    public static bool IsAvailable => RuntimeInformation.OSArchitecture == Architecture.X64 && ElevatedAccess.CanInstall;

    /// <summary>resolution は、分かっていれば Mac の画面の大きさ。本人が取り消した場合は、失敗でも理由は null。</summary>
    public static async Task<(bool Done, string? Error)> InstallAsync((int Width, int Height)? resolution)
    {
        if (MonitorDevice.InstanceId is not null)
            return (false, "ドライバは既に入っていますが、動いていません。デバイス マネージャーの「ディスプレイ アダプター」で「Virtual Display Driver」を有効にするか、Windowsを再起動してください。");

        var folder = Directory.CreateTempSubdirectory("Windens-").FullName;
        var files = new List<FileStream>();
        try
        {
            var package = DriverPackage.Open(await DownloadAsync());
            var settings = resolution is var (w, h) ? DriverSettings.AddResolution(package.Settings, w, h) ?? package.Settings : package.Settings;

            // 管理者としてコピーし終えるまで、差し替えられないよう開いたままにする
            async Task<string> Stage(Stream content, string name)
            {
                files.Add(await ElevatedAccess.StageAsync(content, Path.Combine(folder, name)));
                return files[^1].Name;
            }
            var setup = await Stage(ElevatedAccess.OpenService(), Path.GetFileName(Installation.DriverSetupPath));
            var inf = await Stage(new MemoryStream(package.Inf), DriverPackage.InfName);
            var catalog = await Stage(new MemoryStream(package.Catalog), DriverPackage.CatalogName);
            var library = await Stage(new MemoryStream(package.Library), DriverPackage.LibraryName);
            var config = await Stage(new MemoryStream(settings), DriverPackage.SettingsName);

            var result = await ElevatedAccess.RunElevatedAsync(ElevatedAccess.Script.InstallDriver(
                Installation.DriverSetupName, (setup, Installation.DriverSetupPath), (Installation.MonitorSwitchName, Installation.MonitorSwitchPath), Installation.DriverFolder,
                [(inf, DriverPackage.InfName), (catalog, DriverPackage.CatalogName), (library, DriverPackage.LibraryName)],
                (config, VirtualMonitor.SettingsPath)));
            if (!result.Done) return result;
            for (var i = 0; i < 30; i++)
            {
                if (VirtualMonitor.Name is not null) return (true, null);
                await Task.Delay(500);
            }
            return (false, "ドライバを入れましたが、まだ動いていません。Windowsを再起動してください。");
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            return (false, "ドライバをダウンロードできませんでした。インターネットへの接続を確認してください。");
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return (false, $"ドライバを入れられませんでした。{e.Message}");
        }
        finally
        {
            foreach (var file in files) await file.DisposeAsync();
            try { Directory.Delete(folder, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<byte[]> DownloadAsync()
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(1), MaxResponseContentBufferSize = DriverPackage.MaxSize };
        return await client.GetByteArrayAsync(DriverPackage.Url);
    }
}
