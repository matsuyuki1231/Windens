using System.Text.RegularExpressions;

namespace Windens.Core;

/// <summary>Windows が音声の出力先 (0.0.0) とマイク (0.0.1) に付ける識別子。</summary>
public static partial class AudioDeviceId
{
    /// <summary>管理者として実行するコマンドに入れるので、決まった形以外は受け付けない。</summary>
    public static bool IsValid(string id) => Pattern().IsMatch(id);

    [GeneratedRegex(@"\A\{0\.0\.[01]\.00000000\}\.\{[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}\}\z")]
    private static partial Regex Pattern();
}

/// <summary>
/// 管理者として実行する cmd.exe の引数を作る。一般の権限で書き込める場所にあるプログラムを管理者として起動すると、
/// 隣に置かれた DLL や環境変数を通じて権限を奪われるおそれがあるため、System32 の標準コマンドだけで導入する。
/// </summary>
public sealed record InstallScript(string System32, string Folder, string ServiceName)
{
    public const int CopyFailed = 2, ServiceFailed = 3, DriverFailed = 4, PublisherRejected = 5, DeviceFailed = 6;

    private string Service => $"\"{ServiceName}\"";

    /// <summary>files は (コピー元, Folder の中での名前)。最初のものをサービスとして登録する。</summary>
    public string Install(params (string Source, string Name)[] files)
    {
        var binPath = $"binPath= \"\\\"{Folder}\\{files[0].Name}\\\"\" start= auto";
        return Arguments(
        [
            StopService,
            $"mkdir \"{Folder}\" >nul 2>&1", // 既にあれば失敗するが、作れなければ次のコピーで分かる
            .. files.Select(Copy),
            $"({Sc} query {Service} >nul 2>&1 && {Sc} config {Service} {binPath} obj= LocalSystem"
                + $" || {Sc} create {Service} {binPath} DisplayName= \"Windens 管理者画面の操作\") || exit {ServiceFailed}",
            $"{Sc} description {Service} \"ペアリング済みのMacから、管理者の確認画面とロック画面を操作できるようにします。\" || exit {ServiceFailed}",
            $"{Sc} failure {Service} reset= 86400 actions= restart/5000/restart/5000/restart/60000 || exit {ServiceFailed}",
            $"{Net} start {Service} || exit {ServiceFailed}",
            "exit 0",
        ]);
    }

    /// <summary>サービスだけを消す。アプリ本体は Program Files から通常の権限で動き続ける。</summary>
    public string Uninstall() => Arguments(
    [
        $"{Sc} query {Service} >nul 2>&1 || exit 0",
        StopService,
        $"{Sc} delete {Service} || exit {ServiceFailed}",
        "exit 0",
    ]);

    /// <summary>仮想モニターのドライバの設定を置き換え、読み込み直させる。無効の間は、次に有効にしたときに読み込まれるので instanceId は要らない。</summary>
    public string UpdateDriver(string source, string settingsPath, string? instanceId) => Arguments(
    [
        CopyTo(source, settingsPath),
        .. instanceId is null ? [] : (string[])[$"\"{System32}\\pnputil.exe\" /restart-device \"{instanceId}\" || exit {DriverFailed}"],
        "exit 0",
    ]);

    /// <summary>仮想モニターのデバイスを、使うときだけ有効にするサービスを登録する。</summary>
    public string InstallMonitorSwitch(string switchName, (string Source, string Path) setup) => Arguments(
    [
        $"mkdir \"{Folder}\" >nul 2>&1",
        $"{Net} stop \"{switchName}\" >nul 2>&1",
        CopyTo(setup.Source, setup.Path),
        .. RegisterMonitorSwitch(switchName, setup.Path),
        "exit 0",
    ]);

    // 最後の 1 組は、サインインしている人 (IU) に、状態の確認と、起動 (RP)、決まった操作の依頼 (CR) だけを許す。設定の変更や停止は許さない
    private string[] RegisterMonitorSwitch(string service, string path)
    {
        var name = $"\"{service}\"";
        var binPath = $"binPath= \"\\\"{path}\\\" monitor-switch\" start= auto obj= LocalSystem";
        return
        [
            $"({Sc} query {name} >nul 2>&1 && {Sc} config {name} {binPath} || {Sc} create {name} {binPath} DisplayName= \"Windens 仮想モニターの切り替え\") || exit {ServiceFailed}",
            $"{Sc} sdset {name} \"D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWRPLOCRRC;;;IU)\" || exit {ServiceFailed}",
        ];
    }

