using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Operon.Core.Diagnostics;
using Operon.Core.Discovery;
using Operon.Core.Security;
using Operon.Core.Transfer;
using Operon.Core.Updates;
using Operon.Desktop.Discovery;
using Windows.Devices.Bluetooth.Advertisement;

namespace Operon.Desktop;

public partial class MainWindow : Window
{
    private readonly string _settingsPath;
    private readonly DesktopSettings _settings;
    private readonly DeviceIdentity _identity;
    private readonly FileTrustStore _trustStore;
    private readonly DeviceDiscoveryService _discovery;
    private readonly HighSpeedSender _sender;

    private HighSpeedReceiver? _receiver;
    private LanProbeResponder? _probeResponder;
    private BluetoothLEAdvertisementPublisher? _blePublisher;
    private IPAddress _receiverIp = IPAddress.Any;
    private bool _receiverRunning;

    private readonly ObservableCollection<DeviceItemVm> _deviceItems = new();
    private readonly ObservableCollection<LaneItemVm> _laneItems = new();
    private readonly ObservableCollection<QueuedFileVm> _queueItems = new();

    private DiscoveredDevice? _selectedDevice;
    private CancellationTokenSource? _transferCts;
    private TaskCompletionSource<string?>? _pinTcs;
    private AvailableUpdate? _pendingUpdate;
    private bool _isQueueProcessing;
    private bool _isPairingOnly;
    private bool _isUpdating;

    public MainWindow()
    {
        InitializeComponent();

        string dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Operon");

        OperonLog.Configure(Path.Combine(dataDir, "logs", "operon.log"));

        _settingsPath = Path.Combine(dataDir, "settings.json");
        _settings = DesktopSettings.Load(_settingsPath);

        _identity = DeviceIdentity.LoadOrCreate(Path.Combine(dataDir, "desktop.pfx"), Environment.MachineName);
        _trustStore = new FileTrustStore(Path.Combine(dataDir, "trusted_peers.json"));
        _sender = new HighSpeedSender(_identity, _trustStore, Environment.MachineName);

        DevicesItemsControl.ItemsSource = _deviceItems;
        LanesItemsControl.ItemsSource = _laneItems;
        QueueItemsControl.ItemsSource = _queueItems;

        string selfPrefix = Convert.ToHexString(_identity.GetFingerprintPrefix());
        _discovery = new DeviceDiscoveryService(selfPrefix);
        _discovery.DevicesUpdated += OnDevicesUpdated;
        _discovery.Start();

        UpdateSaveDirButtonTooltip();
        if (_settings.ReceiverEnabled)
            StartDesktopReceiver();
        else
            UpdateReceiverToggleUi();

        var asm = Assembly.GetExecutingAssembly();
        var currentVer = GitHubReleaseUpdater.GetAssemblyVersion(asm);
        FooterLeftText.Text = _discovery.IsBleAvailable
            ? "BLE + LAN ACTIVE"
            : "LAN ACTIVE (NO BLE)";
        FooterRightText.Text = $"v{currentVer} • NET10 • TLS 1.3";

        _ = CheckForUpdatesAsync(asm, currentVer, manual: false);
    }

