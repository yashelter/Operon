using System.Net;
using System.Net.Sockets;
using Android.App;
using Android.Bluetooth;
using Android.Bluetooth.LE;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.Net.Wifi;
using Android.OS;
using Operon.Core.Discovery;
using Operon.Core.Diagnostics;
using Operon.Core.Security;
using Operon.Core.Transfer;
using Java.Util;
using Debug = System.Diagnostics.Debug;
using NetIPAddress = System.Net.IPAddress;
using AndroidNet = global::Android.Net;

namespace Operon.Android.Services;

[Service(
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeConnectedDevice | ForegroundService.TypeDataSync)]
public sealed class OperonReceiveService : Service
{
    public const string ActionStart = "dev.operon.share.action.START";
    public const string ActionStop = "dev.operon.share.action.STOP";
    public const string ActionCancelTransfer = "dev.operon.share.action.CANCEL_TRANSFER";

    private const string ChannelStatusId = "operon_status";
    private const string ChannelProgressId = "operon_progress";
    private const string ChannelPinId = "operon_pin";

    private const int NotificationStatusId = 1001;
    private const int NotificationPinId = 1002;
    private const int NotificationResultId = 1003;

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);

    public static bool IsRunning { get; private set; }
    public static ushort ActivePort { get; private set; }
    public static string LastStatusText { get; private set; } = "Выключен";
    public static string? LastError { get; private set; }
    public static string? PendingPin { get; private set; }
    public static string? PendingPinDevice { get; private set; }
    public static event Action? StateChanged;

    private DeviceIdentity? _identity;
    private FileTrustStore? _trustStore;
    private HighSpeedReceiver? _receiver;
    private BluetoothLeAdvertiser? _bleAdvertiser;
    private BleAdvertiseCallback? _bleCallback;
    private UdpClient? _lanProbeUdp;
    private CancellationTokenSource? _serviceCts;
    private System.Threading.Timer? _idleTimer;

    private PowerManager.WakeLock? _wakeLock;
    private WifiManager.WifiLock? _wifiLock;
    private ConnectivityManager.NetworkCallback? _wifiNetworkCallback;
    private bool _isReceiving;
    private long _lastNotifUpdateMs;

    public static void ClearLastError()
    {
        LastError = null;
        StateChanged?.Invoke();
    }

    public static string GetFriendlyDeviceName(Context context)
    {
        try
        {
            bool canReadBtName = !OperatingSystem.IsAndroidVersionAtLeast(31) ||
                                 context.CheckSelfPermission(global::Android.Manifest.Permission.BluetoothConnect) == Permission.Granted;
            if (canReadBtName)
            {
                var btMgr = (BluetoothManager?)context.GetSystemService(BluetoothService);
                string? btName = btMgr?.Adapter?.Name;
                if (!string.IsNullOrWhiteSpace(btName))
                    return btName.Trim();
            }
        }
        catch { }

        try
        {
            string? settingsName = global::Android.Provider.Settings.Global.GetString(
                context.ContentResolver,
                global::Android.Provider.Settings.Global.DeviceName);
            if (!string.IsNullOrWhiteSpace(settingsName))
                return settingsName.Trim();
        }
        catch { }

        return Build.Model ?? "Android";
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        EnsureNotificationChannels();
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        string? action = intent?.Action;
        if (action == ActionStop)
        {
            StopSelfCompletely();
            return StartCommandResult.NotSticky;
        }

        if (action == ActionCancelTransfer)
        {
            // Restart receiver session cleanly to abort active transfer while staying ready.
            ReleaseActiveTransferLocks();
            UpdateStatusNotification("Ожидание отправки с ПК");
            return StartCommandResult.Sticky;
        }

        if (!IsRunning)
        {
            try
            {
                StartReceiverPipeline();
            }
            catch (Exception ex)
            {
                OperonLog.Error("receiver pipeline failed to start", ex);
                LastError = OperonLog.Describe(ex);
                LastStatusText = "Ошибка запуска";

                // Satisfy the startForeground() contract before stopping, otherwise Android kills the app.
                var failNotif = BuildStatusNotification("Не удалось запустить приём", LastError);
                if (OperatingSystem.IsAndroidVersionAtLeast(29))
                    StartForeground(NotificationStatusId, failNotif, ForegroundService.TypeConnectedDevice | ForegroundService.TypeDataSync);
                else
                    StartForeground(NotificationStatusId, failNotif);

                StopSelfCompletely();
                StateChanged?.Invoke();
                return StartCommandResult.NotSticky;
            }
        }

        return StartCommandResult.Sticky;
    }

    private void StartReceiverPipeline()
    {
        _serviceCts = new CancellationTokenSource();

        string appDir = FilesDir!.AbsolutePath;
        OperonLog.Configure(System.IO.Path.Combine(appDir, "operon.log"));
        LastError = null;
        PendingPin = null;
        PendingPinDevice = null;
        string stageDir = System.IO.Path.Combine(CacheDir!.AbsolutePath, "operon_stage");
        Directory.CreateDirectory(stageDir);

        string deviceName = GetFriendlyDeviceName(this);
        OperonLog.Info($"[android] deviceName='{deviceName}'");
        _identity = DeviceIdentity.LoadOrCreate(System.IO.Path.Combine(appDir, "android.pfx"), deviceName);
        _trustStore = new FileTrustStore(System.IO.Path.Combine(appDir, "trusted_peers.json"));

        _receiver = new HighSpeedReceiver(_identity, _trustStore, deviceName, stageDir);
        _receiver.PairingPinGenerated += OnPairingPinGenerated;
        _receiver.PeerPaired += _ => StateChanged?.Invoke();
        _receiver.TransferProgressChanged += OnTransferProgressChanged;
        _receiver.FileReceived += OnFileReceived;
        _receiver.TransferCompleted += OnTransferCompleted;
        _receiver.TransferFailed += OnTransferFailed;

        // Bind process sockets to the physical Wi-Fi network (NOT_VPN) so TCP SYN-ACK and data
        // route directly over wlan0 instead of being captured by an active Android VPN (tun0).
        BindProcessToPhysicalWifi();

        NetIPAddress? wifiIp = GetLocalWifiIpAddress();
        _receiver.Start(wifiIp ?? NetIPAddress.Any, port: 0);
        ActivePort = _receiver.ListeningPort;

        OperonLog.Info($"[android] selected LAN IP={wifiIp?.ToString() ?? "none"} port={ActivePort}");
        if (wifiIp is not null)
            StartBleAdvertising(wifiIp, ActivePort, deviceName);

        if (wifiIp is not null)
            StartLanProbeResponder(deviceName, wifiIp, ActivePort);

        IsRunning = true;
        LastStatusText = wifiIp is not null ? $"{wifiIp}:{ActivePort}" : $"Нет Wi-Fi (:{ActivePort})";

        string statusSub = wifiIp is not null
            ? $"LAN {wifiIp}:{ActivePort} • автовыкл 10 мин"
            : $"Wi-Fi не найден (:{ActivePort}) • включите Wi-Fi";
        var notif = BuildStatusNotification("Ожидание отправки с ПК", statusSub);
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            StartForeground(NotificationStatusId, notif, ForegroundService.TypeConnectedDevice | ForegroundService.TypeDataSync);
        }
        else
        {
            StartForeground(NotificationStatusId, notif);
        }

        ResetIdleTimer();
        StateChanged?.Invoke();
    }

    private void OnPairingPinGenerated(string pcName, string pin)
    {
        ResetIdleTimer();
        PendingPin = pin;
        PendingPinDevice = pcName;
        StateChanged?.Invoke();
        OperonLog.Info($"[android] pairing PIN shown for '{pcName}'");

        var nm = (NotificationManager?)GetSystemService(NotificationService);
        if (nm is null) return;

        var openIntent = new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
        var openPending = PendingIntent.GetActivity(this, 3, openIntent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        var builder = new Notification.Builder(this, ChannelPinId)
            .SetSmallIcon(Resource.Drawable.ic_operon_tile)
            .SetContentTitle($"Спаривание: PIN {pin}")
            .SetContentText($"Введите этот PIN на ПК «{pcName}»")
            .SetStyle(new Notification.BigTextStyle().BigText($"Введите PIN {pin} в окне Operon на ПК «{pcName}», чтобы разрешить передачу файлов."))
            .SetCategory(Notification.CategoryMessage)
            .SetContentIntent(openPending)
            .SetAutoCancel(true);

        nm.Notify(NotificationPinId, builder.Build());
    }

    private void ClearPendingPin()
    {
        if (PendingPin is null)
            return;
        PendingPin = null;
        PendingPinDevice = null;
        (GetSystemService(NotificationService) as NotificationManager)?.Cancel(NotificationPinId);
        StateChanged?.Invoke();
    }

    private void OnTransferProgressChanged(TransferProgressSnapshot snap)
    {
        if (!_isReceiving)
        {
            _isReceiving = true;
            _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            AcquireActiveTransferLocks();
            ClearPendingPin();
        }

        long nowMs = SystemClock.ElapsedRealtime();
        if (nowMs - _lastNotifUpdateMs < 240 && snap.Percent < 100)
            return;
        _lastNotifUpdateMs = nowMs;

        var nm = (NotificationManager?)GetSystemService(NotificationService);
        if (nm is null) return;

        double speedMb = snap.TotalBytesPerSecond / (1024.0 * 1024.0);
        double sentMb = snap.BytesTransferred / (1024.0 * 1024.0);
        double totalMb = snap.TotalBytes / (1024.0 * 1024.0);

        string title = string.IsNullOrEmpty(snap.CurrentFileName)
            ? $"Приём файлов ({snap.Percent}%)"
            : $"Приём: {snap.CurrentFileName}";
        string text = $"{sentMb:F1} / {totalMb:F1} MB • {speedMb:F1} MB/s";

        var cancelIntent = new Intent(this, typeof(OperonReceiveService)).SetAction(ActionCancelTransfer);
        var cancelPending = PendingIntent.GetService(this, 2, cancelIntent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        var builder = new Notification.Builder(this, ChannelProgressId)
            .SetSmallIcon(Resource.Drawable.ic_operon_tile)
            .SetContentTitle(title)
            .SetContentText(text)
            .SetOnlyAlertOnce(true)
            .SetOngoing(true)
            .SetProgress(100, snap.Percent, false)
            .AddAction(new Notification.Action.Builder(null, "Отмена", cancelPending).Build());

        nm.Notify(NotificationStatusId, builder.Build());
        LastStatusText = $"{snap.Percent}% • {speedMb:F1} MB/s";
        StateChanged?.Invoke();
    }

    private void OnFileReceived(ReceivedFileInfo file)
    {
        MediaStoreSaver.PublishToDownloads(this, file);
    }

    private void OnTransferCompleted(TransferResult result)
    {
        _isReceiving = false;
        ClearPendingPin();
        ReleaseActiveTransferLocks();
        ResetIdleTimer();

        var nm = (NotificationManager?)GetSystemService(NotificationService);
        if (nm is not null)
        {
            double mb = result.TotalBytes / (1024.0 * 1024.0);
            double avg = result.AverageBytesPerSecond / (1024.0 * 1024.0);

            var doneNotif = new Notification.Builder(this, ChannelStatusId)
                .SetSmallIcon(Resource.Drawable.ic_operon_tile)
                .SetContentTitle($"Получено {result.FilesTransferred} файл(ов) ({mb:F1} MB)")
                .SetContentText($"Скорость {avg:F1} MB/s → Download/Operon")
                .SetAutoCancel(true)
                .Build();
            nm.Notify(NotificationResultId, doneNotif);

            nm.Notify(NotificationStatusId, BuildStatusNotification("Ожидание отправки с ПК", $"LAN :{ActivePort} • автовыкл 10 мин"));
        }

        LastStatusText = $"Готово ({result.FilesTransferred} ф.)";
        StateChanged?.Invoke();
    }

    private void OnTransferFailed(string error)
    {
        Debug.WriteLine($"[Operon.Android] Transfer error: {error}");
        _isReceiving = false;
        ReleaseActiveTransferLocks();
        ResetIdleTimer();
        ClearPendingPin();

        LastError = error;
        LastStatusText = "Ошибка приёма";
        var nm = (NotificationManager?)GetSystemService(NotificationService);
        if (nm is not null)
        {
            var failNotif = new Notification.Builder(this, ChannelStatusId)
                .SetSmallIcon(Resource.Drawable.ic_operon_tile)
                .SetContentTitle("Ошибка приёма / спаривания")
                .SetContentText(error.Length > 120 ? error[..120] + "…" : error)
                .SetStyle(new Notification.BigTextStyle().BigText(error))
                .SetAutoCancel(true)
                .Build();
            nm.Notify(NotificationResultId, failNotif);
        }

        UpdateStatusNotification("Ожидание отправки с ПК");
        StateChanged?.Invoke();
    }

    private void StartBleAdvertising(NetIPAddress wifiIp, ushort port, string deviceName)
    {
        try
        {
            var btMgr = (BluetoothManager?)GetSystemService(BluetoothService);
            var adapter = btMgr?.Adapter;
            _bleAdvertiser = adapter?.BluetoothLeAdvertiser;
            if (_bleAdvertiser is null || _identity is null)
                return;

            var flags = _trustStore?.GetAll().Count == 0 ? BleBeaconFlags.PairingRequired : BleBeaconFlags.None;
            byte[] serviceData = BleBeaconData.EncodeServiceData(wifiIp, port, _identity.GetFingerprintPrefix(), flags);
            var uuid = ParcelUuid.FromString("0000FD9F-0000-1000-8000-00805F9B34FB");

            var settings = new AdvertiseSettings.Builder()
                .SetAdvertiseMode(AdvertiseMode.LowLatency)!
                .SetTxPowerLevel(AdvertiseTx.PowerHigh)!
                .SetConnectable(false)!
                .Build();

            var advData = new AdvertiseData.Builder()
                .SetIncludeDeviceName(false)!
                .AddServiceData(uuid, serviceData)!
                .Build();

            var scanResp = new AdvertiseData.Builder()
                .SetIncludeDeviceName(true)!
                .Build();

            _bleCallback = new BleAdvertiseCallback();
            _bleAdvertiser.StartAdvertising(settings, advData, scanResp, _bleCallback);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Operon.Android] BLE advertising unavailable: {ex.Message}");
        }
    }

    private void StartLanProbeResponder(string deviceName, NetIPAddress ip, ushort port)
    {
        try
        {
            _lanProbeUdp = new UdpClient(BleBeaconData.LanProbePort) { EnableBroadcast = true };
            var token = _serviceCts!.Token;
            _ = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested && _lanProbeUdp is not null)
                {
                    try
                    {
                        var recv = await _lanProbeUdp.ReceiveAsync(token).ConfigureAwait(false);
                        if (!LanDiscoveryProtocol.IsProbeRequest(recv.Buffer) || _identity is null)
                            continue;

                        var flags = _trustStore?.GetAll().Count == 0 ? BleBeaconFlags.PairingRequired : BleBeaconFlags.None;
                        var beacon = new BleBeaconData(
                            BleBeaconData.CurrentVersion,
                            flags,
                            ip,
                            port,
                            _identity.GetFingerprintPrefix(),
                            deviceName);
                        byte[] resp = LanDiscoveryProtocol.BuildProbeResponse(beacon);
                        await _lanProbeUdp.SendAsync(resp, resp.Length, recv.RemoteEndPoint).ConfigureAwait(false);
                    }
                    catch (System.OperationCanceledException) { break; }
                    catch { }
                }
            }, token);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Operon.Android] LAN UDP probe bind error: {ex.Message}");
        }
    }

    private void BindProcessToPhysicalWifi()
    {
        try
        {
            var cm = (ConnectivityManager?)GetSystemService(ConnectivityService);
            if (cm is null)
                return;

            var ready = new ManualResetEventSlim(false);
            var callback = new WifiBindCallback(cm, ready);
            var request = new NetworkRequest.Builder()
                .AddTransportType(TransportType.Wifi)!
                .AddCapability(NetCapability.NotVpn)!
                .Build()!;

            _wifiNetworkCallback = callback;
            cm.RequestNetwork(request, callback);
            ready.Wait(500);
            ready.Dispose();
        }
        catch (Exception ex)
        {
            OperonLog.Error("[android] BindProcessToPhysicalWifi failed", ex);
        }
    }

    private void UnbindProcessFromWifi()
    {
        try
        {
            var cm = (ConnectivityManager?)GetSystemService(ConnectivityService);
            if (cm is null)
                return;

            cm.BindProcessToNetwork(null);
            if (_wifiNetworkCallback is not null)
            {
                cm.UnregisterNetworkCallback(_wifiNetworkCallback);
                _wifiNetworkCallback = null;
            }
        }
        catch { }
    }

    private NetIPAddress? GetLocalWifiIpAddress()
    {
        var candidates = new List<NetworkInterfaceCandidate>();

        // 1. Enumerate physical OS network interfaces (immune to ActiveNetwork pointing at VPN tun0!).
        try
        {
            var ifaces = Java.Net.NetworkInterface.NetworkInterfaces;
            while (ifaces is not null && ifaces.HasMoreElements)
            {
                if (ifaces.NextElement() is not Java.Net.NetworkInterface iface)
                    continue;
                if (!iface.IsUp || iface.IsLoopback)
                    continue;

                string name = iface.Name ?? string.Empty;
                var addrs = iface.InetAddresses;
                while (addrs is not null && addrs.HasMoreElements)
                {
                    if (addrs.NextElement() is Java.Net.Inet4Address v4 &&
                        !v4.IsLoopbackAddress &&
                        v4.HostAddress is not null &&
                        NetIPAddress.TryParse(v4.HostAddress, out var parsed))
                    {
                        candidates.Add(new NetworkInterfaceCandidate(name, parsed, IsUp: true));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            OperonLog.Error("[android] Java NetworkInterface scan failed", ex);
        }

        var selected = LanIpSelector.SelectBestLanIpv4(candidates);
        if (selected is not null)
            return selected;

        // 2. Fallback: ConnectivityManager active Wi-Fi network ONLY if it is NOT a VPN.
        try
        {
            var cm = (ConnectivityManager?)GetSystemService(ConnectivityService);
            var active = cm?.ActiveNetwork;
            if (cm is not null && active is not null)
            {
                var caps = cm.GetNetworkCapabilities(active);
                if (caps is not null &&
                    caps.HasTransport(TransportType.Wifi) &&
                    !caps.HasTransport(TransportType.Vpn))
                {
                    var link = cm.GetLinkProperties(active);
                    if (link?.LinkAddresses is not null)
                    {
                        foreach (var la in link.LinkAddresses)
                        {
                            if (la.Address is Java.Net.Inet4Address v4 && !v4.IsLoopbackAddress && v4.HostAddress is not null &&
                                NetIPAddress.TryParse(v4.HostAddress, out var parsed))
                            {
                                candidates.Add(new NetworkInterfaceCandidate(link.InterfaceName ?? "wlan0", parsed, IsUp: true));
                            }
                        }
                    }
                }
            }
        }
        catch { }

        return LanIpSelector.SelectBestLanIpv4(candidates);
    }

    private void AcquireActiveTransferLocks()
    {
        try
        {
            var pm = (PowerManager?)GetSystemService(PowerService);
            _wakeLock ??= pm?.NewWakeLock(WakeLockFlags.Partial, "Operon:TransferWakeLock");
            if (_wakeLock is { IsHeld: false })
                _wakeLock.Acquire(30 * 60 * 1000L);

            var wm = (WifiManager?)GetSystemService(WifiService);
            var wifiMode = OperatingSystem.IsAndroidVersionAtLeast(29) ? WifiMode.FullLowLatency : WifiMode.FullHighPerf;
            _wifiLock ??= wm?.CreateWifiLock(wifiMode, "Operon:TransferWifiLock");
            if (_wifiLock is { IsHeld: false })
                _wifiLock.Acquire();
        }
        catch { }
    }

    private void ReleaseActiveTransferLocks()
    {
        try
        {
            if (_wakeLock is { IsHeld: true }) _wakeLock.Release();
            if (_wifiLock is { IsHeld: true }) _wifiLock.Release();
        }
        catch { }
    }

    private void ResetIdleTimer()
    {
        _idleTimer?.Dispose();
        _idleTimer = new System.Threading.Timer(_ => StopSelfCompletely(), null, IdleTimeout, Timeout.InfiniteTimeSpan);
    }

    private void UpdateStatusNotification(string title)
    {
        var nm = (NotificationManager?)GetSystemService(NotificationService);
        nm?.Notify(NotificationStatusId, BuildStatusNotification(title, $"LAN :{ActivePort} • автовыкл 10 мин"));
    }

    private Notification BuildStatusNotification(string title, string text)
    {
        var stopIntent = new Intent(this, typeof(OperonReceiveService)).SetAction(ActionStop);
        var stopPending = PendingIntent.GetService(this, 1, stopIntent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        return new Notification.Builder(this, ChannelStatusId)
            .SetSmallIcon(Resource.Drawable.ic_operon_tile)
            .SetContentTitle(title)
            .SetContentText(text)
            .SetOngoing(true)
            .AddAction(new Notification.Action.Builder(null, "Выключить", stopPending).Build())
            .Build();
    }

    private void EnsureNotificationChannels()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.O)
            return;

        var nm = (NotificationManager?)GetSystemService(NotificationService);
        if (nm is null) return;

        nm.CreateNotificationChannel(new NotificationChannel(ChannelStatusId, "Статус приёмника", NotificationImportance.Low));
        nm.CreateNotificationChannel(new NotificationChannel(ChannelProgressId, "Прогресс передачи", NotificationImportance.Low));
        nm.CreateNotificationChannel(new NotificationChannel(ChannelPinId, "Код спаривания", NotificationImportance.High));
    }

    private void StopSelfCompletely()
    {
        Cleanup();
        StopForeground(StopForegroundFlags.Remove);
        StopSelf();
    }

    public override void OnDestroy()
    {
        Cleanup();
        base.OnDestroy();
    }

    private void Cleanup()
    {
        if (!IsRunning && _receiver is null)
            return;

        IsRunning = false;
        ActivePort = 0;
        LastStatusText = "Выключен";

        _idleTimer?.Dispose();
        _idleTimer = null;
        _serviceCts?.Cancel();
        ReleaseActiveTransferLocks();
        UnbindProcessFromWifi();

        try
        {
            if (_bleAdvertiser is not null && _bleCallback is not null)
                _bleAdvertiser.StopAdvertising(_bleCallback);
        }
        catch { }

        _lanProbeUdp?.Dispose();
        _lanProbeUdp = null;

        if (_receiver is not null)
        {
            _ = _receiver.DisposeAsync();
            _receiver = null;
        }

        _identity?.Dispose();
        _identity = null;
        StateChanged?.Invoke();
    }

    private sealed class BleAdvertiseCallback : AdvertiseCallback
    {
        public override void OnStartFailure(AdvertiseFailure errorCode)
        {
            Debug.WriteLine($"[Operon.Android] BLE advertise failed: {errorCode}");
        }
    }

    private sealed class WifiBindCallback(ConnectivityManager cm, ManualResetEventSlim ready)
        : ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(Network network)
        {
            base.OnAvailable(network);
            try
            {
                bool bound = cm.BindProcessToNetwork(network);
                OperonLog.Info($"[android] bound process to physical Wi-Fi network (ok={bound})");
            }
            catch (Exception ex)
            {
                OperonLog.Error("[android] BindProcessToNetwork threw", ex);
            }
            finally
            {
                try { ready.Set(); } catch { }
            }
        }

        public override void OnLost(Network network)
        {
            base.OnLost(network);
            try { cm.BindProcessToNetwork(null); } catch { }
        }
    }
}
