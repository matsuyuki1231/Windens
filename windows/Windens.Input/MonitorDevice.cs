using Microsoft.Win32;

namespace Windens.Input;

/// <summary>Virtual Display Driver のデバイスの登録内容。無効にしている間も読める。</summary>
public static class MonitorDevice
{
    public const string HardwareId = @"Root\MttVDD";
    private const int ConfigDisabled = 1;

    /// <summary>デバイスを操作するときに指定する名前。</summary>
    public static string? InstanceId => Find()?.Id;

    public static bool IsDisabled => Find() is { Disabled: true };

    public const string StateKey = $@"SYSTEM\CurrentControlSet\Services\{Installation.MonitorSwitchName}\Parameters";
    public const string TemporaryValue = "Temporary";

    /// <summary>Mac で使うために有効にしていて、サインアウトか再起動で無効に戻すか。</summary>
    public static bool IsTemporary
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(StateKey);
            return key?.GetValue(TemporaryValue) is 1;
        }
    }

    private static (string Id, bool Disabled)? Find()
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\ROOT\DISPLAY");
        foreach (var name in root?.GetSubKeyNames() ?? [])
        {
            using var device = root!.OpenSubKey(name);
            if (device?.GetValue("HardwareID") is string[] ids && ids.Contains(HardwareId, StringComparer.OrdinalIgnoreCase))
                return ($@"ROOT\DISPLAY\{name}", device.GetValue("ConfigFlags") is int flags && (flags & ConfigDisabled) != 0);
        }
        return null;
    }
}
