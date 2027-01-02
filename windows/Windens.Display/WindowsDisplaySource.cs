using System.Text.Json;
using Windens.Core;

namespace Windens.Display;

/// <summary>仮想モニターをつなぎ、映像として取り込む。settingsPath に位置と設定を保存する。</summary>
public sealed class WindowsDisplaySource : IDisplaySource
{
    private sealed record Saved(int? X = null, int? Y = null, bool KeepAttached = false);

    private readonly string _settingsPath;
    private readonly Lock _lock = new();
    private Saved _saved;
    private volatile DisplayRequest? _lastRequest;
    /// <summary>有効にした直後は、Windows がモニターの並びを決め終えるまで失敗することがあるので、この時刻まではやり直す。</summary>
    private DateTime _settlesAt;

    public WindowsDisplaySource(string settingsPath)
    {
        _settingsPath = settingsPath;
        try { _saved = JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(settingsPath)) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { _saved = new(); }
    }

    public event Action? Changed;

    /// <summary>使っていない間も、仮想モニターをつないだままにする。</summary>
    public bool KeepAttached
    {
        get { lock (_lock) return _saved.KeepAttached; }
        set => Save(s => s with { KeepAttached = value });
    }

    /// <summary>Mac が最後に求めた大きさ。</summary>
    public (int Width, int Height)? RequestedSize => _lastRequest is { } r ? (r.Width, r.Height) : null;

    /// <summary>Mac の画面に合う解像度が、ドライバにまだなければその大きさ。</summary>
    public (int Width, int Height)? MissingMode =>
        _lastRequest is { } r && VirtualMonitor.IsInstalled && !HasMode(r.Width, r.Height) ? (r.Width, r.Height) : null;

    private static bool HasMode(int width, int height)
    {
        if (VirtualMonitor.Name is not null) return VirtualMonitor.HasMode(width, height);
        // 無効の間は Windows に聞けないので、次に読み込まれる設定を見る
        try { return DriverSettings.AddResolution(File.ReadAllBytes(VirtualMonitor.SettingsPath), width, height) is null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException) { return true; }
    }

    public IDisplayStream Open(DisplayRequest request)
    {
        _lastRequest = request;
        Changed?.Invoke();
        (int, int)? position;
        lock (_lock) position = _saved is { X: { } x, Y: { } y } ? (x, y) : null;
        if (VirtualMonitor.Enable(KeepAttached))
        {
            VirtualMonitor.WaitForMode(request.Width, request.Height);
            _settlesAt = DateTime.UtcNow.AddSeconds(10);
        }
        while (true)
        {
            var settling = DateTime.UtcNow < _settlesAt;
            try
            {
                VirtualMonitor.Attach(request.Width, request.Height, position, restore: settling);
                break;
            }
            catch (DisplayException) when (settling) { Thread.Sleep(300); }
        }
        if (VirtualMonitor.Name is not { } name) throw new DisplayException(DisplayException.NoDriver);
        return new DesktopStream(name, request.Megabits);
    }

    public void Release()
    {
        if (KeepAttached)
        {
            VirtualMonitor.Enable(keep: true);
            return;
        }
        if (VirtualMonitor.Detach() is var (x, y)) Save(s => s with { X = x, Y = y });
    }

    private void Save(Func<Saved, Saved> change)
    {
        lock (_lock)
        {
            _saved = change(_saved);
            try { File.WriteAllBytes(_settingsPath, JsonSerializer.SerializeToUtf8Bytes(_saved)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 次回は既定の位置に置く
        }
    }
}
