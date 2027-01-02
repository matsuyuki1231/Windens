using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Threading;
using Windens.Audio;
using Windens.Core;
using Windens.Display;
using Windens.Input;

namespace Windens.App;

internal partial class MainWindow : Window
{
    private readonly WindensServer _server;
    private readonly PairingManager _pairing;
    private readonly ElevatedAccess _elevated;
    private readonly WindowsDisplaySource _display;
    private readonly WindowsAudioSource _audio;
    private readonly WindowsMicrophone _microphone;
    private bool _refreshingAudio;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public MainWindow(WindensServer server, PairingManager pairing, ElevatedAccess elevated, WindowsDisplaySource display, WindowsAudioSource audio, WindowsMicrophone microphone)
    {
        InitializeComponent();
        (_server, _pairing, _elevated, _display, _audio, _microphone) = (server, pairing, elevated, display, audio, microphone);
        MaxHeight = SystemParameters.WorkArea.Height; // 小さい画面でも下の項目まで届くようにする
        StartupCheck.IsChecked = Settings.StartsWithWindows;
        KeepDisplayCheck.IsChecked = display.KeepAttached;
        display.Changed += () => Dispatcher.BeginInvoke(RefreshDisplay);
        server.StatusChanged += () => Dispatcher.BeginInvoke(Refresh);
        pairing.Changed += () => Dispatcher.BeginInvoke(Refresh);
        elevated.Changed += () => Dispatcher.BeginInvoke(RefreshElevated);
        NetworkChange.NetworkAddressChanged += (_, _) => Dispatcher.BeginInvoke(Refresh); // ケーブルの抜き差しを反映する
        _timer.Tick += (_, _) => RefreshCode(); // コードの期限切れを反映する
        Activated += (_, _) => { RefreshDisplay(); RefreshAudio(); }; // ドライバを入れて戻ってきたとき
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
        var direct = DirectAddresses().ToList();
        AddressText.Text = $"このPCのアドレス: {string.Join(" / ", LocalAddresses().Concat(direct.Select(a => $"{a} (直結)")))}";
        DirectHint.Visibility = direct.Count > 0 && _server.ConnectedClient is null ? Visibility.Visible : Visibility.Collapsed;
        var clients = _pairing.Clients;
        ClientList.ItemsSource = clients;
        EmptyText.Visibility = clients.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshCode();
        RefreshElevated();
        RefreshDisplay();
        RefreshAudio();
    }

