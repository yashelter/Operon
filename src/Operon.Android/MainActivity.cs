using System.Reflection;
using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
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

    private TextView? _deviceNameChip;
    private View? _statusDot;
    private TextView? _statusBadgeText;
    private TextView? _statusDetailText;
    private Button? _toggleButton;

    private LinearLayout? _pinCard;
    private TextView? _pinCodeText;
    private TextView? _pinPcText;

    private LinearLayout? _errorCard;
    private TextView? _errorText;

    private TextView? _permStatusText;
    private Button? _permButton;

    private TextView? _updateStatusText;
    private Button? _updateButton;

    private LinearLayout? _trustedListLayout;

    private AvailableUpdate? _pendingUpdate;
    private bool _isUpdating;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var scroll = new ScrollView(this)
        {
            FillViewport = true
        };
        scroll.SetBackgroundColor(Color.ParseColor("#0E121A"));

        var root = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical
        };
        root.SetPadding(Dp(18), Dp(20), Dp(18), Dp(28));
        scroll.AddView(root, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // Handle edge-to-edge safe insets (Android 15/16+) so content never hides behind status/nav bars.
        scroll.SetOnApplyWindowInsetsListener(new SystemBarsInsetListener(root, Dp(18), Dp(14), Dp(18), Dp(24)));

        // --- Header ---
        var headerRow = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal
        };
        headerRow.SetGravity(GravityFlags.CenterVertical);
        root.AddView(headerRow, MarginBottom(Dp(16)));

        var titleCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var titleRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        titleRow.SetGravity(GravityFlags.CenterVertical);

        var logoDot = new View(this);
        logoDot.Background = CreateRoundedDrawable("#10B981", null, 4);
        var dotLp = new LinearLayout.LayoutParams(Dp(10), Dp(10)) { RightMargin = Dp(10) };
        titleRow.AddView(logoDot, dotLp);

        var title = new TextView(this) { Text = "OPERON", TextSize = 20f };
        title.SetTextColor(Color.ParseColor("#F1F5F9"));
        title.SetTypeface(null, TypefaceStyle.Bold);
        titleRow.AddView(title);

        var verPill = new TextView(this)
        {
            Text = $"v{GetCurrentVersionName()}",
            TextSize = 11f
        };
        verPill.SetTextColor(Color.ParseColor("#38BDF8"));
        verPill.SetTypeface(Typeface.Monospace, TypefaceStyle.Bold);
        verPill.Background = CreateRoundedDrawable("#16283D", null, 6);
        verPill.SetPadding(Dp(8), Dp(3), Dp(8), Dp(3));
        var verLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = Dp(10)
        };
        titleRow.AddView(verPill, verLp);
        titleCol.AddView(titleRow);

        _deviceNameChip = new TextView(this)
        {
            Text = $"Устройство: {OperonReceiveService.GetFriendlyDeviceName(this)}",
            TextSize = 12.5f
        };
        _deviceNameChip.SetTextColor(Color.ParseColor("#94A3B8"));
        _deviceNameChip.SetPadding(0, Dp(4), 0, 0);
        titleCol.AddView(_deviceNameChip);

        headerRow.AddView(titleCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        // --- PIN Pairing Card (visible when PC connects) ---
        _pinCard = CreateCard("#0F2337", "#38BDF8");
        _pinCard.Visibility = ViewStates.Gone;
        var pinHeader = new TextView(this) { Text = "КОД СПАРИВАНИЯ (PIN)", TextSize = 11.5f };
        pinHeader.SetTextColor(Color.ParseColor("#38BDF8"));
        pinHeader.SetTypeface(Typeface.Monospace, TypefaceStyle.Bold);
        _pinCard.AddView(pinHeader);

        _pinCodeText = new TextView(this) { TextSize = 34f, Gravity = GravityFlags.Center };
        _pinCodeText.SetTextColor(Color.ParseColor("#F1F5F9"));
        _pinCodeText.SetTypeface(Typeface.Monospace, TypefaceStyle.Bold);
        _pinCodeText.SetPadding(0, Dp(8), 0, Dp(6));
        _pinCard.AddView(_pinCodeText);

        _pinPcText = new TextView(this) { TextSize = 13f, Gravity = GravityFlags.Center };
        _pinPcText.SetTextColor(Color.ParseColor("#CBD5E1"));
        _pinCard.AddView(_pinPcText);
        root.AddView(_pinCard, MarginBottom(Dp(12)));

        // --- Error Card (visible on last error) ---
        _errorCard = CreateCard("#2A121B", "#F43F5E");
        _errorCard.Visibility = ViewStates.Gone;
        var errTitle = new TextView(this) { Text = "Ошибка приёма", TextSize = 13f };
        errTitle.SetTextColor(Color.ParseColor("#FDA4AF"));
        errTitle.SetTypeface(null, TypefaceStyle.Bold);
        _errorCard.AddView(errTitle);

        _errorText = new TextView(this) { TextSize = 12f };
        _errorText.SetTextColor(Color.ParseColor("#FECDD3"));
        _errorText.SetPadding(0, Dp(4), 0, Dp(10));
        _errorCard.AddView(_errorText);

        var clearErrBtn = CreateStyledButton("Скрыть", "#3B1824", "#FECDD3", "#F43F5E");
        clearErrBtn.Click += (_, _) => OperonReceiveService.ClearLastError();
        _errorCard.AddView(clearErrBtn);
        root.AddView(_errorCard, MarginBottom(Dp(12)));

        // --- Receiver Status Card ---
        var receiverCard = CreateCard("#141A26", "#243044");
        var statusRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        statusRow.SetGravity(GravityFlags.CenterVertical);

        _statusDot = new View(this);
        _statusDot.Background = CreateRoundedDrawable("#64748B", null, 99);
        statusRow.AddView(_statusDot, new LinearLayout.LayoutParams(Dp(9), Dp(9)) { RightMargin = Dp(8) });

        _statusBadgeText = new TextView(this) { Text = "ВЫКЛЮЧЕН", TextSize = 13f };
        _statusBadgeText.SetTextColor(Color.ParseColor("#F1F5F9"));
        _statusBadgeText.SetTypeface(null, TypefaceStyle.Bold);
        statusRow.AddView(_statusBadgeText);
        receiverCard.AddView(statusRow);

        _statusDetailText = new TextView(this)
        {
            Text = "Фоновый расход батареи 0%. Для быстрого запуска добавьте плитку «Operon» в шторку быстрых настроек.",
            TextSize = 12.5f
        };
        _statusDetailText.SetTextColor(Color.ParseColor("#94A3B8"));
        _statusDetailText.SetPadding(0, Dp(6), 0, Dp(14));
        receiverCard.AddView(_statusDetailText);

        _toggleButton = CreateStyledButton("Включить приёмник", "#38BDF8", "#041019", null);
        _toggleButton.Click += (_, _) => ToggleService();
        receiverCard.AddView(_toggleButton);
        root.AddView(receiverCard, MarginBottom(Dp(12)));

        // --- Permissions Card ---
        var permCard = CreateCard("#141A26", "#243044");
        var permTitle = new TextView(this) { Text = "Разрешения (BLE и уведомления)", TextSize = 13.5f };
        permTitle.SetTextColor(Color.ParseColor("#F1F5F9"));
        permTitle.SetTypeface(null, TypefaceStyle.Bold);
        permCard.AddView(permTitle);

        _permStatusText = new TextView(this) { TextSize = 12.5f };
        _permStatusText.SetPadding(0, Dp(4), 0, Dp(10));
        permCard.AddView(_permStatusText);

        _permButton = CreateStyledButton("Выдать разрешения", "#1E2636", "#F1F5F9", "#2D3748");
        _permButton.Click += (_, _) => RequestMissingPermissions();
        permCard.AddView(_permButton);
        root.AddView(permCard, MarginBottom(Dp(12)));

        // --- Trusted PCs Card ---
        var trustedCard = CreateCard("#141A26", "#243044");
        var trustedTitle = new TextView(this) { Text = "Доверенные ПК", TextSize = 13.5f };
        trustedTitle.SetTextColor(Color.ParseColor("#F1F5F9"));
        trustedTitle.SetTypeface(null, TypefaceStyle.Bold);
        trustedTitle.SetPadding(0, 0, 0, Dp(8));
        trustedCard.AddView(trustedTitle);

        _trustedListLayout = new LinearLayout(this) { Orientation = Orientation.Vertical };
        trustedCard.AddView(_trustedListLayout);
        root.AddView(trustedCard, MarginBottom(Dp(12)));

        // --- Updates Card ---
        var updateCard = CreateCard("#141A26", "#243044");
        var updateTitle = new TextView(this) { Text = "Обновления (GitHub Releases)", TextSize = 13.5f };
        updateTitle.SetTextColor(Color.ParseColor("#F1F5F9"));
        updateTitle.SetTypeface(null, TypefaceStyle.Bold);
        updateCard.AddView(updateTitle);

        _updateStatusText = new TextView(this) { Text = "Проверка обновлений…", TextSize = 12.5f };
        _updateStatusText.SetTextColor(Color.ParseColor("#94A3B8"));
        _updateStatusText.SetPadding(0, Dp(4), 0, Dp(12));
        updateCard.AddView(_updateStatusText);

        _updateButton = CreateStyledButton("Проверить обновления", "#1E2636", "#F1F5F9", "#2D3748");
        _updateButton.Click += async (_, _) => await HandleUpdateButtonAsync();
        updateCard.AddView(_updateButton);
        root.AddView(updateCard);

        SetContentView(scroll);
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

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        RefreshUi();
    }

    private void OnServiceStateChanged() => RunOnUiThread(RefreshUi);

    private void RefreshUi()
    {
        if (_deviceNameChip is not null)
            _deviceNameChip.Text = $"Bluetooth-имя: {OperonReceiveService.GetFriendlyDeviceName(this)}";

        bool running = OperonReceiveService.IsRunning;
        if (_statusDot is not null)
            _statusDot.Background = CreateRoundedDrawable(running ? "#10B981" : "#64748B", null, 99);
        if (_statusBadgeText is not null)
            _statusBadgeText.Text = running ? $"ПРИЁМ ВКЛЮЧЁН ({OperonReceiveService.LastStatusText})" : "ПРИЁМ ВЫКЛЮЧЕН";
        if (_statusDetailText is not null)
        {
            _statusDetailText.Text = running
                ? "Телефон виден ПК по BLE и LAN. Сохранение в Download/Operon. Автовыключение через 10 мин простоя."
                : "Фоновый расход батареи 0%. Включайте приём здесь или через плитку «Operon» в шторке быстрых настроек.";
        }
        if (_toggleButton is not null)
        {
            _toggleButton.Text = running ? "Выключить приёмник" : "Включить приёмник";
            _toggleButton.Background = CreateRoundedDrawable(running ? "#1E2636" : "#38BDF8", running ? "#334155" : null, 10);
            _toggleButton.SetTextColor(Color.ParseColor(running ? "#F1F5F9" : "#041019"));
        }

        string? pin = OperonReceiveService.PendingPin;
        if (_pinCard is not null && _pinCodeText is not null && _pinPcText is not null)
        {
            _pinCard.Visibility = pin is null ? ViewStates.Gone : ViewStates.Visible;
            if (pin is not null)
            {
                _pinCodeText.Text = pin.Length == 6 ? $"{pin[..3]} {pin[3..]}" : pin;
                _pinPcText.Text = $"Введите этот код в окне Operon на ПК «{OperonReceiveService.PendingPinDevice}»";
            }
        }

        string? error = OperonReceiveService.LastError;
        if (_errorCard is not null && _errorText is not null)
        {
            _errorCard.Visibility = string.IsNullOrEmpty(error) ? ViewStates.Gone : ViewStates.Visible;
            _errorText.Text = error ?? string.Empty;
        }

        bool permsOk = ArePermissionsGranted();
        if (_permStatusText is not null && _permButton is not null)
        {
            _permStatusText.Text = permsOk
                ? "✓ Все нужные разрешения выданы (Bluetooth-имя, BLE-маячок, уведомления)."
                : "⚠ Выдайте разрешения, чтобы телефон определялся по Bluetooth и показывал PIN.";
            _permStatusText.SetTextColor(Color.ParseColor(permsOk ? "#10B981" : "#F59E0B"));
            _permButton.Visibility = permsOk ? ViewStates.Gone : ViewStates.Visible;
        }

        RefreshTrustedList();
    }

    private void RefreshTrustedList()
    {
        if (_trustedListLayout is null)
            return;

        _trustedListLayout.RemoveAllViews();
        var trustStore = new FileTrustStore(System.IO.Path.Combine(FilesDir!.AbsolutePath, "trusted_peers.json"));
        var peers = trustStore.GetAll();

        if (peers.Count == 0)
        {
            var empty = new TextView(this)
            {
                Text = "Пока нет спаренных ПК. Нажмите «Спарить (PIN)» на компьютере или просто отправьте файл.",
                TextSize = 12.5f
            };
            empty.SetTextColor(Color.ParseColor("#64748B"));
            _trustedListLayout.AddView(empty);
            return;
        }

        foreach (var peer in peers)
        {
            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            row.SetGravity(GravityFlags.CenterVertical);
            row.Background = CreateRoundedDrawable("#0E121A", "#1E293B", 10);
            row.SetPadding(Dp(12), Dp(10), Dp(10), Dp(10));

            var infoCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
            var nameTxt = new TextView(this) { Text = peer.DeviceName, TextSize = 13.5f };
            nameTxt.SetTextColor(Color.ParseColor("#F1F5F9"));
            nameTxt.SetTypeface(null, TypefaceStyle.Bold);
            infoCol.AddView(nameTxt);

            var fpTxt = new TextView(this) { Text = $"Ключ: {peer.Fingerprint[..12]}…", TextSize = 11f };
            fpTxt.SetTextColor(Color.ParseColor("#64748B"));
            fpTxt.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
            infoCol.AddView(fpTxt);

            row.AddView(infoCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

            var revokeBtn = CreateStyledButton("Удалить", "#2A1520", "#FDA4AF", "#7F1D1D");
            revokeBtn.TextSize = 11.5f;
            revokeBtn.SetPadding(Dp(12), Dp(6), Dp(12), Dp(6));
            revokeBtn.SetMinimumHeight(0);
            revokeBtn.Click += (_, _) =>
            {
                trustStore.Revoke(peer.Fingerprint);
                RefreshTrustedList();
            };
            row.AddView(revokeBtn);

            _trustedListLayout.AddView(row, MarginBottom(Dp(8)));
        }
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
                    _updateStatusText.Text = $"Установлена последняя версия (v{current})";
                    _updateButton.Text = "Проверить обновления";
                    _updateButton.Background = CreateRoundedDrawable("#1E2636", "#2D3748", 10);
                    _updateButton.SetTextColor(Color.ParseColor("#F1F5F9"));
                }
                else
                {
                    _updateStatusText.Text = $"Доступно обновление: {update.TagName} ({update.Asset.Size / (1024.0 * 1024.0):F1} МБ)";
                    _updateButton.Text = $"Установить {update.TagName}";
                    _updateButton.Background = CreateRoundedDrawable("#10B981", null, 10);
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
                _updateStatusText.Text = "Проверка GitHub Releases…";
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
                    _updateStatusText.Text = "Запуск установщика Android…";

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

    private bool ArePermissionsGranted()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            if (CheckSelfPermission(Manifest.Permission.BluetoothAdvertise) != Permission.Granted ||
                CheckSelfPermission(Manifest.Permission.BluetoothConnect) != Permission.Granted)
                return false;
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            if (CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted)
                return false;
        }
        return true;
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

    private LinearLayout CreateCard(string fillHex, string strokeHex)
    {
        var card = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.Background = CreateRoundedDrawable(fillHex, strokeHex, 14);
        card.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
        return card;
    }

    private Button CreateStyledButton(string text, string fillHex, string textHex, string? strokeHex)
    {
        var btn = new Button(this)
        {
            Text = text,
            TextSize = 13.5f
        };
        btn.SetAllCaps(false);
        btn.Background = CreateRoundedDrawable(fillHex, strokeHex, 10);
        btn.SetTextColor(Color.ParseColor(textHex));
        btn.SetTypeface(null, TypefaceStyle.Bold);
        btn.SetPadding(Dp(16), Dp(11), Dp(16), Dp(11));
        btn.StateListAnimator = null;
        return btn;
    }

    private GradientDrawable CreateRoundedDrawable(string fillHex, string? strokeHex, int radiusDp)
    {
        var gd = new GradientDrawable();
        gd.SetColor(Color.ParseColor(fillHex));
        gd.SetCornerRadius(Dp(radiusDp));
        if (!string.IsNullOrEmpty(strokeHex))
            gd.SetStroke(Dp(1), Color.ParseColor(strokeHex));
        return gd;
    }

    private int Dp(int dp) => (int)Math.Round(dp * (Resources?.DisplayMetrics?.Density ?? 2f));

    private static LinearLayout.LayoutParams MarginBottom(int bottomPx) =>
        new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = bottomPx
        };

    private sealed class SystemBarsInsetListener(View target, int baseLeft, int baseTop, int baseRight, int baseBottom)
        : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View? v, WindowInsets? insets)
        {
            if (insets is null)
                return null!;

            int left = baseLeft;
            int top = baseTop;
            int right = baseRight;
            int bottom = baseBottom;

            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var sys = insets.GetInsets(WindowInsets.Type.SystemBars());
                left += sys.Left;
                top += sys.Top;
                right += sys.Right;
                bottom += sys.Bottom;
            }
            else
            {
#pragma warning disable CA1422
                left += insets.SystemWindowInsetLeft;
                top += insets.SystemWindowInsetTop;
                right += insets.SystemWindowInsetRight;
                bottom += insets.SystemWindowInsetBottom;
#pragma warning restore CA1422
            }

            target.SetPadding(left, top, right, bottom);
            return insets;
        }
    }
}
