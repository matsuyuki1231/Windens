using System.ServiceProcess;
using Windens.Audio;
using Windens.Core;
using Windens.Input;

namespace Windens.Service;

/// <summary>サウンド設定に出る出力先やマイクの名前を変える。一度だけ起動するサービスにする理由は DriverSetup と同じ。</summary>
internal sealed class AudioNameSetup : ServiceBase
{
    private readonly string _device;

    public AudioNameSetup(string device) => (_device, ServiceName) = (device, Installation.DriverSetupName);

    protected override void OnStart(string[] args)
    {
        try
        {
            if (!AudioDeviceId.IsValid(_device)) throw new ArgumentException("識別子が正しくありません");
            AudioDevices.Rename(_device);
            Log.Write("音声の機器の名前を変更しました");
        }
        catch (Exception e)
        {
            Log.Write($"音声の機器の名前を変更できません: {e.Message}");
            throw;
        }
    }
}