    /// <summary>
    /// 仮想モニターのドライバを入れる。発行元を信頼するかは、pnputil が出す Windows の確認画面で本人が決める。
    /// デバイスの作成だけは標準コマンドでできないので、setup を一時的なサービスとして動かす。既にある設定ファイルは残す。
    /// </summary>
    public string InstallDriver(string setupName, (string Source, string Path) setup, (string Name, string Path) monitorSwitch, string driverFolder,
        (string Source, string Name)[] driver, (string Source, string Path) settings)
    {
        var settingsFolder = settings.Path[..settings.Path.LastIndexOf('\\')];
        return Arguments(
        [
            $"mkdir \"{driverFolder}\" >nul 2>&1", // 親のフォルダも作られる
            CopyTo(setup.Source, setup.Path),
            .. driver.Select(f => CopyTo(f.Source, $"{driverFolder}\\{f.Name}")),
            $"(if not exist \"{settings.Path}\" (mkdir \"{settingsFolder}\" >nul 2>&1 & copy /b /y \"{settings.Source}\" \"{settings.Path}\" || exit {CopyFailed}))",
            $"\"{System32}\\pnputil.exe\" /add-driver \"{driverFolder}\\{driver[0].Name}\" || exit {PublisherRejected}",
            .. RunOnce(setupName, setup.Path, "driver-setup", "Windens ドライバの導入"),
            $"{Net} stop \"{monitorSwitch.Name}\" >nul 2>&1",
            CopyTo(setup.Source, monitorSwitch.Path),
            .. RegisterMonitorSwitch(monitorSwitch.Name, monitorSwitch.Path),
            "exit 0",
        ]);
    }

    /// <summary>音声の出力先やマイクの名前を変える。標準コマンドではできないので、setup を一時的なサービスとして動かす。</summary>
    public string NameAudioDevice(string setupName, (string Source, string Path) setup, string deviceId)
    {
        if (!AudioDeviceId.IsValid(deviceId)) throw new ArgumentException("出力先を特定できませんでした。");
        return Arguments(
        [
            $"mkdir \"{Folder}\" >nul 2>&1",
            CopyTo(setup.Source, setup.Path),
            .. RunOnce(setupName, setup.Path, $"audio-name {deviceId}", "Windens 音声機器の名前の変更"),
            "exit 0",
        ]);
    }

    /// <summary>path を SYSTEM のサービスとして一度だけ動かし、登録を消す。</summary>
    private string[] RunOnce(string service, string path, string arguments, string title)
    {
        var name = $"\"{service}\"";
        return
        [
            $"{Sc} delete {name} >nul 2>&1", // 前回の途中で電源が切れた場合など
            $"{Sc} create {name} binPath= \"\\\"{path}\\\" {arguments}\" start= demand obj= LocalSystem DisplayName= \"{title}\" || exit {ServiceFailed}",
            $"{Net} start {name} || ({Sc} delete {name} & exit {DeviceFailed})",
            $"{Net} stop {name} >nul 2>&1",
            $"{Sc} delete {name} >nul 2>&1",
        ];
    }

    private string Sc => $"\"{System32}\\sc.exe\"";
    private string Net => $"\"{System32}\\net.exe\"";

    // 止まるまで待つ。登録がない場合や、既に止まっている場合の失敗は無視する
    private string StopService => $"{Net} stop {Service} >nul 2>&1";

    /// <summary>途中で失敗しても壊れたファイルを残さない。停止した直後は使用中のことがあるので、置き換えは少し待ってやり直す。</summary>
    private string Copy((string Source, string Name) file) => CopyTo(file.Source, $"{Folder}\\{file.Name}");

    private string CopyTo(string source, string target)
    {
        var move = $"move /y \"{target}.new\" \"{target}\"";
        var wait = $"\"{System32}\\ping.exe\" -n 2 127.0.0.1";
        return $"copy /b /y \"{source}\" \"{target}.new\" || exit {CopyFailed}"
            + $" & ({move} || ({wait} & {move}) || ({wait} & {move}) || ({wait} & {move})) || exit {CopyFailed}";
    }

    // /d は、ユーザーが書き換えられる AutoRun の設定を無視させる
    private static string Arguments(string[] commands)
    {
        var script = string.Join(" & ", commands);
        // 引用符の中でも展開されてしまう文字
        if (script.Contains('%')) throw new ArgumentException("パスに使えない文字が含まれています。");
        return $"/d /e:on /v:off /s /c \"{script}\"";
    }
}
