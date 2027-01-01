using System.Net.Sockets;
using System.Windows;
using Microsoft.Win32;
using Windens.Core;
using Forms = System.Windows.Forms;

namespace Windens.App;

public partial class App : System.Windows.Application
{
    private Mutex? _instance;
    private EventWaitHandle? _showRequest;
    private WindensServer? _server;
    private Forms.NotifyIcon? _tray;
    private MainWindow? _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Windens.Show");
        _instance = new Mutex(true, @"Local\Windens.Instance", out var first);
        if (!first)
        {
            _showRequest.Set(); // 起動済みの方のウィンドウを出してもらう
            Shutdown();
            return;
        }

        var settings = new Settings();
        var pairing = new PairingManager(settings);
        _server = new WindensServer(settings.Identity, pairing, new WindowsInputSink(), WindowsMonitors.Current);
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

        _window = new MainWindow(_server, pairing);
        ThreadPool.RegisterWaitForSingleObject(_showRequest, (_, _) => Dispatcher.BeginInvoke(ShowWindow), null, Timeout.Infinite, false);

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("開く", null, (_, _) => ShowWindow());
        menu.Items.Add("終了", null, (_, _) => Shutdown());
        _tray = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application, Text = "Windens", Visible = true, ContextMenuStrip = menu,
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
        _tray?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }

    private async void OnDisplayChanged(object? sender, EventArgs e)
    {
        if (_server is not null) await _server.SendMonitorsAsync();
    }

    private void ShowWindow()
    {
        if (_window is null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }
}