    private async void CheckUpdateManual_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdating)
            return;
        var asm = Assembly.GetExecutingAssembly();
        var currentVer = GitHubReleaseUpdater.GetAssemblyVersion(asm);
        await CheckForUpdatesAsync(asm, currentVer, manual: true);
    }

    private async Task CheckForUpdatesAsync(Assembly asm, Version currentVer, bool manual)
    {
        try
        {
            if (!manual)
                await Task.Delay(1200).ConfigureAwait(false);
            else
                await Dispatcher.InvokeAsync(() => FooterRightText.Text = "Проверка обновлений…");

            string repo = GitHubReleaseUpdater.GetConfiguredRepository(asm);
            OperonLog.Info($"[update] checking {repo} (current=v{currentVer}, manual={manual})");

            var update = await GitHubReleaseUpdater.CheckLatestAsync(
                repo,
                currentVer,
                GitHubReleaseUpdater.SelectWindowsInstallerAsset).ConfigureAwait(false);

            if (update is null)
            {
                OperonLog.Info($"[update] up to date (v{currentVer})");
                if (manual)
                    await Dispatcher.InvokeAsync(() => FooterRightText.Text = $"v{currentVer} • Актуальна");
                return;
            }

            OperonLog.Info($"[update] found {update.TagName} ({update.Asset.Name})");
            await Dispatcher.InvokeAsync(() =>
            {
                _pendingUpdate = update;
                FooterRightText.Text = $"v{currentVer} • Доступна {update.TagName}";
                UpdateBannerText.Text = $"Доступно обновление {update.TagName} (текущая v{currentVer})";
                InstallUpdateButton.IsEnabled = true;
                InstallUpdateButton.Content = "Обновить";
                UpdateBanner.Visibility = Visibility.Visible;
            });
        }
        catch (Exception ex)
        {
            OperonLog.Error("[update] check failed", ex);
            if (manual)
                await Dispatcher.InvokeAsync(() => FooterRightText.Text = $"v{currentVer} • Ошибка проверки");
        }
    }

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is null || _isUpdating)
            return;

        _isUpdating = true;
        InstallUpdateButton.IsEnabled = false;
        InstallUpdateButton.Content = "Загрузка...";

        try
        {
            string updateDir = Path.Combine(Path.GetTempPath(), "OperonUpdate");
            string installerPath = Path.Combine(updateDir, _pendingUpdate.Asset.Name);

            var progress = new Progress<int>(pct => InstallUpdateButton.Content = $"{pct}%");
            await GitHubReleaseUpdater.DownloadAssetAsync(_pendingUpdate.Asset, installerPath, progress);

            InstallUpdateButton.Content = "Установка...";
            Process.Start(new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = "/SILENT /CLOSEAPPLICATIONS",
                UseShellExecute = true
            });

            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            _isUpdating = false;
            InstallUpdateButton.IsEnabled = true;
            InstallUpdateButton.Content = "Повторить";
            UpdateBannerText.Text = $"Ошибка загрузки обновления: {ex.Message}";
        }
    }

    private void DismissUpdate_Click(object sender, RoutedEventArgs e)
    {
        UpdateBanner.Visibility = Visibility.Collapsed;
    }

    private void DismissIncoming_Click(object sender, RoutedEventArgs e)
    {
        IncomingBanner.Visibility = Visibility.Collapsed;
    }

    private void OpenSaveDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_settings.SaveDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", _settings.SaveDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            OperonLog.Error("[receiver] failed to open save directory", ex);
        }
    }

    private void PickSaveDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Выберите папку для сохранения входящих файлов",
            InitialDirectory = Directory.Exists(_settings.SaveDirectory)
                ? _settings.SaveDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _settings.SaveDirectory = dlg.FolderName;
            _settings.Save(_settingsPath);
            UpdateSaveDirButtonTooltip();
            if (_receiverRunning)
            {
                StopDesktopReceiver();
                StartDesktopReceiver();
            }
        }
    }

    private void UpdateSaveDirButtonTooltip()
    {
        SaveDirButton.ToolTip = $"Папка приёма: {_settings.SaveDirectory} (нажмите, чтобы изменить)";
    }

    private void ReceiverToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_receiverRunning)
        {
            StopDesktopReceiver();
            _settings.ReceiverEnabled = false;
        }
        else
        {
            StartDesktopReceiver();
            _settings.ReceiverEnabled = _receiverRunning;
        }
        _settings.Save(_settingsPath);
        UpdateReceiverToggleUi();
    }

    private void StartDesktopReceiver()
    {
        if (_receiverRunning)
            return;

        try
        {
            Directory.CreateDirectory(_settings.SaveDirectory);
            _receiverIp = GetBestLocalLanIpv4() ?? IPAddress.Any;

            var receiver = new HighSpeedReceiver(_identity, _trustStore, Environment.MachineName, _settings.SaveDirectory);
            receiver.PairingPinGenerated += OnIncomingPairingPin;
            receiver.PeerPaired += OnIncomingPeerPaired;
            receiver.TransferProgressChanged += OnIncomingProgress;
            receiver.FileReceived += OnIncomingFileReceived;
            receiver.TransferCompleted += OnIncomingCompleted;
            receiver.TransferFailed += OnIncomingFailed;
            receiver.Start(_receiverIp, port: 0);

            var probe = new LanProbeResponder(BuildLocalBeacon);
            probe.Start(BleBeaconData.LanProbePort);

            _receiver = receiver;
            _probeResponder = probe;
            _receiverRunning = true;

            StartDesktopBleAdvertiser(receiver.ListeningPort);
            OperonLog.Info($"[receiver] desktop receiver listening on {_receiverIp}:{receiver.ListeningPort}, saveDir={_settings.SaveDirectory}");
        }
        catch (Exception ex)
        {
            OperonLog.Error("[receiver] failed to start desktop receiver", ex);
            StopDesktopReceiver();
            ShowIncomingBanner($"Не удалось запустить приём: {OperonLog.Describe(ex)}", showPin: null, progressPct: null, showOpen: false);
        }

        UpdateReceiverToggleUi();
    }

    private void StopDesktopReceiver()
    {
        _receiverRunning = false;
        try { _blePublisher?.Stop(); } catch { }
        _blePublisher = null;
        try { _probeResponder?.Dispose(); } catch { }
        _probeResponder = null;

        if (_receiver is not null)
        {
            var old = _receiver;
            _receiver = null;
            old.PairingPinGenerated -= OnIncomingPairingPin;
            old.PeerPaired -= OnIncomingPeerPaired;
            old.TransferProgressChanged -= OnIncomingProgress;
            old.FileReceived -= OnIncomingFileReceived;
            old.TransferCompleted -= OnIncomingCompleted;
            old.TransferFailed -= OnIncomingFailed;
            _ = Task.Run(async () => { try { await old.DisposeAsync(); } catch { } });
        }

        UpdateReceiverToggleUi();
    }

    private void UpdateReceiverToggleUi()
    {
        if (_receiverRunning && _receiver is not null)
        {
            ReceiverToggleButton.Content = "Приём: ВКЛ";
            ReceiverToggleButton.Background = new SolidColorBrush(Color.FromRgb(19, 42, 36));
            ReceiverToggleButton.BorderBrush = (Brush)FindResource("EmeraldBrush");
            ReceiverToggleButton.Foreground = (Brush)FindResource("EmeraldBrush");
            SearchReceiverInfoText.Text = $"Этот ПК доступен: {Environment.MachineName} ({_receiverIp}:{_receiver.ListeningPort})";
        }
        else
        {
            ReceiverToggleButton.Content = "Приём: ВЫКЛ";
            ReceiverToggleButton.Background = new SolidColorBrush(Color.FromRgb(30, 36, 48));
            ReceiverToggleButton.BorderBrush = new SolidColorBrush(Color.FromRgb(71, 85, 105));
            ReceiverToggleButton.Foreground = (Brush)FindResource("TextDimBrush");
            SearchReceiverInfoText.Text = "Приём на этом ПК выключен";
        }
    }

    private BleBeaconData BuildLocalBeacon()
    {
        ushort port = _receiver?.ListeningPort ?? 0;
        var flags = BleBeaconFlags.IsDesktop | BleBeaconFlags.PairingRequired;
        return new BleBeaconData(
            BleBeaconData.CurrentVersion,
            flags,
            _receiverIp.Equals(IPAddress.Any) ? IPAddress.Loopback : _receiverIp,
            port,
            _identity.GetFingerprintPrefix(),
            Environment.MachineName);
    }

    private void StartDesktopBleAdvertiser(ushort port)
    {
        if (!_discovery.IsBleAvailable || _receiverIp.Equals(IPAddress.Any))
            return;

        try
        {
            byte[] payload = BleBeaconData.EncodeServiceData(
                _receiverIp,
                port,
                _identity.GetFingerprintPrefix(),
                BleBeaconFlags.IsDesktop | BleBeaconFlags.PairingRequired);

            byte[] sectionBytes = new byte[2 + payload.Length];
            sectionBytes[0] = (byte)(BleBeaconData.ServiceUuid16 & 0xFF);
            sectionBytes[1] = (byte)((BleBeaconData.ServiceUuid16 >> 8) & 0xFF);
            Buffer.BlockCopy(payload, 0, sectionBytes, 2, payload.Length);

            var adv = new BluetoothLEAdvertisement();
            adv.DataSections.Add(new BluetoothLEAdvertisementDataSection(0x16, sectionBytes.AsBuffer()));
            adv.LocalName = BleBeaconData.TruncateForLegacyBleName(Environment.MachineName);

            _blePublisher = new BluetoothLEAdvertisementPublisher(adv);
            _blePublisher.Start();
            OperonLog.Info($"[ble] advertising desktop beacon as '{adv.LocalName}'");
        }
        catch (Exception ex)
        {
            OperonLog.Info($"[ble] desktop advertising unavailable: {ex.Message}");
            _blePublisher = null;
        }
    }

    private static IPAddress? GetBestLocalLanIpv4()
    {
        try
        {
            var candidates = new List<NetworkInterfaceCandidate>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                foreach (var uni in nic.GetIPProperties().UnicastAddresses)
                {
                    if (uni.Address.AddressFamily == AddressFamily.InterNetwork)
                        candidates.Add(new NetworkInterfaceCandidate(nic.Name, uni.Address, true));
                }
            }
            return LanIpSelector.SelectBestLanIpv4(candidates);
        }
        catch
        {
            return null;
        }
    }

    private void OnIncomingPairingPin(string peerName, string pin)
    {
        Dispatcher.Invoke(() =>
            ShowIncomingBanner($"Запрос спаривания от «{peerName}» — введите PIN:", pin, null, false));
    }

    private void OnIncomingPeerPaired(string peerName)
    {
        Dispatcher.Invoke(() =>
            ShowIncomingBanner($"✓ Устройство «{peerName}» спарено с этим ПК", null, null, false));
    }

    private void OnIncomingProgress(TransferProgressSnapshot snap)
    {
        Dispatcher.Invoke(() =>
        {
            string title = $"Приём: {snap.CurrentFileName} ({snap.Percent}% • {FormatSpeed(snap.TotalBytesPerSecond)})";
            ShowIncomingBanner(title, null, snap.Percent, false);
        });
    }

    private void OnIncomingFileReceived(ReceivedFileInfo info)
    {
        OperonLog.Info($"[receiver] received '{info.RelativePath}' ({info.Size} bytes) -> {info.SavedFullPath}");
    }

    private void OnIncomingCompleted(TransferResult result)
    {
        Dispatcher.Invoke(() =>
        {
            ShowIncomingBanner(
                $"✓ Получено: {result.FilesTransferred} файл(ов), {FormatBytes(result.TotalBytes)} ({FormatSpeed(result.AverageBytesPerSecond)})",
                null,
                null,
                showOpen: true);
        });
    }

    private void OnIncomingFailed(string error)
    {
        Dispatcher.Invoke(() =>
            ShowIncomingBanner($"Ошибка приёма: {error}", null, null, false));
    }

    private void ShowIncomingBanner(string text, string? showPin, int? progressPct, bool showOpen)
    {
        IncomingBanner.Visibility = Visibility.Visible;
        IncomingTitleText.Text = text;
        if (!string.IsNullOrEmpty(showPin))
        {
            IncomingPinBadge.Visibility = Visibility.Visible;
            IncomingPinText.Text = showPin;
        }
        else
        {
            IncomingPinBadge.Visibility = Visibility.Collapsed;
        }

        if (progressPct is int pct)
        {
            IncomingProgressBar.Visibility = Visibility.Visible;
            IncomingProgressBar.Value = Math.Clamp(pct, 0, 100);
        }
        else
        {
            IncomingProgressBar.Visibility = Visibility.Collapsed;
        }

        OpenReceivedFolderButton.Visibility = showOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnDevicesUpdated(IReadOnlyList<DiscoveredDevice> devices)
    {
        Dispatcher.Invoke(() =>
        {
            if (_selectedDevice is not null)
            {
                _selectedDevice = devices.FirstOrDefault(d => d.FingerprintPrefixHex == _selectedDevice.FingerprintPrefixHex)
                                  ?? devices.FirstOrDefault();
            }
            else
            {
                _selectedDevice = devices.FirstOrDefault();
            }

            _deviceItems.Clear();
            foreach (var d in devices)
            {
                bool isSelected = _selectedDevice?.FingerprintPrefixHex == d.FingerprintPrefixHex;
                bool isPaired = IsDevicePaired(d);
                _deviceItems.Add(new DeviceItemVm(d, isSelected, isPaired));
            }

            DeviceStripBorder.Visibility = devices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            if (!_isQueueProcessing && !_isPairingOnly &&
                ViewPin.Visibility != Visibility.Visible &&
                ViewDone.Visibility != Visibility.Visible &&
                ViewTelemetry.Visibility != Visibility.Visible)
            {
                if (_selectedDevice is null)
                {
                    ViewSearch.Visibility = Visibility.Visible;
                    ViewDrop.Visibility = Visibility.Collapsed;
                    NetChipText.Text = "BLE SCANNING...";
                    StatusSquare.Background = (Brush)FindResource("AmberBrush");
                }
                else
                {
                    ViewSearch.Visibility = Visibility.Collapsed;
                    ViewDrop.Visibility = Visibility.Visible;
                    NetChipText.Text = "BLE READY • 4×TCP+TLS";
                    StatusSquare.Background = (Brush)FindResource("EmeraldBrush");
                    UpdateDropTargetStatus(_selectedDevice);
                }
            }
        });
    }

    private bool IsDevicePaired(DiscoveredDevice device) =>
        _trustStore.HasTrustedPrefix(device.FingerprintPrefixHex) || !device.PairingRequired;

    private void UpdateDropTargetStatus(DiscoveredDevice device)
    {
        bool isPaired = IsDevicePaired(device);
        DropTargetText.Text = $"Цель: {device.DeviceName} ({device.IpAddress})";

        if (isPaired)
        {
            PairStatusBadge.Background = new SolidColorBrush(Color.FromArgb(30, 16, 185, 129));
            PairStatusText.Text = "✓ Устройство спарено";
            PairStatusText.Foreground = (Brush)FindResource("EmeraldBrush");
            PairButton.Content = "Переспарить";
        }
        else
        {
            PairStatusBadge.Background = new SolidColorBrush(Color.FromArgb(35, 245, 158, 11));
            PairStatusText.Text = "Не спарено — можно спарить заранее";
            PairStatusText.Foreground = (Brush)FindResource("AmberBrush");
            PairButton.Content = "Спарить (PIN)";
        }
    }

    private void DeviceCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isQueueProcessing || _isPairingOnly || sender is not FrameworkElement { DataContext: DeviceItemVm vm })
            return;

        _selectedDevice = vm.Device;
        var current = _deviceItems.Select(i => i.Device).ToList();
        OnDevicesUpdated(current);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        // Always accept drops if a target device is known (even mid-transfer -> appends to queue!).
        if (_selectedDevice is null || _isPairingOnly)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            if (ViewDrop.Visibility == Visibility.Visible)
            {
                ViewDrop.BorderBrush = (Brush)FindResource("CyanBrush");
                ViewDrop.Background = new SolidColorBrush(Color.FromArgb(30, 56, 189, 248));
            }
        }
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        ViewDrop.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2D3B53"));
        ViewDrop.Background = (Brush)FindResource("SurfaceBrush");
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        Window_DragLeave(sender, e);
        if (_selectedDevice is null || _isPairingOnly)
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
            EnqueuePaths(paths);
    }

    private void PickFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "Выберите файлы для отправки" };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
            EnqueuePaths(dlg.FileNames);
    }

    private void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Выберите папку для отправки" };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrEmpty(dlg.FolderName))
            EnqueuePaths([dlg.FolderName]);
    }

    private void EnqueuePaths(IEnumerable<string> paths)
    {
        if (_selectedDevice is null)
            return;

        var files = PathSanitizer.ExpandInputs(paths);
        if (files.Count == 0)
            return;

        var target = _selectedDevice;
        bool useTurbo = TurboModeCheckBox.IsChecked == true;

        foreach (var file in files)
            _queueItems.Add(new QueuedFileVm(file, target, useTurbo));

        UpdateQueueSummary();
        ShowOnlyView(ViewTelemetry);

        if (!_isQueueProcessing)
            _ = ProcessQueueLoopAsync();
    }

    private async Task ProcessQueueLoopAsync()
    {
        if (_isQueueProcessing)
            return;

        _isQueueProcessing = true;
        AbortButton.Content = "Остановить";
        AbortButton.IsEnabled = true;
        AbortButton.Visibility = Visibility.Visible;
        BackFromQueueButton.Visibility = Visibility.Collapsed;

        try
        {
            while (true)
            {
                var next = _queueItems.FirstOrDefault(i => i.State == QueueItemState.Pending);
                if (next is null)
                    break;

                // Refresh target IP/port in case device reconnected since queuing.
                var liveTarget = _deviceItems
                    .Select(d => d.Device)
                    .FirstOrDefault(d => d.FingerprintPrefixHex == next.Target.FingerprintPrefixHex)
                    ?? next.Target;

                _transferCts?.Dispose();
                _transferCts = new CancellationTokenSource();
                var ct = _transferCts.Token;

                next.SetSending(0, 0);
                UpdateQueueSummary();

                _laneItems.Clear();
                SpeedText.Text = "0.0 MB/s";
                PercentText.Text = "0%";
                EtaText.Text = "--";
                OverallProgressBar.Value = 0;
                OverallTitleText.Text = next.FileName;
                OverallBytesText.Text = $"0 / {FormatBytes(next.InputFile.Size)}";
                StreamsHeaderText.Text = next.UseTurbo ? "STREAMS: 4×RAW-TCP TURBO (16 MB)" : "STREAMS: 4×TCP+TLS (16 MB)";
                NetChipText.Text = next.UseTurbo ? "TURBO • 4×RAW-TCP" : "TRANSFERRING • 4×TCP+TLS";

                var progress = new Progress<TransferProgressSnapshot>(snap =>
                {
                    UpdateTelemetryUi(snap);
                    next.SetSending(snap.Percent, snap.TotalBytesPerSecond);
                });
                var status = new Progress<string>(text =>
                {
                    OverallTitleText.Text = $"{next.FileName} — {text}";
                    NetChipText.Text = text.Length > 28 ? text[..28] + "…" : text;
                });

                try
                {
                    var result = await _sender.SendAsync(
                        liveTarget.IpAddress,
                        liveTarget.Port,
                        [next.InputFile],
                        requestPinAsync: RequestPinFromUserAsync,
                        progress: progress,
                        streamCount: HighSpeedSender.DefaultStreamCount,
                        chunkSize: HighSpeedSender.DefaultChunkSize,
                        cancellationToken: ct,
                        status: status,
                        usePlainDataStreams: next.UseTurbo);

                    next.SetCompleted(result.AverageBytesPerSecond, result.Elapsed);
                    ShowOnlyView(ViewTelemetry);
                }
                catch (OperationCanceledException)
                {
                    next.SetCancelled();
                    ShowOnlyView(ViewTelemetry);
                    // Stop draining remaining items when user clicks Stop.
                    break;
                }
                catch (Exception ex)
                {
                    OperonLog.Error($"queue item failed: {next.FileName}", ex);
                    string desc = OperonLog.Describe(ex);
                    next.SetFailed(desc);
                    OverallTitleText.Text = desc;
                    ShowOnlyView(ViewTelemetry);
                }
                finally
                {
                    UpdateQueueSummary();
                }
            }
        }
        finally
        {
            _isQueueProcessing = false;
            _transferCts?.Dispose();
            _transferCts = null;
            AbortButton.Visibility = Visibility.Collapsed;
            BackFromQueueButton.Visibility = Visibility.Visible;

            int failedCount = _queueItems.Count(i => i.State is QueueItemState.Failed or QueueItemState.Cancelled);
            NetChipText.Text = failedCount > 0 ? $"ОШИБОК: {failedCount}" : "ОЧЕРЕДЬ ЗАВЕРШЕНА";
            UpdateQueueSummary();
            OnDevicesUpdated(_deviceItems.Select(i => i.Device).ToList());
        }
    }

    private void RetryQueueItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: QueuedFileVm item })
            return;

        item.ResetToPending();
        UpdateQueueSummary();
        if (!_isQueueProcessing)
            _ = ProcessQueueLoopAsync();
    }

    private void RetryFailed_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _queueItems.Where(i => i.State is QueueItemState.Failed or QueueItemState.Cancelled))
            item.ResetToPending();

        UpdateQueueSummary();
        if (!_isQueueProcessing)
            _ = ProcessQueueLoopAsync();
    }

    private void RemoveQueueItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: QueuedFileVm item } || item.State == QueueItemState.Sending)
            return;

        _queueItems.Remove(item);
        UpdateQueueSummary();
        if (_queueItems.Count == 0 && !_isQueueProcessing)
            ResetToReady_Click(sender, e);
    }

    private void ClearCompleted_Click(object sender, RoutedEventArgs e)
    {
        var done = _queueItems.Where(i => i.State == QueueItemState.Completed).ToList();
        foreach (var item in done)
            _queueItems.Remove(item);

        UpdateQueueSummary();
        if (_queueItems.Count == 0 && !_isQueueProcessing)
            ResetToReady_Click(sender, e);
    }

    private void UpdateQueueSummary()
    {
        int total = _queueItems.Count;
        int done = _queueItems.Count(i => i.State == QueueItemState.Completed);
        int failed = _queueItems.Count(i => i.State is QueueItemState.Failed or QueueItemState.Cancelled);
        int pending = _queueItems.Count(i => i.State == QueueItemState.Pending);

        QueueSummaryText.Text = failed > 0
            ? $"ОЧЕРЕДЬ: {done}/{total} • ОШИБОК: {failed}"
            : $"ОЧЕРЕДЬ: {done}/{total}" + (pending > 0 ? $" • ЖДУТ: {pending}" : string.Empty);

        RetryFailedButton.Visibility = failed > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void PairDevice_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDevice is null || _isQueueProcessing || _isPairingOnly)
            return;

        var target = _selectedDevice;
        _isPairingOnly = true;
        _transferCts = new CancellationTokenSource();

        PairButton.IsEnabled = false;
        PairStatusText.Text = $"Подключение к {target.DeviceName}…";
        NetChipText.Text = "PAIRING...";

        var status = new Progress<string>(text =>
        {
            PairStatusText.Text = text;
            NetChipText.Text = text.Length > 28 ? text[..28] + "…" : text;
        });

        try
        {
            string pairedName = await _sender.PairAsync(
                target.IpAddress,
                target.Port,
                requestPinAsync: RequestPinFromUserAsync,
                cancellationToken: _transferCts.Token,
                status: status);

            DoneTitleText.Text = $"Устройство «{pairedName}» спарено";
            DoneTitleText.Foreground = (Brush)FindResource("EmeraldBrush");
            DoneSubText.Text = "Доверительный ключ сохранён. Теперь отправка файлов пойдёт сразу без PIN.";
            NetChipText.Text = "PAIRED";
            ShowOnlyView(ViewDone);
        }
        catch (OperationCanceledException)
        {
            ShowOnlyView(ViewDrop);
            UpdateDropTargetStatus(target);
            NetChipText.Text = "BLE READY • 4×TCP+TLS";
        }
        catch (Exception ex)
        {
            OperonLog.Error("manual pairing failed", ex);
            DoneTitleText.Text = "Ошибка спаривания";
            DoneTitleText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F43F5E"));
            DoneSubText.Text = $"{OperonLog.Describe(ex)}\n\nЛог: {OperonLog.CurrentPath}";
            NetChipText.Text = "ERROR";
            ShowOnlyView(ViewDone);
        }
        finally
        {
            _isPairingOnly = false;
            PairButton.IsEnabled = true;
            _transferCts?.Dispose();
            _transferCts = null;
            OnDevicesUpdated(_deviceItems.Select(i => i.Device).ToList());
        }
    }

    private Task<string?> RequestPinFromUserAsync(string serverDeviceName, CancellationToken ct)
    {
        return Dispatcher.InvokeAsync(() =>
        {
            _pinTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => _pinTcs.TrySetCanceled(ct));
            PinTitleText.Text = $"Подтвердите PIN для {serverDeviceName}";
            PinInputBox.Text = string.Empty;
            NetChipText.Text = "TLS HANDSHAKE • PIN";
            ShowOnlyView(ViewPin);
            PinInputBox.Focus();
            return _pinTcs.Task;
        }).Task.Unwrap();
    }

    private void ConfirmPin_Click(object sender, RoutedEventArgs e)
    {
        ShowOnlyView(_isQueueProcessing ? ViewTelemetry : ViewDrop);
        _pinTcs?.TrySetResult(PinInputBox.Text.Trim());
    }

    private void PinInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            ConfirmPin_Click(sender, e);
    }

    private void CancelPin_Click(object sender, RoutedEventArgs e)
    {
        _pinTcs?.TrySetResult(null);
    }

    private void AbortTransfer_Click(object sender, RoutedEventArgs e)
    {
        AbortButton.IsEnabled = false;
        AbortButton.Content = "Отмена…";
        _transferCts?.Cancel();
    }

    private void ResetToReady_Click(object sender, RoutedEventArgs e)
    {
        ShowOnlyView(_selectedDevice is null ? ViewSearch : ViewDrop);
        if (_selectedDevice is not null)
            UpdateDropTargetStatus(_selectedDevice);
        NetChipText.Text = _selectedDevice is null ? "BLE SCANNING..." : "BLE READY • 4×TCP+TLS";
    }

    private void UpdateTelemetryUi(TransferProgressSnapshot snap)
    {
        SpeedText.Text = FormatSpeed(snap.TotalBytesPerSecond);
        PercentText.Text = $"{snap.Percent}%";
        EtaText.Text = FormatEta(snap.EstimatedSecondsRemaining, snap.Percent);
        OverallBytesText.Text = $"{FormatBytes(snap.BytesTransferred)} / {FormatBytes(snap.TotalBytes)}";
        OverallProgressBar.Value = snap.Percent;
        ActiveFileText.Text = snap.CurrentFileName;

        // Update existing LaneItemVm instances in-place (avoids destroying & rebuilding WPF ProgressBars every tick).
        if (_laneItems.Count != snap.Lanes.Count)
        {
            _laneItems.Clear();
            foreach (var lane in snap.Lanes)
                _laneItems.Add(new LaneItemVm(lane));
        }
        else
        {
            for (int i = 0; i < snap.Lanes.Count; i++)
                _laneItems[i].Update(snap.Lanes[i]);
        }
    }

    private static string FormatEta(double seconds, int percent)
    {
        if (percent >= 100)
            return "0s";
        if (seconds < 0)
            return "--";
        if (seconds < 1.0)
            return "< 1s";
        int totalSec = (int)Math.Ceiling(seconds);
        if (totalSec < 60)
            return $"{totalSec}s";
        int mins = totalSec / 60;
        int remSec = totalSec % 60;
        return $"{mins}m {remSec:D2}s";
    }

    private void ShowOnlyView(UIElement view)
    {
        ViewSearch.Visibility = Visibility.Collapsed;
        ViewDrop.Visibility = Visibility.Collapsed;
        ViewPin.Visibility = Visibility.Collapsed;
        ViewTelemetry.Visibility = Visibility.Collapsed;
        ViewDone.Visibility = Visibility.Collapsed;
        view.Visibility = Visibility.Visible;
    }

    private static string FormatBytes(long bytes)
    {
        double mb = bytes / (1024.0 * 1024.0);
        return mb >= 1024.0 ? $"{mb / 1024.0:F2} GB" : $"{mb:F1} MB";
    }

    private static string FormatSpeed(double bytesPerSec) => $"{bytesPerSec / (1024.0 * 1024.0):F1} MB/s";

    protected override void OnClosed(EventArgs e)
    {
        _transferCts?.Cancel();
        StopDesktopReceiver();
        _discovery.Dispose();
        _identity.Dispose();
        base.OnClosed(e);
    }

    private enum QueueItemState
    {
        Pending,
        Sending,
        Completed,
        Failed,
        Cancelled
    }

    private sealed class QueuedFileVm : INotifyPropertyChanged
    {
        private QueueItemState _state = QueueItemState.Pending;
        private string _statusText = "В очереди";
        private string? _errorMessage;

        public event PropertyChangedEventHandler? PropertyChanged;

        public TransferInputFile InputFile { get; }
        public DiscoveredDevice Target { get; }
        public bool UseTurbo { get; }
        public string FileName { get; }
        public string SizeText { get; }

        public QueueItemState State => _state;
        public string StatusText => _statusText;
        public string? ErrorMessage => _errorMessage;

        public Brush StatusBrush => new SolidColorBrush((Color)ColorConverter.ConvertFromString(_state switch
        {
            QueueItemState.Completed => "#10B981",
            QueueItemState.Sending => "#38BDF8",
            QueueItemState.Failed => "#F43F5E",
            QueueItemState.Cancelled => "#F59E0B",
            _ => "#94A3B8"
        }));

        public Visibility RetryVisibility =>
            _state is QueueItemState.Failed or QueueItemState.Cancelled ? Visibility.Visible : Visibility.Collapsed;

        public Visibility RemoveVisibility =>
            _state == QueueItemState.Sending ? Visibility.Collapsed : Visibility.Visible;

        public QueuedFileVm(TransferInputFile inputFile, DiscoveredDevice target, bool useTurbo)
        {
            InputFile = inputFile;
            Target = target;
            UseTurbo = useTurbo;
            FileName = inputFile.RelativePath;
            SizeText = $"{FormatBytes(inputFile.Size)} → {target.DeviceName}";
        }

        public void SetSending(int pct, double bps)
        {
            _state = QueueItemState.Sending;
            _errorMessage = null;
            _statusText = bps > 0 ? $"{pct}% • {FormatSpeed(bps)}" : $"{pct}%";
            NotifyAll();
        }

        public void SetCompleted(double avgBps, TimeSpan elapsed)
        {
            _state = QueueItemState.Completed;
            _errorMessage = null;
            _statusText = $"✓ {elapsed.TotalSeconds:F1}s • {FormatSpeed(avgBps)}";
            NotifyAll();
        }

        public void SetFailed(string error)
        {
            _state = QueueItemState.Failed;
            _errorMessage = error;
            _statusText = error.Contains("Недостаточно места", StringComparison.OrdinalIgnoreCase)
                ? "✕ Нет места"
                : "✕ Ошибка";
            NotifyAll();
        }

        public void SetCancelled()
        {
            _state = QueueItemState.Cancelled;
            _errorMessage = "Остановлено пользователем";
            _statusText = "Отменено";
            NotifyAll();
        }

        public void ResetToPending()
        {
            _state = QueueItemState.Pending;
            _errorMessage = null;
            _statusText = "В очереди";
            NotifyAll();
        }

        private void NotifyAll()
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusBrush)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ErrorMessage)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RetryVisibility)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RemoveVisibility)));
        }
    }

    private sealed class DeviceItemVm
    {
        public DiscoveredDevice Device { get; }
        public string DeviceName => Device.DeviceName;
        public string Subtitle { get; }
        public Brush StatusBrush { get; }
        public Brush CardBackground { get; }
        public Brush CardBorder { get; }

        public DeviceItemVm(DiscoveredDevice device, bool isSelected, bool isPaired)
        {
            Device = device;
            string kindLabel = device.IsDesktop ? "ПК" : "Android";
            Subtitle = $"{kindLabel} • {device.IpAddress}:{device.Port} • {(isPaired ? "Спарено" : "Нужен PIN")}";
            StatusBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isPaired ? "#10B981" : "#F59E0B"));
            CardBackground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isSelected ? "#172538" : "#141A26"));
            CardBorder = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isSelected ? "#38BDF8" : "#243044"));
        }
    }

    private sealed class LaneItemVm : INotifyPropertyChanged
    {
        private string _laneLabel = string.Empty;
        private string _chunkLabel = "--";
        private int _chunkPercent;
        private string _speedLabel = "0% • 0.0 MB/s";

        public event PropertyChangedEventHandler? PropertyChanged;

        public string LaneLabel => _laneLabel;
        public string ChunkLabel => _chunkLabel;
        public int ChunkPercent => _chunkPercent;
        public string SpeedLabel => _speedLabel;

        public LaneItemVm(LaneProgress lane) => Update(lane);

        public void Update(LaneProgress lane)
        {
            string nextLane = $"TCP #{lane.LaneIndex}";
            string nextChunk = lane.CurrentChunkId > 0 ? $"#{lane.CurrentChunkId}" : "--";
            int nextPct = lane.ChunkPercent;
            string nextSpeed = $"{lane.ChunkPercent}% • {lane.BytesPerSecond / (1024.0 * 1024.0):F1} MB/s";

            if (_laneLabel != nextLane)
            {
                _laneLabel = nextLane;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LaneLabel)));
            }
            if (_chunkLabel != nextChunk)
            {
                _chunkLabel = nextChunk;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChunkLabel)));
            }
            if (_chunkPercent != nextPct)
            {
                _chunkPercent = nextPct;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChunkPercent)));
            }
            if (_speedLabel != nextSpeed)
            {
                _speedLabel = nextSpeed;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SpeedLabel)));
            }
        }
    }
}
