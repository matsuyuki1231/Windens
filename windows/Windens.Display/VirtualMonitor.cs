using System.Runtime.InteropServices;
using Microsoft.Win32;
using Windens.Core;
using Windens.Input;

namespace Windens.Display;

/// <summary>
/// Virtual Display Driver が作るモニター。「このディスプレイを切断する」と同じ操作で着脱するので、管理者の権限は要らない。
/// </summary>
public static class VirtualMonitor
{
    private const string Description = "Virtual Display Driver";
    private const string SettingsFile = "vdd_settings.xml";

    private sealed record Adapter(string Name, bool IsVirtual, bool IsAttached);

    public static string? Name => Adapters().FirstOrDefault(a => a.IsVirtual)?.Name;
    public static bool IsAttached => Adapters().FirstOrDefault(a => a.IsVirtual) is { IsAttached: true };

    public static string SettingsPath
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\MikeTheTech\VirtualDisplayDriver");
            return Path.Combine(key?.GetValue("VDDPATH") as string is { Length: > 0 } folder ? folder : @"C:\VirtualDisplayDriver", SettingsFile);
        }
    }

    /// <summary>使わない間は無効にしているので、見えなくても導入済みのことがある。</summary>
    public static bool IsInstalled => Name is not null || (MonitorDevice.IsDisabled && Installation.IsAnyMonitorSwitchInstalled);

    /// <summary>モニターの一覧。仮想モニターには印を付ける。</summary>
    public static IReadOnlyList<MonitorInfo> AllMonitors()
    {
        var name = Name;
        return [.. WindowsMonitors.Current().Select(m => m.Id == name ? m with { Virtual = true } : m)];
    }

    public static bool HasMode(int width, int height) =>
        Name is { } name && Modes(name).Any(m => (m.Width, m.Height) == (width, height));

    /// <summary>使えるようにする。keep でなければ、サインアウトか再起動で外れる。無効から有効にしたら true。</summary>
    public static bool Enable(bool keep)
    {
        var disabled = MonitorDevice.IsDisabled;
        if (!Installation.IsMonitorSwitchInstalled || (!disabled && MonitorDevice.IsTemporary == !keep)) return false;
        var succeeded = keep ? MonitorSwitch.Keep() : MonitorSwitch.Use();
        if (disabled && !succeeded) throw new DisplayException(DisplayException.AttachFailed);
        return disabled;
    }

    /// <summary>有効にした直後は、アダプターだけが先に現れることがあるので、求める解像度が出るのを待つ。ドライバにない解像度なら諦める。</summary>
    public static void WaitForMode(int width, int height)
    {
        for (var i = 0; i < 50 && !HasMode(width, height); i++) Thread.Sleep(100);
    }

    /// <summary>position は前回の位置。なければ、今あるモニターの右に置く。restore なら、既につながっていても position に移す。</summary>
    public static void Attach(int width, int height, (int X, int Y)? position, bool restore = false)
    {
        if (Adapters().FirstOrDefault(a => a.IsVirtual) is not { } adapter) throw new DisplayException(DisplayException.NoDriver);
        if (DisplayModes.Choose(Modes(adapter.Name), width, height) is not { } mode) throw new DisplayException(DisplayException.AttachFailed);

        var target = DisplayNative.DeviceMode.Create();
        target.Fields = DisplayNative.FieldWidth | DisplayNative.FieldHeight | DisplayNative.FieldFrequency | DisplayNative.FieldBitsPerPixel;
        (target.Width, target.Height, target.Frequency, target.BitsPerPixel) = ((uint)mode.Width, (uint)mode.Height, (uint)mode.Hertz, 32);
        if (adapter.IsAttached)
        {
            var current = DisplayNative.DeviceMode.Create();
            if (DisplayNative.EnumDisplaySettings(adapter.Name, DisplayNative.CurrentSettings, ref current, 0)
                && (current.Width, current.Height) == (target.Width, target.Height)
                && (!restore || position is null || position == (0, 0) || (current.X, current.Y) == (0, 0) || position == (current.X, current.Y))) return;
            // (0, 0) はメインのモニターの位置。メインかどうかは Windows が復元したとおりにする
            if (restore && position is var (x, y) && (x, y) != (0, 0) && (current.X, current.Y) != (0, 0))
            {
                target.Fields |= DisplayNative.FieldPosition;
                (target.X, target.Y) = (x, y);
            }
        }
        else
        {
            target.Fields |= DisplayNative.FieldPosition;
            (target.X, target.Y) = position ?? (WindowsMonitors.Current().Select(m => m.X + m.Width).DefaultIfEmpty(0).Max(), 0);
        }
        Change(adapter.Name, target);

        // デスクトップに加わるまで待つ
        for (var i = 0; i < 50; i++)
        {
            if (WindowsMonitors.Current().Any(m => m.Id == adapter.Name && m.Width == mode.Width && m.Height == mode.Height)) return;
            Thread.Sleep(100);
        }
        throw new DisplayException(DisplayException.AttachFailed);
    }

    /// <summary>外して、それまでの位置を返す。ほかにモニターがなければ、画面がなくなるので何もしない。</summary>
    public static (int X, int Y)? Detach()
    {
        var adapters = Adapters();
        if (adapters.FirstOrDefault(a => a.IsVirtual) is not { } adapter) return null;
        if (!adapters.Any(a => a.IsAttached && !a.IsVirtual)) return null;
        var position = WindowsMonitors.Current().FirstOrDefault(m => m.Id == adapter.Name) is { } monitor ? (monitor.X, monitor.Y) : ((int, int)?)null;
        // 切断しただけでは Windows の設定に残るので、できればデバイスごと無効にする
        if (MonitorSwitch.Disable() || !adapter.IsAttached) return position;
        var target = DisplayNative.DeviceMode.Create(); // 大きさ 0 は「切断する」を表す
        target.Fields = DisplayNative.FieldWidth | DisplayNative.FieldHeight | DisplayNative.FieldPosition;
        Change(adapter.Name, target);
        return position;
    }

    private static void Change(string name, DisplayNative.DeviceMode mode)
    {
        var result = DisplayNative.ChangeDisplaySettings(name, ref mode, 0, DisplayNative.UpdateRegistry | DisplayNative.NoReset, 0);
        if (result == 0) result = DisplayNative.ApplyDisplaySettings(null, 0, 0, 0, 0);
        if (result != 0) throw new DisplayException(DisplayException.AttachFailed, new InvalidOperationException($"ChangeDisplaySettingsEx: {result}"));
    }

    private static List<Adapter> Adapters()
    {
        var result = new List<Adapter>();
        var device = new DisplayNative.DisplayDevice { Size = Marshal.SizeOf<DisplayNative.DisplayDevice>() };
        for (uint i = 0; DisplayNative.EnumDisplayDevices(null, i, ref device, 0); i++)
        {
            var isVirtual = device.Description == Description || device.Id.Contains("MttVDD", StringComparison.OrdinalIgnoreCase);
            result.Add(new Adapter(device.Name, isVirtual, (device.Flags & DisplayNative.AttachedToDesktop) != 0));
        }
        return result;
    }

    private static List<DisplayMode> Modes(string name)
    {
        var result = new List<DisplayMode>();
        var mode = DisplayNative.DeviceMode.Create();
        for (var i = 0; DisplayNative.EnumDisplaySettings(name, i, ref mode, 0); i++)
            result.Add(new DisplayMode((int)mode.Width, (int)mode.Height, (int)mode.Frequency));
        return result;
    }
}