    private void RefreshDisplay()
    {
        var installed = VirtualMonitor.IsInstalled;
        var missing = _display.MissingMode;
        var needsSwitch = NeedsMonitorSwitch;
        DisplayText.Text =
            !installed && DriverInstaller.IsAvailable ? $"Macの画面をWindowsのモニターとして使うには、無料のドライバ「Virtual Display Driver」({DriverPackage.Version})が必要です。GitHubの公式ページからダウンロードして入れます。途中で、管理者の確認と、発行元「SignPath Foundation」の確認が出ます。"
            : !installed ? "Macの画面をWindowsのモニターとして使うには、無料のドライバ「Virtual Display Driver」が必要です。配布ページの案内に従って入れてください。"
            : missing is var (w, h) ? $"Macの画面に合う解像度({w}×{h})がドライバにありません。追加すると、余白なしでくっきり表示できます。"
            : needsSwitch ? "使っていない間やWindowsの起動時に、仮想モニターが残ることがあります。自動で消えるようにするには、一度だけ管理者の確認が必要です。"
            : _server.IsDisplayActive ? "Macに表示しています。"
            : "使えます。Macのメニューバーから「サブモニターとして使う」を選んでください。";
        DisplayButton.Content = missing is not null ? "解像度を追加する" : installed ? "使わない間は消えるようにする" : DriverInstaller.IsAvailable ? "ドライバを入れる" : "ダウンロードページを開く";
        DisplayButton.Visibility = !installed || missing is not null || needsSwitch ? Visibility.Visible : Visibility.Collapsed;
        KeepDisplayCheck.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>以前の版でドライバを入れたときなど、仮想モニターを無効にするサービスがないか古い。</summary>
    private static bool NeedsMonitorSwitch =>
        VirtualMonitor.IsInstalled && !Installation.IsMonitorSwitchInstalled && ElevatedAccess.CanInstall;

    private async void SetUpDisplay(object sender, RoutedEventArgs e)
    {
        string? error;
        if (!VirtualMonitor.IsInstalled && !DriverInstaller.IsAvailable)
        {
            Process.Start(new ProcessStartInfo(DriverPackage.Page) { UseShellExecute = true });
            return;
        }
        DisplayButton.IsEnabled = false;
        DisplayError.Visibility = Visibility.Collapsed;
        if (!VirtualMonitor.IsInstalled)
        {
            DisplayText.Text = "ドライバを入れています…";
            (var done, error) = await DriverInstaller.InstallAsync(_display.RequestedSize);
            // 入れた直後は、見えないモニターがつながるので外す
            if (done) await Task.Run(_server.ReleaseIdleDisplay);
        }
        else if (_display.MissingMode is var (width, height))
        {
            error = (await ElevatedAccess.AddResolutionAsync(width, height)).Error;
        }
        else if (NeedsMonitorSwitch)
        {
            (var done, error) = await ElevatedAccess.InstallMonitorSwitchAsync();
            if (done) await Task.Run(_server.ReleaseIdleDisplay);
        }
        else error = null;
        DisplayButton.IsEnabled = true;
        DisplayError.Text = error ?? "";
        DisplayError.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        RefreshDisplay();
    }

    private async void ToggleKeepDisplay(object sender, RoutedEventArgs e)
    {
        _display.KeepAttached = KeepDisplayCheck.IsChecked == true;
        await Task.Run(_server.ReleaseIdleDisplay); // 次に使うのを待たずに反映する
        RefreshDisplay();
    }

    private sealed record AudioChoice(string? Id, string Name);

    private void RefreshAudio()
    {
        if (AudioDeviceBox.IsDropDownOpen || MicDeviceBox.IsDropDownOpen) return;
        var devices = AudioDevices.All();
        var cable = AudioDevices.Cable(devices.Where(d => d.Id != _microphone.SelectedId));
        var reserved = devices.Any(d => d.IsCable && d.Id == _microphone.SelectedId);
        var target = _audio.Resolve();
        var isDefault = target is not null && target.Id == AudioDevices.DefaultId();
        AudioText.Text =
            target is { IsVirtualCable: false } && cable is null && reserved ? "VB-CABLEをマイクに使っているため、PCのスピーカーから出ている音と同じものを送ります。音をMacだけで鳴らすには、「Hi-Fi CABLE」などを追加して、どちらかに割り当ててください。"
            : cable is null && target is not { IsVirtualCable: true } ? "Windowsの音をMacで鳴らせます。今は、PCのスピーカーから出ている音と同じものを送ります。無料で使える「VB-CABLE」を入れると、Windowsの出力先としてMacを選べるようになり、音はMacだけから出ます。"
            : target is not { IsVirtualCable: true } ? "選んだ出力先の音を送ります。PCのスピーカーからも音が出ます。"
            : _server.IsAudioActive ? $"「{target.Label}」の音をMacで鳴らしています。" + (isDefault ? "" : $"Windowsの出力先で「{target.Label}」を選んでください。")
            : isDefault ? $"Windowsの出力先が「{target.Label}」ですが、Macで鳴らしていないため、どこからも音が出ません。Macの設定で「Windowsの音をMacで鳴らす」をオンにするか、別の出力先を選んでください。"
            : $"Windowsの出力先で「{target.Label}」を選ぶと、音がMacから出ます。";
        var canRename = cable is not null && cable.Label != AudioDevices.PreferredName;
        AudioButton.Content = cable is null ? "VB-CABLEのページを開く" : "出力先の名前を「Windens」にする";
        AudioButton.Visibility = cable is null && !reserved || canRename ? Visibility.Visible : Visibility.Collapsed;

        RefreshMicrophone();
        ShowChoices(AudioDeviceBox, devices.Where(d => d.Id != _microphone.SelectedId), _audio.SelectedId);
        ShowChoices(MicDeviceBox, devices.Where(d => d.IsVirtualCable), _microphone.SelectedId);
    }

    private void RefreshMicrophone()
    {
        var target = _microphone.Resolve();
        var outlet = target is null ? null : AudioDevices.OutletOf(target);
        MicText.Text =
            target is null ? "Macのマイクを、Windowsのアプリのマイクとして使えます。VB-Audioの仮想ケーブルが必要です。Windowsの音をMacだけで鳴らすためにVB-CABLEを使っている場合は、同じページにある「Hi-Fi CABLE」を追加してください。マイクだけに使う場合は、下の一覧でVB-CABLEを選べます。"
            : (_server.IsMicrophoneActive ? "Macのマイクを使っています。" : "Macの設定で「MacのマイクをWindowsで使う」をオンにしてください。")
                + $"Discordなどのアプリでは、マイクに「{outlet?.Label ?? target.Label}」を選びます。"
                + (target.Driver.Contains("Hi-Fi", StringComparison.OrdinalIgnoreCase) ? "音がおかしいときは、サウンドの設定で、Hi-Fi Cableの入力と出力を同じサンプルレートにしてください。" : "");
        MicButton.Content = target is null ? "VB-Audioのページを開く" : $"マイクの名前を「{AudioDevices.MicrophoneName}」にする";
        MicButton.Visibility = target is null || outlet is not null && outlet.Label != AudioDevices.MicrophoneName ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowChoices(System.Windows.Controls.ComboBox box, IEnumerable<AudioDevice> devices, string? selected)
    {
        List<AudioChoice> choices = [new(null, "自動"), .. devices.Select(d => new AudioChoice(d.Id, d.Name))];
        if (selected is not null && choices.All(c => c.Id != selected)) choices.Add(new(selected, "選んだ機器 (今は使えません)"));
        _refreshingAudio = true;
        box.ItemsSource = choices;
        box.SelectedItem = choices.First(c => c.Id == selected);
        _refreshingAudio = false;
    }

    private async void SetUpMicrophone(object sender, RoutedEventArgs e)
    {
        if (_microphone.Resolve() is not { } cable || AudioDevices.OutletOf(cable) is not { } outlet)
        {
            Process.Start(new ProcessStartInfo("https://vb-audio.com/Cable/") { UseShellExecute = true });
            return;
        }
        MicButton.IsEnabled = false;
        var (_, error) = await ElevatedAccess.NameAudioDeviceAsync(outlet.Id);
        MicButton.IsEnabled = true;
        MicError.Text = error ?? "";
        MicError.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        RefreshAudio();
    }

    private void SelectMicrophoneDevice(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_refreshingAudio || MicDeviceBox.SelectedItem is not AudioChoice choice) return;
        _microphone.SelectedId = choice.Id;
        Dispatcher.BeginInvoke(RefreshAudio);
    }

    private async void SetUpAudio(object sender, RoutedEventArgs e)
    {
        if (AudioDevices.Cable(AudioDevices.All().Where(d => d.Id != _microphone.SelectedId)) is not { } cable)
        {
            Process.Start(new ProcessStartInfo("https://vb-audio.com/Cable/") { UseShellExecute = true });
            return;
        }
        AudioButton.IsEnabled = false;
        var (_, error) = await ElevatedAccess.NameAudioDeviceAsync(cable.Id);
        AudioButton.IsEnabled = true;
        AudioError.Text = error ?? "";
        AudioError.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        RefreshAudio();
    }

    private void SelectAudioDevice(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_refreshingAudio || AudioDeviceBox.SelectedItem is not AudioChoice choice) return;
        _audio.SelectedId = choice.Id;
        Dispatcher.BeginInvoke(RefreshAudio); // 一覧が閉じてから反映する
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

    /// <summary>LANケーブルで直結したときに、自動で割り当てられるアドレス(169.254.x.x)。</summary>
    private static IEnumerable<string> DirectAddresses() =>
        from nic in NetworkInterface.GetAllNetworkInterfaces()
        where nic.OperationalStatus == OperationalStatus.Up
            && nic.NetworkInterfaceType is (NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet)
            && !nic.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
        from address in nic.GetIPProperties().UnicastAddresses
        where address.Address.AddressFamily == AddressFamily.InterNetwork && IsLinkLocal(address.Address)
        select address.Address.ToString();

    private static bool IsLinkLocal(IPAddress address) => address.GetAddressBytes() is [169, 254, ..];
}
