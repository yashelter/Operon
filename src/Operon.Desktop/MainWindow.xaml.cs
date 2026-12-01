using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Operon.Core.Diagnostics;
using Operon.Core.Security;
using Operon.Core.Transfer;
using Operon.Core.Updates;
using Operon.Desktop.Discovery;

namespace Operon.Desktop;

public partial class MainWindow : Window
{
    private readonly DeviceIdentity _identity;
    private readonly FileTrustStore _trustStore;
    private readonly DeviceDiscoveryService _discovery;
    private readonly HighSpeedSender _sender;

    private readonly ObservableCollection<DeviceItemVm> _deviceItems = new();
    private readonly ObservableCollection<LaneItemVm> _laneItems = new();

    private DiscoveredDevice? _selectedDevice;
    private CancellationTokenSource? _transferCts;
    private TaskCompletionSource<string?>? _pinTcs;
    private AvailableUpdate? _pendingUpdate;
    private bool _isTransferring;
    private bool _isUpdating;

    public MainWindow()
    {
        InitializeComponent();

        string dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Operon");

        OperonLog.Configure(Path.Combine(dataDir, "logs", "operon.log"));
        _identity = DeviceIdentity.LoadOrCreate(Path.Combine(dataDir, "desktop.pfx"), Environment.MachineName);
        _trustStore = new FileTrustStore(Path.Combine(dataDir, "trusted_peers.json"));
        _sender = new HighSpeedSender(_identity, _trustStore, Environment.MachineName);

        DevicesItemsControl.ItemsSource = _deviceItems;
        LanesItemsControl.ItemsSource = _laneItems;

        _discovery = new DeviceDiscoveryService();
        _discovery.DevicesUpdated += OnDevicesUpdated;
        _discovery.Start();

        var asm = Assembly.GetExecutingAssembly();
        var currentVer = GitHubReleaseUpdater.GetAssemblyVersion(asm);
        FooterLeftText.Text = _discovery.IsBleAvailable
            ? "BLE WATCHER + LAN PROBE ACTIVE"
            : "LAN PROBE ACTIVE (NO BLE RADIO)";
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
                {
                    await Dispatcher.InvokeAsync(() => FooterRightText.Text = $"v{currentVer} • Актуальна");
                }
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
            {
                await Dispatcher.InvokeAsync(() => FooterRightText.Text = $"v{currentVer} • Ошибка проверки");
            }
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

            if (!_isTransferring && ViewPin.Visibility != Visibility.Visible && ViewDone.Visibility != Visibility.Visible)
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
        DropTargetText.Text = $"Цель: {device.DeviceName} ({device.IpAddress}) • Download/Operon";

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
        if (_isTransferring || sender is not FrameworkElement { DataContext: DeviceItemVm vm })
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
        if (_selectedDevice is null || _isTransferring)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            ViewDrop.BorderBrush = (Brush)FindResource("CyanBrush");
            ViewDrop.Background = new SolidColorBrush(Color.FromArgb(30, 56, 189, 248));
        }
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        ViewDrop.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2D3B53"));
        ViewDrop.Background = (Brush)FindResource("SurfaceBrush");
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        Window_DragLeave(sender, e);
        if (_selectedDevice is null || _isTransferring)
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
            await StartTransferAsync(paths);
    }

    private async void PickFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "Выберите файлы для отправки" };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
            await StartTransferAsync(dlg.FileNames);
    }

    private async void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Выберите папку для отправки" };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrEmpty(dlg.FolderName))
            await StartTransferAsync([dlg.FolderName]);
    }

    private async void PairDevice_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDevice is null || _isTransferring)
            return;

        var target = _selectedDevice;
        _isTransferring = true;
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
            _isTransferring = false;
            PairButton.IsEnabled = true;
            _transferCts?.Dispose();
            _transferCts = null;
            OnDevicesUpdated(_deviceItems.Select(i => i.Device).ToList());
        }
    }

    private async Task StartTransferAsync(IEnumerable<string> paths)
    {
        if (_selectedDevice is null || _isTransferring)
            return;

        var files = PathSanitizer.ExpandInputs(paths);
        if (files.Count == 0)
            return;

        var target = _selectedDevice;
        _isTransferring = true;
        _transferCts = new CancellationTokenSource();

        bool useTurbo = TurboModeCheckBox.IsChecked == true;
        ShowOnlyView(ViewTelemetry);
        _laneItems.Clear();
        SpeedText.Text = "0.0 MB/s";
        PercentText.Text = "0%";
        EtaText.Text = "--";
        StreamsHeaderText.Text = useTurbo ? "STREAMS: 4×RAW-TCP TURBO (16 MB)" : "STREAMS: 4×TCP+TLS (16 MB)";
        NetChipText.Text = useTurbo ? "TURBO • 4×RAW-TCP" : "TRANSFERRING • 4×TCP+TLS";
        OverallTitleText.Text = $"Передача на {target.DeviceName} • {files.Count} файл(ов)";
        OverallBytesText.Text = $"0 / {FormatBytes(files.Sum(f => f.Size))}";
        OverallProgressBar.Value = 0;

        var progress = new Progress<TransferProgressSnapshot>(UpdateTelemetryUi);
        var status = new Progress<string>(text =>
        {
            OverallTitleText.Text = text;
            NetChipText.Text = text.Length > 28 ? text[..28] + "…" : text;
        });

        try
        {
            var result = await _sender.SendAsync(
                target.IpAddress,
                target.Port,
                files,
                requestPinAsync: RequestPinFromUserAsync,
                progress: progress,
                streamCount: HighSpeedSender.DefaultStreamCount,
                chunkSize: HighSpeedSender.DefaultChunkSize,
                cancellationToken: _transferCts.Token,
                status: status,
                usePlainDataStreams: useTurbo);

            DoneTitleText.Text = $"Доставлено за {result.Elapsed.TotalSeconds:F1} сек";
            DoneTitleText.Foreground = (Brush)FindResource("EmeraldBrush");
            DoneSubText.Text = $"{result.FilesTransferred} файл(ов) • {FormatBytes(result.TotalBytes)} • Avg {FormatSpeed(result.AverageBytesPerSecond)} • XxHash64 Verified";
            NetChipText.Text = "VERIFIED • XXHASH64";
            ShowOnlyView(ViewDone);
        }
        catch (OperationCanceledException)
        {
            DoneTitleText.Text = "Передача отменена";
            DoneTitleText.Foreground = (Brush)FindResource("AmberBrush");
            DoneSubText.Text = "Соединение закрыто пользователем.";
            ShowOnlyView(ViewDone);
        }
        catch (Exception ex)
        {
            OperonLog.Error("transfer failed", ex);
            DoneTitleText.Text = "Ошибка передачи";
            DoneTitleText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F43F5E"));
            DoneSubText.Text = $"{OperonLog.Describe(ex)}\n\nЛог: {OperonLog.CurrentPath}";
            NetChipText.Text = "ERROR";
            ShowOnlyView(ViewDone);
        }
        finally
        {
            _isTransferring = false;
            _transferCts?.Dispose();
            _transferCts = null;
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
        ShowOnlyView(ViewTelemetry);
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
        _discovery.Dispose();
        _identity.Dispose();
        base.OnClosed(e);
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
            Subtitle = $"{device.IpAddress}:{device.Port} • {(isPaired ? "Спарено" : "Нужен PIN")}";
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
