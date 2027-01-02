// 引数なし            サービス本体 (SYSTEM)。操作中のセッションにエージェントを 1 つ保つ
// agent <PID> <SID>   エージェント (SYSTEM)。アプリから受け取った入力を再生する
// driver-setup         一度だけ起動するサービス (SYSTEM)。仮想モニターのデバイスを作る
// monitor-switch       仮想モニターを使っている間と、Windows の起動時に動くサービス (SYSTEM)。デバイスを有効・無効にする
// audio-name <ID>      一度だけ起動するサービス (SYSTEM)。音声の機器の名前を Windens にする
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
    case ["driver-setup"]:
        ServiceBase.Run(new DriverSetup());
        return 0;
    case ["monitor-switch"]:
        ServiceBase.Run(new MonitorSwitchService());
        return 0;
    case ["audio-name", var device]:
        ServiceBase.Run(new AudioNameSetup(device));
        return 0;
    default:
        return 1;
}
