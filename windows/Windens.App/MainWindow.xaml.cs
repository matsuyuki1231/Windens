using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Threading;
using Windens.Core;

namespace Windens.App;

public partial class MainWindow : Window
{
    private readonly WindensServer _server;
    private readonly PairingManager _pairing;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public MainWindow(WindensServer server, PairingManager pairing)
    {
        InitializeComponent();
        (_server, _pairing) = (server, pairing);
        StartupCheck.IsChecked = Settings.StartsWithWindows;
        server.StatusChanged += () => Dispatcher.BeginInvoke(Refresh);
        pairing.Changed += () => Dispatcher.BeginInvoke(Refresh);
        _timer.Tick += (_, _) => RefreshCode(); // コードの期限切れを反映する
        IsVisibleChanged += (_, _) => { _timer.IsEnabled = IsVisible; Refresh(); };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
    }

    private void Refresh()
    {
        StatusText.Text = _server.ConnectedClient is { } name ? $"「{name}」と接続中" : "Macからの接続を待っています";
        AddressText.Text = $"このPCのアドレス: {string.Join(" / ", LocalAddresses())}";
        var clients = _pairing.Clients;
        ClientList.ItemsSource = clients;
        EmptyText.Visibility = clients.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshCode();
    }

    private void RefreshCode()
    {
        var code = _pairing.CurrentCode;
        CodePanel.Visibility = code is null ? Visibility.Collapsed : Visibility.Visible;
        CodeText.Text = code ?? "";
        PairButton.Content = code is null ? "新しいMacを登録する" : "受付を終了する";
    }

    private void TogglePairing(object sender, RoutedEventArgs e)
    {
        if (_pairing.CurrentCode is null) _pairing.OpenPairing();
        else _pairing.ClosePairing();
    }

    private void RemoveClient(object sender, RoutedEventArgs e) => _pairing.Remove((string)((FrameworkElement)sender).Tag);

    private void ToggleStartup(object sender, RoutedEventArgs e) => Settings.StartsWithWindows = StartupCheck.IsChecked == true;

    private static IEnumerable<string> LocalAddresses() =>
        from nic in NetworkInterface.GetAllNetworkInterfaces()
        where nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback
        let ip = nic.GetIPProperties()
        where ip.GatewayAddresses.Count > 0
        from address in ip.UnicastAddresses
        where address.Address.AddressFamily == AddressFamily.InterNetwork
        select address.Address.ToString();
}
