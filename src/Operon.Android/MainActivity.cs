using System.Reflection;
using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Android.Views;
using Android.Widget;
using Operon.Android.Providers;
using Operon.Android.Services;
using Operon.Core.Security;
using Operon.Core.Updates;

namespace Operon.Android;

[Activity(Label = "@string/app_name", MainLauncher = true)]
public sealed class MainActivity : Activity
{
    private const int RequestPermissionsCode = 4001;

    private TextView? _statusText;
    private Button? _toggleButton;
    private Button? _updateButton;
    private TextView? _updateStatusText;
    private TextView? _trustedText;
    private TextView? _pinText;
    private TextView? _errorText;

    private AvailableUpdate? _pendingUpdate;
    private bool _isUpdating;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var root = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical
        };
        root.SetBackgroundColor(Color.ParseColor("#0E121A"));
        root.SetPadding(48, 72, 48, 48);

        var title = new TextView(this)
        {
            Text = $"OPERON RECEIVER  v{GetCurrentVersionName()}",
            TextSize = 20f
        };
        title.SetTextColor(Color.ParseColor("#38BDF8"));
        title.SetTypeface(null, TypefaceStyle.Bold);
        root.AddView(title);

        var subtitle = new TextView(this)
        {
            Text = "Основное управление — через плитку «Operon» в шторке быстрых настроек. Это окно нужно для выдачи разрешений, обновлений и просмотра доверенных ПК.",
            TextSize = 14f
        };
        subtitle.SetTextColor(Color.ParseColor("#94A3B8"));
        subtitle.SetPadding(0, 16, 0, 28);
        root.AddView(subtitle);

        _statusText = new TextView(this)
        {
            TextSize = 15f
        };
        _statusText.SetTextColor(Color.ParseColor("#F1F5F9"));
        _statusText.SetPadding(0, 0, 0, 20);
        root.AddView(_statusText);

        _pinText = new TextView(this)
        {
            TextSize = 22f,
            Visibility = ViewStates.Gone,
            Gravity = GravityFlags.Center
        };
        _pinText.SetTextColor(Color.ParseColor("#38BDF8"));
        _pinText.SetTypeface(null, TypefaceStyle.Bold);
        _pinText.SetBackgroundColor(Color.ParseColor("#0A0D14"));
        _pinText.SetPadding(24, 28, 24, 28);
        root.AddView(_pinText);

        _errorText = new TextView(this)
        {
            TextSize = 12f,
            Visibility = ViewStates.Gone
        };
        _errorText.SetTextColor(Color.ParseColor("#F43F5E"));
        _errorText.SetPadding(0, 12, 0, 12);
        root.AddView(_errorText);

        _toggleButton = new Button(this)
        {
            Text = "Включить приёмник"
        };
        _toggleButton.SetBackgroundColor(Color.ParseColor("#38BDF8"));
        _toggleButton.SetTextColor(Color.ParseColor("#041019"));
        _toggleButton.Click += (_, _) => ToggleService();
        root.AddView(_toggleButton);

        var permButton = new Button(this)
        {
            Text = "Проверить разрешения (BLE / Уведомления)"
        };
        permButton.SetBackgroundColor(Color.ParseColor("#1E2636"));
        permButton.SetTextColor(Color.ParseColor("#F1F5F9"));
        permButton.LayoutParameters = TopMarginParams(20);
        permButton.Click += (_, _) => RequestMissingPermissions();
        root.AddView(permButton);

        _updateStatusText = new TextView(this)
        {
            Text = "Проверка обновлений GitHub...",
            TextSize = 13f
        };
        _updateStatusText.SetTextColor(Color.ParseColor("#94A3B8"));
        _updateStatusText.SetPadding(0, 32, 0, 12);
        root.AddView(_updateStatusText);

        _updateButton = new Button(this)
        {
            Text = "Проверить обновления"
        };
        _updateButton.SetBackgroundColor(Color.ParseColor("#1E2636"));
        _updateButton.SetTextColor(Color.ParseColor("#F1F5F9"));
        _updateButton.Click += async (_, _) => await HandleUpdateButtonAsync();
        root.AddView(_updateButton);

        _trustedText = new TextView(this)
        {
            TextSize = 13f
        };
        _trustedText.SetTextColor(Color.ParseColor("#94A3B8"));
        _trustedText.SetPadding(0, 32, 0, 0);
        root.AddView(_trustedText);

        SetContentView(root);
        RequestMissingPermissions();
        _ = CheckForUpdateAsync();
    }

    protected override void OnResume()
    {
        base.OnResume();
        OperonReceiveService.StateChanged += OnServiceStateChanged;
        RefreshUi();
    }

    protected override void OnPause()
    {
        OperonReceiveService.StateChanged -= OnServiceStateChanged;
        base.OnPause();
    }

    private void OnServiceStateChanged() => RunOnUiThread(RefreshUi);

    private void RefreshUi()
    {
        if (_statusText is null || _toggleButton is null || _trustedText is null)
            return;

        bool running = OperonReceiveService.IsRunning;
        _statusText.Text = running
            ? $"Статус: ВКЛ ({OperonReceiveService.LastStatusText})"
            : "Статус: ВЫКЛ (0% расхода батареи)";
        _toggleButton.Text = running ? "Выключить приёмник" : "Включить приёмник";

        string? pin = OperonReceiveService.PendingPin;
        if (_pinText is not null)
        {
            _pinText.Visibility = pin is null ? ViewStates.Gone : ViewStates.Visible;
            if (pin is not null)
                _pinText.Text = $"PIN для спаривания\n{pin[..3]} {pin[3..]}\nПК: {OperonReceiveService.PendingPinDevice}";
        }

        string? error = OperonReceiveService.LastError;
        if (_errorText is not null)
        {
            _errorText.Visibility = string.IsNullOrEmpty(error) ? ViewStates.Gone : ViewStates.Visible;
            _errorText.Text = string.IsNullOrEmpty(error) ? string.Empty : $"Последняя ошибка: {error}";
        }

        var trustStore = new FileTrustStore(System.IO.Path.Combine(FilesDir!.AbsolutePath, "trusted_peers.json"));
        var peers = trustStore.GetAll();
        _trustedText.Text = peers.Count == 0
            ? "Доверенные ПК: пока нет (при первом подключении потребуется PIN из уведомления)."
            : "Доверенные ПК:\n" + string.Join("\n", peers.Select(p => $"• {p.DeviceName} ({p.Fingerprint[..8]}…)"));
    }

    private string GetCurrentVersionName()
    {
        try
        {
            var info = PackageManager?.GetPackageInfo(PackageName!, 0);
            return string.IsNullOrWhiteSpace(info?.VersionName) ? "1.0.0" : info.VersionName;
        }
        catch
        {
            return "1.0.0";
        }
    }

    private async Task CheckForUpdateAsync()
    {
        try
        {
            string repo = GitHubReleaseUpdater.GetConfiguredRepository(Assembly.GetExecutingAssembly());
            string current = GetCurrentVersionName();
            var update = await GitHubReleaseUpdater.CheckLatestAsync(
                repo,
                current,
                GitHubReleaseUpdater.SelectAndroidApkAsset).ConfigureAwait(false);

            RunOnUiThread(() =>
            {
                _pendingUpdate = update;
                if (_updateStatusText is null || _updateButton is null)
                    return;

                if (update is null)
                {
                    _updateStatusText.Text = $"Установлена последняя версия ({current})";
                    _updateButton.Text = "Проверить обновления";
                    _updateButton.SetBackgroundColor(Color.ParseColor("#1E2636"));
                    _updateButton.SetTextColor(Color.ParseColor("#F1F5F9"));
                }
                else
                {
                    _updateStatusText.Text = $"Доступно обновление: {update.TagName} ({update.Asset.Size / (1024.0 * 1024.0):F1} МБ)";
                    _updateButton.Text = $"Установить {update.TagName}";
                    _updateButton.SetBackgroundColor(Color.ParseColor("#10B981"));
                    _updateButton.SetTextColor(Color.ParseColor("#041019"));
                }
            });
        }
        catch
        {
            RunOnUiThread(() =>
            {
                if (_updateStatusText is not null)
                    _updateStatusText.Text = "Не удалось проверить обновления (нет сети)";
            });
        }
    }

    private async Task HandleUpdateButtonAsync()
    {
        if (_isUpdating)
            return;

        if (_pendingUpdate is null)
        {
            if (_updateStatusText is not null)
                _updateStatusText.Text = "Проверка GitHub Releases...";
            await CheckForUpdateAsync();
            return;
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(26) && PackageManager?.CanRequestPackageInstalls() == false)
        {
            if (_updateStatusText is not null)
                _updateStatusText.Text = "Разрешите установку из этого источника и нажмите «Установить» ещё раз";
            var settingsIntent = new Intent(Settings.ActionManageUnknownAppSources, global::Android.Net.Uri.Parse($"package:{PackageName}"));
            StartActivity(settingsIntent);
            return;
        }

        _isUpdating = true;
        if (_updateButton is not null)
            _updateButton.Enabled = false;

        try
        {
            string updateDir = System.IO.Path.Combine(CacheDir!.AbsolutePath, "updates");
            const string fileName = "operon-update.apk";
            string apkPath = System.IO.Path.Combine(updateDir, fileName);

            var progress = new Progress<int>(pct => RunOnUiThread(() =>
            {
                if (_updateStatusText is not null)
                    _updateStatusText.Text = $"Загрузка {_pendingUpdate.TagName}: {pct}%";
                if (_updateButton is not null)
                    _updateButton.Text = $"{pct}%";
            }));

            await GitHubReleaseUpdater.DownloadAssetAsync(_pendingUpdate.Asset, apkPath, progress).ConfigureAwait(false);

            RunOnUiThread(() =>
            {
                if (_updateStatusText is not null)
                    _updateStatusText.Text = "Запуск установщика Android...";

                var apkUri = ApkFileProvider.GetApkUri(fileName);
                var installIntent = new Intent(Intent.ActionView);
                installIntent.SetDataAndType(apkUri, "application/vnd.android.package-archive");
                installIntent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
                StartActivity(installIntent);
            });
        }
        catch (Exception ex)
        {
            RunOnUiThread(() =>
            {
                if (_updateStatusText is not null)
                    _updateStatusText.Text = $"Ошибка обновления: {ex.Message}";
            });
        }
        finally
        {
            _isUpdating = false;
            RunOnUiThread(() =>
            {
                if (_updateButton is not null)
                {
                    _updateButton.Enabled = true;
                    _updateButton.Text = _pendingUpdate is null ? "Проверить обновления" : $"Установить {_pendingUpdate.TagName}";
                }
            });
        }
    }

    private void ToggleService()
    {
        if (OperonReceiveService.IsRunning)
        {
            StartService(new Intent(this, typeof(OperonReceiveService)).SetAction(OperonReceiveService.ActionStop));
        }
        else
        {
            RequestMissingPermissions();
            StartForegroundService(new Intent(this, typeof(OperonReceiveService)).SetAction(OperonReceiveService.ActionStart));
        }
    }

    private void RequestMissingPermissions()
    {
        var needed = new List<string>();
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            if (CheckSelfPermission(Manifest.Permission.BluetoothAdvertise) != Permission.Granted)
                needed.Add(Manifest.Permission.BluetoothAdvertise);
            if (CheckSelfPermission(Manifest.Permission.BluetoothConnect) != Permission.Granted)
                needed.Add(Manifest.Permission.BluetoothConnect);
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            if (CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted)
                needed.Add(Manifest.Permission.PostNotifications);
        }
        if (!OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            if (CheckSelfPermission(Manifest.Permission.WriteExternalStorage) != Permission.Granted)
                needed.Add(Manifest.Permission.WriteExternalStorage);
        }

        if (needed.Count > 0)
            RequestPermissions(needed.ToArray(), RequestPermissionsCode);
    }

    private static LinearLayout.LayoutParams TopMarginParams(int topMargin) =>
        new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = topMargin
        };
}
