namespace Windens.Core;

/// <summary>
/// 管理者として実行する cmd.exe の引数を作る。一般の権限で書き込める場所にあるプログラムを管理者として起動すると、
/// 隣に置かれた DLL や環境変数を通じて権限を奪われるおそれがあるため、System32 の標準コマンドだけで導入する。
/// </summary>
public sealed record InstallScript(string System32, string Folder, string ServiceName)
{
    public const int CopyFailed = 2, ServiceFailed = 3;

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

    private string Sc => $"\"{System32}\\sc.exe\"";
    private string Net => $"\"{System32}\\net.exe\"";

    // 止まるまで待つ。登録がない場合や、既に止まっている場合の失敗は無視する
    private string StopService => $"{Net} stop {Service} >nul 2>&1";

    /// <summary>途中で失敗しても壊れたファイルを残さない。停止した直後は使用中のことがあるので、置き換えは少し待ってやり直す。</summary>
    private string Copy((string Source, string Name) file)
    {
        var target = $"{Folder}\\{file.Name}";
        var move = $"move /y \"{target}.new\" \"{target}\"";
        var wait = $"\"{System32}\\ping.exe\" -n 2 127.0.0.1";
        return $"copy /b /y \"{file.Source}\" \"{target}.new\" || exit {CopyFailed}"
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
