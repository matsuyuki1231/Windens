using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Threading;
using Windens.Core;

namespace Windens.App;

internal partial class MainWindow : Window
{
    private readonly WindensServer _server;
    private readonly PairingManager _pairing;
    private readonly ElevatedAccess _elevated;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public MainWindow(WindensServer server, PairingManager pairing, ElevatedAccess elevated)
    {
        InitializeComponent();
        (_server, _pairing, _elevated) = (server, pairing, elevated);
        StartupCheck.IsChecked = Settings.StartsWithWindows;
        server.StatusChanged += () => Dispatcher.BeginInvoke(Refresh);
        pairing.Changed += () => Dispatcher.BeginInvoke(Refresh);
        elevated.Changed += () => Dispatcher.BeginInvoke(RefreshElevated);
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
        RefreshElevated();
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

    private void RefreshElevated()
    {
        var state = _elevated.State;
        (ElevatedText.Text, ElevatedButton.Content) = state switch
        {
            ElevatedState.Ready => ("有効です。UACの確認画面、管理者として動くアプリ、ロック画面もMacから操作できます。", "無効にする"),
            ElevatedState.Starting => ("有効ですが、サービスに接続できていません。しばらく待っても変わらない場合は、一度無効にしてからやり直してください。", "無効にする"),
            ElevatedState.NeedsUpdate => ("以前の版が導入されています。管理者画面を操作するには更新してください。", "更新する"),
            _ => ("UACの確認画面などをMacから操作できるようにします。有効にすると、ペアリング済みのMacから管理者の操作も許可できるようになります。", "管理者画面の操作を有効にする"),
        };
        ElevatedButton.Visibility = state is ElevatedState.Ready or ElevatedState.Starting || ElevatedAccess.CanInstall
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ToggleElevated(object sender, RoutedEventArgs e)
    {
        var removing = _elevated.State is ElevatedState.Ready or ElevatedState.Starting;
        ElevatedButton.IsEnabled = false;
        ElevatedError.Visibility = Visibility.Collapsed;
        var (done, error) = removing ? await ElevatedAccess.UninstallAsync() : await ElevatedAccess.InstallAsync();
        ElevatedButton.IsEnabled = true;
        if (done && !removing && !ElevatedAccess.RunsFromInstallation)
        {
            ((App)System.Windows.Application.Current).RestartFromInstallation();
            return;
        }
        ElevatedError.Text = error ?? "";
        ElevatedError.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        RefreshElevated();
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
