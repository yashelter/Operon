using System.Net;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.Net.Wifi;
using Android.OS;
using Operon.Core.Diagnostics;
using Operon.Core.Discovery;
using Operon.Core.Security;
using Operon.Core.Transfer;
using AndroidUri = global::Android.Net.Uri;
using NetIPAddress = System.Net.IPAddress;

namespace Operon.Android.Services;

[Service(
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeConnectedDevice | ForegroundService.TypeDataSync)]
public sealed class OperonSendService : Service
{
    public const string ActionSend = "dev.operon.share.action.SEND";
    public const string ActionCancel = "dev.operon.share.action.SEND_CANCEL";

    private const string ChannelSendId = "operon_send";
    private const int NotificationSendId = 2001;
    private const int NotificationSendResultId = 2002;

    private static readonly object PendingLock = new();
    private static SendRequest? PendingRequest;
    private static TaskCompletionSource<string?>? PinTcs;

    public static bool IsSending { get; private set; }
    public static int ProgressPercent { get; private set; }
    public static string StatusText { get; private set; } = string.Empty;
    public static string? LastError { get; private set; }
    public static string? AwaitingPinForDevice { get; private set; }
    public static event Action? StateChanged;

    private CancellationTokenSource? _sendCts;
    private PowerManager.WakeLock? _wakeLock;
    private WifiManager.WifiLock? _wifiLock;
    private long _lastNotifMs;

    public sealed record SendRequest(
        NetIPAddress TargetIp,
        ushort TargetPort,
        string TargetName,
        IReadOnlyList<AndroidUri> Uris,
        bool UseTurbo);

    public static void StartSend(Context context, SendRequest request)
    {
        lock (PendingLock)
            PendingRequest = request;

        var intent = new Intent(context, typeof(OperonSendService)).SetAction(ActionSend);
        context.StartForegroundService(intent);
    }

    public static void Cancel(Context context)
    {
        var intent = new Intent(context, typeof(OperonSendService)).SetAction(ActionCancel);
        context.StartService(intent);
    }

    public static void SubmitPin(string? pin)
    {
        TaskCompletionSource<string?>? tcs;
        lock (PendingLock)
        {
            tcs = PinTcs;
            PinTcs = null;
            AwaitingPinForDevice = null;
        }
        tcs?.TrySetResult(pin);
        StateChanged?.Invoke();
    }

