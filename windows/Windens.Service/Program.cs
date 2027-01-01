// 引数なし            サービス本体 (SYSTEM)。操作中のセッションにエージェントを 1 つ保つ
// agent <PID> <SID>   エージェント (SYSTEM)。アプリから受け取った入力を再生する
// install <アプリ>    導入または更新 (要管理者)
// uninstall           サービスの削除 (要管理者)
using System.ServiceProcess;
using Windens.Service;

switch (args)
{
    case []:
        ServiceBase.Run(new InputService());
        return 0;
    case ["agent", var parent, var user]:
        return Agent.Run(int.Parse(parent), user);
    case ["install", var app]:
        return Installer.Install(app);
    case ["uninstall"]:
        return Installer.Uninstall();
    default:
        return 1;
}
