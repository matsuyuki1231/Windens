using System.Diagnostics;
using System.Net.Sockets;
using System.Windows;
using Microsoft.Win32;
using Windens.Audio;
using Windens.Core;
using Windens.Display;
using Windens.Input;
using Forms = System.Windows.Forms;

namespace Windens.App;

public partial class App : System.Windows.Application
{
    private const string RestartArgument = "--restart";
    private Mutex? _instance;
    private EventWaitHandle? _showRequest;
    private WindensServer? _server;
    private WindowsClipboard? _clipboard;
    private ElevatedAccess? _elevated;
    private Forms.NotifyIcon? _tray;
    private MainWindow? _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!ElevatedAccess.RunsFromInstallation && ElevatedAccess.SameVersionIsInstalled())
        {
            Process.Start(Installation.AppPath, e.Args); // 管理者画面を操作できるのは Program Files の方だけ
            Shutdown();
            return;
        }

        _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Windens.Show");
        _instance = new Mutex(true, @"Local\Windens.Instance", out var first);
        if (!first && e.Args.Contains(RestartArgument)) first = WaitForPrevious(_instance);
        if (!first)
        {
            _showRequest.Set(); // 起動済みの方のウィンドウを出してもらう
            Shutdown();
            return;
        }

        if (ElevatedAccess.RunsFromInstallation && Settings.StartsWithWindows) Settings.StartsWithWindows = true; // 導入前の場所を指していれば直す
        var settings = new Settings();
        var pairing = new PairingManager(settings);
        _clipboard = new WindowsClipboard();
        var router = new ElevatedRouter(new WindowsInputSink());
        _elevated = new ElevatedAccess(router);
        var display = new WindowsDisplaySource(Settings.DisplayPath);
        var audio = new WindowsAudioSource(Settings.AudioPath);
        var microphone = new WindowsMicrophone(Settings.MicrophonePath, audio);
        _server = new WindensServer(settings.Identity, pairing, router, VirtualMonitor.AllMonitors, clipboard: _clipboard, display: display, audio: audio, microphone: microphone);
        try
        {
            _server.Start();
        }
        catch (SocketException error)
        {
            System.Windows.MessageBox.Show($"ポート {Wire.DefaultPort} を使用できないため起動できません。\n{error.Message}", "Windens");
            Shutdown();
            return;
        }

        _elevated.Start();
        // ドライバを入れた直後や、前回外せずに終わったときは、見えないモニターがつながっているので外す
        _ = Task.Run(_server.ReleaseIdleDisplay);
        _window = new MainWindow(_server, pairing, _elevated, display, audio, microphone);
        ThreadPool.RegisterWaitForSingleObject(_showRequest, (_, _) => Dispatcher.BeginInvoke(ShowWindow), null, Timeout.Infinite, false);

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("開く", null, (_, _) => ShowWindow());
        menu.Items.Add("終了", null, (_, _) => Shutdown());
        _tray = new Forms.NotifyIcon
        {
            Icon = TrayIcon(), Text = "Windens", Visible = true, ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => ShowWindow();

        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        if (pairing.Clients.Count == 0) pairing.OpenPairing();
        if (!e.Args.Contains("--background")) ShowWindow();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        _server?.Dispose();
        _clipboard?.Dispose();
        _elevated?.Dispose();
        _tray?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }

    /// <summary>導入した場所のアプリに入れ替わる。</summary>
    internal void RestartFromInstallation()
    {
        Process.Start(Installation.AppPath, RestartArgument);
        Shutdown();
    }

    private static bool WaitForPrevious(Mutex instance)
    {
        try { return instance.WaitOne(TimeSpan.FromSeconds(10)); }
        catch (AbandonedMutexException) { return true; } // 前のアプリが終了した
    }

    private async void OnDisplayChanged(object? sender, EventArgs e)
    {
        if (_server is not null) await _server.SendMonitorsAsync();
    }

    private static System.Drawing.Icon TrayIcon()
    {
        using var stream = GetResourceStream(new Uri("pack://application:,,,/Windens.ico")).Stream;
        return new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
    }

    private void ShowWindow()
    {
        if (_window is null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }
}