    public static void ClearError()
    {
        LastError = null;
        StateChanged?.Invoke();
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            var nm = (NotificationManager?)GetSystemService(NotificationService);
            nm?.CreateNotificationChannel(new NotificationChannel(ChannelSendId, "Отправка файлов", NotificationImportance.Low));
        }
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == ActionCancel)
        {
            _sendCts?.Cancel();
            SubmitPin(null);
            return StartCommandResult.NotSticky;
        }

        SendRequest? request;
        lock (PendingLock)
        {
            request = PendingRequest;
            PendingRequest = null;
        }

        if (request is null || IsSending)
        {
            if (!IsSending)
                StopSelf();
            return StartCommandResult.NotSticky;
        }

        StartForegroundWithNotification($"Отправка на {request.TargetName}…", "Подготовка файлов…", 0, ongoing: true);
        _ = RunSendPipelineAsync(request);
        return StartCommandResult.NotSticky;
    }

    private async Task RunSendPipelineAsync(SendRequest request)
    {
        IsSending = true;
        LastError = null;
        ProgressPercent = 0;
        StatusText = $"Подключение к {request.TargetName}…";
        _sendCts = new CancellationTokenSource();
        var ct = _sendCts.Token;
        StateChanged?.Invoke();

        AcquireLocks();
        ConnectivityManager? cm = null;
        ConnectivityManager.NetworkCallback? wifiCallback = null;

        try
        {
            string appDir = FilesDir!.AbsolutePath;
            OperonLog.Configure(System.IO.Path.Combine(appDir, "operon.log"));

            string deviceName = OperonReceiveService.GetFriendlyDeviceName(this);
            using var identity = DeviceIdentity.LoadOrCreate(System.IO.Path.Combine(appDir, "android.pfx"), deviceName);
            var trustStore = new FileTrustStore(System.IO.Path.Combine(appDir, "trusted_peers.json"));

            // Ensure traffic routes over physical Wi-Fi (NOT_VPN) when a VPN is active.
            cm = (ConnectivityManager?)GetSystemService(ConnectivityService);
            if (cm is not null)
            {
                var ready = new ManualResetEventSlim(false);
                wifiCallback = new WifiBindCallback(cm, ready);
                var netReq = new NetworkRequest.Builder()
                    .AddTransportType(TransportType.Wifi)!
                    .AddCapability(NetCapability.NotVpn)!
                    .Build()!;
                cm.RequestNetwork(netReq, wifiCallback);
                ready.Wait(400);
                ready.Dispose();
            }

            var sources = new List<IOutgoingFileSource>();
            foreach (var uri in request.Uris)
            {
                var src = ContentUriFileSource.TryFromUri(this, uri);
                if (src is not null)
                    sources.Add(src);
            }

            if (sources.Count == 0)
                throw new InvalidOperationException("Не удалось прочитать ни один из выбранных файлов.");

            var sender = new HighSpeedSender(identity, trustStore, deviceName);
            var progress = new Progress<TransferProgressSnapshot>(snap =>
            {
                ProgressPercent = snap.Percent;
                double mbps = snap.TotalBytesPerSecond / (1024.0 * 1024.0);
                StatusText = $"{snap.Percent}% • {mbps:F1} MB/s • {snap.CurrentFileName}";
                StateChanged?.Invoke();

                long nowMs = SystemClock.ElapsedRealtime();
                if (nowMs - _lastNotifMs >= 250 || snap.Percent >= 100)
                {
                    _lastNotifMs = nowMs;
                    UpdateNotification($"Отправка на {request.TargetName}", StatusText, snap.Percent, ongoing: true);
                }
            });

            var status = new Progress<string>(text =>
            {
                StatusText = text;
                StateChanged?.Invoke();
            });

            var result = await sender.SendAsync(
                request.TargetIp,
                request.TargetPort,
                sources,
                requestPinAsync: RequestPinAsync,
                progress: progress,
                streamCount: HighSpeedSender.DefaultStreamCount,
                chunkSize: HighSpeedSender.DefaultChunkSize,
                cancellationToken: ct,
                status: status,
                usePlainDataStreams: request.UseTurbo).ConfigureAwait(false);

            double avgMb = result.AverageBytesPerSecond / (1024.0 * 1024.0);
            double totalMb = result.TotalBytes / (1024.0 * 1024.0);
            StatusText = $"✓ Отправлено {result.FilesTransferred} файл(ов) ({totalMb:F1} MB • {avgMb:F1} MB/s)";
            ProgressPercent = 100;
            ShowResultNotification($"Отправлено на {request.TargetName}", $"{result.FilesTransferred} файл(ов), {totalMb:F1} MB • {avgMb:F1} MB/s");
        }
        catch (System.OperationCanceledException)
        {
            StatusText = "Отправка отменена";
        }
        catch (Exception ex)
        {
            OperonLog.Error("[android-send] failed", ex);
            LastError = OperonLog.Describe(ex);
            StatusText = "Ошибка отправки";
            ShowResultNotification("Ошибка отправки", LastError);
        }
        finally
        {
            try
            {
                if (cm is not null && wifiCallback is not null)
                {
                    cm.BindProcessToNetwork(null);
                    cm.UnregisterNetworkCallback(wifiCallback);
                }
            }
            catch { }

            SubmitPin(null);
            ReleaseLocks();
            IsSending = false;
            _sendCts?.Dispose();
            _sendCts = null;
            StateChanged?.Invoke();

            StopForeground(StopForegroundFlags.Remove);
            StopSelf();
        }
    }

    private Task<string?> RequestPinAsync(string peerName, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ct.Register(() => tcs.TrySetCanceled(ct));

        lock (PendingLock)
        {
            PinTcs = tcs;
            AwaitingPinForDevice = peerName;
        }

        StatusText = $"Введите PIN с устройства «{peerName}»";
        StateChanged?.Invoke();
        ShowResultNotification($"Нужен PIN для «{peerName}»", "Откройте Operon, чтобы ввести 6-значный PIN");
        return tcs.Task;
    }

    private void StartForegroundWithNotification(string title, string text, int pct, bool ongoing)
    {
        var notif = BuildNotification(title, text, pct, ongoing);
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            StartForeground(NotificationSendId, notif, ForegroundService.TypeConnectedDevice | ForegroundService.TypeDataSync);
        else
            StartForeground(NotificationSendId, notif);
    }

    private void UpdateNotification(string title, string text, int pct, bool ongoing)
    {
        var nm = (NotificationManager?)GetSystemService(NotificationService);
        nm?.Notify(NotificationSendId, BuildNotification(title, text, pct, ongoing));
    }

    private Notification BuildNotification(string title, string text, int pct, bool ongoing)
    {
        var cancelIntent = new Intent(this, typeof(OperonSendService)).SetAction(ActionCancel);
        var cancelPending = PendingIntent.GetService(this, 11, cancelIntent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        return new Notification.Builder(this, ChannelSendId)
            .SetSmallIcon(Resource.Drawable.ic_operon_tile)
            .SetContentTitle(title)
            .SetContentText(text)
            .SetOnlyAlertOnce(true)
            .SetOngoing(ongoing)
            .SetProgress(100, Math.Clamp(pct, 0, 100), pct == 0)
            .AddAction(new Notification.Action.Builder(null, "Отмена", cancelPending).Build())
            .Build();
    }

    private void ShowResultNotification(string title, string text)
    {
        var openIntent = new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
        var openPending = PendingIntent.GetActivity(this, 12, openIntent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        var notif = new Notification.Builder(this, ChannelSendId)
            .SetSmallIcon(Resource.Drawable.ic_operon_tile)
            .SetContentTitle(title)
            .SetContentText(text)
            .SetStyle(new Notification.BigTextStyle().BigText(text))
            .SetContentIntent(openPending)
            .SetAutoCancel(true)
            .Build();

        (GetSystemService(NotificationService) as NotificationManager)?.Notify(NotificationSendResultId, notif);
    }

    private void AcquireLocks()
    {
        try
        {
            var pm = (PowerManager?)GetSystemService(PowerService);
            _wakeLock ??= pm?.NewWakeLock(WakeLockFlags.Partial, "Operon:SendWakeLock");
            if (_wakeLock is { IsHeld: false })
                _wakeLock.Acquire(4L * 60 * 60 * 1000L);

            var wm = (WifiManager?)GetSystemService(WifiService);
            var mode = OperatingSystem.IsAndroidVersionAtLeast(29) ? WifiMode.FullLowLatency : WifiMode.FullHighPerf;
            _wifiLock ??= wm?.CreateWifiLock(mode, "Operon:SendWifiLock");
            if (_wifiLock is { IsHeld: false })
                _wifiLock.Acquire();
        }
        catch { }
    }

    private void ReleaseLocks()
    {
        try
        {
            if (_wakeLock is { IsHeld: true }) _wakeLock.Release();
            if (_wifiLock is { IsHeld: true }) _wifiLock.Release();
        }
        catch { }
    }

    private sealed class WifiBindCallback(ConnectivityManager cm, ManualResetEventSlim ready)
        : ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(Network network)
        {
            base.OnAvailable(network);
            try { cm.BindProcessToNetwork(network); } catch { }
            finally { try { ready.Set(); } catch { } }
        }
    }
}
