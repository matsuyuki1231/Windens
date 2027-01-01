// 引数なし            サービス本体 (SYSTEM)。操作中のセッションにエージェントを 1 つ保つ
// agent <PID> <SID>   エージェント (SYSTEM)。アプリから受け取った入力を再生する
// 導入と削除は Windens.Core の InstallScript が行う
using System.ServiceProcess;
using Windens.Service;

switch (args)
{
    case []:
        ServiceBase.Run(new InputService());
        return 0;
    case ["agent", var parent, var user]:
        return Agent.Run(int.Parse(parent), user);
    default:
        return 1;
}
