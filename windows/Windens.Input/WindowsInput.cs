using System.Runtime.InteropServices;
using Windens.Core;

namespace Windens.Input;

/// <summary>SendInput で入力を再生する。</summary>
public sealed class WindowsInputSink : IInputSink
{
    private Native.MouseKeys? _savedMouseKeys;

    public void Enter()
    {
        // マウスが 1 つも繋がっていないと Windows はカーソルを描画しない。
        // 操作中だけマウスキー機能を有効にして表示させる。
        if (Native.GetSystemMetrics(Native.SmMousePresent) != 0) return;
        var keys = new Native.MouseKeys { Size = Marshal.SizeOf<Native.MouseKeys>() };
        if (!Native.SystemParametersInfo(Native.SpiGetMouseKeys, (uint)keys.Size, ref keys, 0)) return;
        if ((keys.Flags & Native.MkfMouseKeysOn) != 0) return;
        _savedMouseKeys = keys;
        keys.Flags |= Native.MkfAvailable | Native.MkfMouseKeysOn;
        Native.SystemParametersInfo(Native.SpiSetMouseKeys, (uint)keys.Size, ref keys, 0);
    }

    public void Leave()
    {
        if (_savedMouseKeys is not { } saved) return;
        _savedMouseKeys = null;
        Native.SystemParametersInfo(Native.SpiSetMouseKeys, (uint)saved.Size, ref saved, 0);
    }

    public void MoveTo(int x, int y)
    {
        var nx = AbsoluteCoordinate.Normalize(x, Native.GetSystemMetrics(Native.SmXVirtualScreen), Math.Max(1, Native.GetSystemMetrics(Native.SmCxVirtualScreen)));
        var ny = AbsoluteCoordinate.Normalize(y, Native.GetSystemMetrics(Native.SmYVirtualScreen), Math.Max(1, Native.GetSystemMetrics(Native.SmCyVirtualScreen)));
        Mouse(Native.MouseMove | Native.Absolute | Native.VirtualDesk, 0, nx, ny);
    }

    public void Button(int button, bool down)
    {
        switch (button)
        {
            case 0: Mouse(down ? Native.LeftDown : Native.LeftUp); break;
            case 1: Mouse(down ? Native.RightDown : Native.RightUp); break;
            case 2: Mouse(down ? Native.MiddleDown : Native.MiddleUp); break;
            default: Mouse(down ? Native.XDown : Native.XUp, button - 2); break; // 3 = 戻る, 4 = 進む
        }
    }

    public void Wheel(int dx, int dy)
    {
        if (dy != 0) Mouse(Native.Wheel, dy);
        if (dx != 0) Mouse(Native.HWheel, dx);
    }

    public void Key(KeyCode key, bool down)
    {
        var flags = down ? 0 : Native.KeyUp;
        if (key.Extended) flags |= Native.KeyExtended;
        if (!key.IsVirtualKey) flags |= Native.KeyScanCode;
        Send(new Native.InputEvent
        {
            Type = Native.InputKeyboard,
            Data = new Native.InputUnion
            {
                Keyboard = new Native.KeyboardInput
                {
                    Vk = key.IsVirtualKey ? key.Code : (ushort)0,
                    Scan = key.IsVirtualKey ? (ushort)0 : key.Code,
                    Flags = flags,
                },
            },
        });
    }

    private static void Mouse(uint flags, int data = 0, int x = 0, int y = 0) => Send(new Native.InputEvent
    {
        Type = Native.InputMouse,
        Data = new Native.InputUnion { Mouse = new Native.MouseInput { X = x, Y = y, Data = data, Flags = flags } },
    });

    private static void Send(Native.InputEvent input) => Native.SendInput(1, [input], Marshal.SizeOf<Native.InputEvent>());
}

public static class WindowsMonitors
{
    public static IReadOnlyList<MonitorInfo> Current()
    {
        var result = new List<MonitorInfo>();
        Native.EnumDisplayMonitors(0, 0, (handle, _, _, _) =>
        {
            var info = new Native.MonitorInfoEx { Size = Marshal.SizeOf<Native.MonitorInfoEx>() };
            if (!Native.GetMonitorInfo(handle, ref info)) return true;
            var scale = Native.GetDpiForMonitor(handle, 0, out var dpi, out _) == 0 ? dpi / 96.0 : 1;
            var r = info.Monitor;
            result.Add(new MonitorInfo(info.Device, info.Device.TrimStart('\\', '.'), r.Left, r.Top,
                r.Right - r.Left, r.Bottom - r.Top, scale, (info.Flags & 1) != 0));
            return true;
        }, 0);
        return result;
    }
}
