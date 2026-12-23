using System.Reflection;
using Android;
using Android.App;
using Android.Bluetooth;
using Android.Bluetooth.LE;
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
using Operon.Core.Discovery;
using Operon.Core.Security;
using Operon.Core.Updates;
using AndroidUri = global::Android.Net.Uri;

namespace Operon.Android;

[Activity(Label = "@string/app_name", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, Exported = true)]
[IntentFilter([Intent.ActionSend], Categories = [Intent.CategoryDefault], DataMimeType = "*/*")]
[IntentFilter([Intent.ActionSendMultiple], Categories = [Intent.CategoryDefault], DataMimeType = "*/*")]
public sealed class MainActivity : Activity
{
    private const int RequestPermissionsCode = 4001;
    private const int RequestPickFilesCode = 4002;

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
    private EditText? _savePathInput;
    private TextView? _savePathStatusText;

    private LinearLayout? _trustedListLayout;

    // Outgoing send / Share Target UI
    private TextView? _sendFilesText;
    private CheckBox? _sendTurboCheckBox;
    private TextView? _sendStatusText;
    private ProgressBar? _sendProgressBar;
    private Button? _sendCancelButton;
    private Button? _scanPeersButton;
    private LinearLayout? _peersListLayout;
    private LinearLayout? _sendPinCard;
    private TextView? _sendPinTitleText;
    private EditText? _sendPinInput;

    private readonly List<AndroidUri> _selectedSendUris = new();
    private readonly Dictionary<string, BleBeaconData> _discoveredPeers = new(StringComparer.OrdinalIgnoreCase);
    private string? _selfFingerprintPrefixHex;
    private bool _isScanningPeers;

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

        // --- Outgoing Send PIN Card (shown when remote peer requests PIN) ---
        _sendPinCard = CreateCard("#1E2012", "#F59E0B");
        _sendPinCard.Visibility = ViewStates.Gone;
        _sendPinTitleText = new TextView(this) { Text = "Введите PIN с получателя", TextSize = 13f };
        _sendPinTitleText.SetTextColor(Color.ParseColor("#FCD34D"));
        _sendPinTitleText.SetTypeface(null, TypefaceStyle.Bold);
        _sendPinCard.AddView(_sendPinTitleText);

        var sendPinRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        sendPinRow.SetGravity(GravityFlags.CenterVertical);
        sendPinRow.SetPadding(0, Dp(8), 0, 0);

        _sendPinInput = new EditText(this)
        {
            Hint = "6 цифр",
            TextSize = 18f,
            InputType = global::Android.Text.InputTypes.ClassNumber
        };
        _sendPinInput.SetTextColor(Color.ParseColor("#F1F5F9"));
        _sendPinInput.SetHintTextColor(Color.ParseColor("#64748B"));
        _sendPinInput.SetTypeface(Typeface.Monospace, TypefaceStyle.Bold);
        _sendPinInput.Background = CreateRoundedDrawable("#0E121A", "#F59E0B", 8);
        _sendPinInput.SetPadding(Dp(12), Dp(8), Dp(12), Dp(8));
        sendPinRow.AddView(_sendPinInput, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = Dp(8) });

        var confirmPinBtn = CreateStyledButton("Отправить", "#F59E0B", "#041019", null);
        confirmPinBtn.Click += (_, _) =>
        {
            string? pin = _sendPinInput?.Text?.Trim();
            if (_sendPinInput is not null) _sendPinInput.Text = string.Empty;
            OperonSendService.SubmitPin(pin);
        };
        sendPinRow.AddView(confirmPinBtn);
        _sendPinCard.AddView(sendPinRow);
        root.AddView(_sendPinCard, MarginBottom(Dp(12)));

        // --- Send Files Card (Android -> PC / Android) ---
        var sendCard = CreateCard("#141A26", "#243044");
        var sendTitle = new TextView(this) { Text = "Отправить файлы", TextSize = 13.5f };
        sendTitle.SetTextColor(Color.ParseColor("#F1F5F9"));
        sendTitle.SetTypeface(null, TypefaceStyle.Bold);
        sendCard.AddView(sendTitle);

        _sendFilesText = new TextView(this) { Text = "Файлы не выбраны (можно через «Поделиться»)", TextSize = 12f };
        _sendFilesText.SetTextColor(Color.ParseColor("#94A3B8"));
        _sendFilesText.SetPadding(0, Dp(4), 0, Dp(8));
        sendCard.AddView(_sendFilesText);

        var sendBtnRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var pickFilesBtn = CreateStyledButton("Выбрать файлы", "#1E2636", "#F1F5F9", "#2D3748");
        pickFilesBtn.Click += (_, _) => OpenFilePicker();
        sendBtnRow.AddView(pickFilesBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = Dp(8) });

        _scanPeersButton = CreateStyledButton("Найти устройства", "#16283D", "#38BDF8", "#1E3A5F");
        _scanPeersButton.Click += async (_, _) => await ScanPeersAsync();
        sendBtnRow.AddView(_scanPeersButton, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        sendCard.AddView(sendBtnRow, MarginBottom(Dp(8)));

        _sendTurboCheckBox = new CheckBox(this)
        {
            Text = "Турбо-режим (Raw TCP в LAN)",
            Checked = true,
            TextSize = 12f
        };
        _sendTurboCheckBox.SetTextColor(Color.ParseColor("#CBD5E1"));
        sendCard.AddView(_sendTurboCheckBox, MarginBottom(Dp(6)));

        _sendStatusText = new TextView(this) { TextSize = 12f, Visibility = ViewStates.Gone };
        _sendStatusText.SetTextColor(Color.ParseColor("#38BDF8"));
        _sendStatusText.SetPadding(0, Dp(2), 0, Dp(4));
        sendCard.AddView(_sendStatusText);

        _sendProgressBar = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal)
        {
            Max = 100,
            Progress = 0,
            Visibility = ViewStates.Gone
        };
        sendCard.AddView(_sendProgressBar, MarginBottom(Dp(6)));

        _sendCancelButton = CreateStyledButton("Отменить отправку", "#3B1824", "#FECDD3", "#F43F5E");
        _sendCancelButton.Visibility = ViewStates.Gone;
        _sendCancelButton.Click += (_, _) => OperonSendService.Cancel(this);
        sendCard.AddView(_sendCancelButton, MarginBottom(Dp(8)));

        _peersListLayout = new LinearLayout(this) { Orientation = Orientation.Vertical };
        sendCard.AddView(_peersListLayout);
        root.AddView(sendCard, MarginBottom(Dp(12)));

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

        // --- Save Directory Card ---
        var dirCard = CreateCard("#141A26", "#243044");
        var dirTitle = new TextView(this) { Text = "Папка сохранения", TextSize = 13.5f };
        dirTitle.SetTextColor(Color.ParseColor("#F1F5F9"));
        dirTitle.SetTypeface(null, TypefaceStyle.Bold);
        dirCard.AddView(dirTitle);

        _savePathStatusText = new TextView(this)
        {
            Text = $"Текущая: {SaveDirectorySettings.GetSaveRelativePath(this)}",
            TextSize = 12f
        };
        _savePathStatusText.SetTextColor(Color.ParseColor("#94A3B8"));
        _savePathStatusText.SetPadding(0, Dp(4), 0, Dp(8));
        dirCard.AddView(_savePathStatusText);

        var inputRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        inputRow.SetGravity(GravityFlags.CenterVertical);

        _savePathInput = new EditText(this)
        {
            Text = SaveDirectorySettings.GetSaveRelativePath(this),
            Hint = "Download/Operon",
            TextSize = 13f
        };
        _savePathInput.SetSingleLine(true);
        _savePathInput.SetTextColor(Color.ParseColor("#F1F5F9"));
        _savePathInput.SetHintTextColor(Color.ParseColor("#64748B"));
        _savePathInput.Background = CreateRoundedDrawable("#0E121A", "#2D3B53", 8);
        _savePathInput.SetPadding(Dp(12), Dp(9), Dp(12), Dp(9));
        var inputLp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = Dp(8) };
        inputRow.AddView(_savePathInput, inputLp);

        var saveDirBtn = CreateStyledButton("Сохранить", "#38BDF8", "#041019", null);
        saveDirBtn.SetPadding(Dp(14), Dp(9), Dp(14), Dp(9));
        saveDirBtn.Click += (_, _) => ApplySaveDirectory(_savePathInput.Text);
        inputRow.AddView(saveDirBtn);
        dirCard.AddView(inputRow, MarginBottom(Dp(8)));

        var presetScroll = new HorizontalScrollView(this) { HorizontalScrollBarEnabled = false };
        var presetRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        string[] presets = ["Download/Operon", "Download", "Movies/Operon", "Pictures/Operon", "Documents/Operon"];
        foreach (string preset in presets)
        {
            var chip = CreateStyledButton(preset, "#1E2636", "#CBD5E1", "#2D3748");
            chip.TextSize = 11f;
            chip.SetPadding(Dp(10), Dp(5), Dp(10), Dp(5));
            chip.SetMinimumHeight(0);
            chip.Click += (_, _) => ApplySaveDirectory(preset);
            var chipLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = Dp(6) };
            presetRow.AddView(chip, chipLp);
        }
        presetScroll.AddView(presetRow);
        dirCard.AddView(presetScroll);
        root.AddView(dirCard, MarginBottom(Dp(12)));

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
        LoadSelfFingerprintPrefix();
        ExtractSharedUris(Intent);
        RequestMissingPermissions();
        _ = CheckForUpdateAsync();
        if (_selectedSendUris.Count > 0)
            _ = ScanPeersAsync();
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        if (ExtractSharedUris(intent))
        {
            RefreshSendUi();
            _ = ScanPeersAsync();
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        OperonReceiveService.StateChanged += OnServiceStateChanged;
        OperonSendService.StateChanged += OnServiceStateChanged;
        RefreshUi();
    }

    protected override void OnPause()
    {
        OperonReceiveService.StateChanged -= OnServiceStateChanged;
        OperonSendService.StateChanged -= OnServiceStateChanged;
        base.OnPause();
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != RequestPickFilesCode || resultCode != Result.Ok || data is null)
            return;

        _selectedSendUris.Clear();
        if (data.ClipData is { ItemCount: > 0 } clip)
        {
            for (int i = 0; i < clip.ItemCount; i++)
            {
                var uri = clip.GetItemAt(i)?.Uri;
                if (uri is not null)
                    _selectedSendUris.Add(uri);
            }
        }
        else if (data.Data is not null)
        {
            _selectedSendUris.Add(data.Data);
        }

        RefreshSendUi();
        if (_selectedSendUris.Count > 0 && _discoveredPeers.Count == 0)
            _ = ScanPeersAsync();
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
        RefreshSendUi();
    }

    private void LoadSelfFingerprintPrefix()
    {
        try
        {
            string appDir = FilesDir!.AbsolutePath;
            string name = OperonReceiveService.GetFriendlyDeviceName(this);
            using var id = DeviceIdentity.LoadOrCreate(System.IO.Path.Combine(appDir, "android.pfx"), name);
            _selfFingerprintPrefixHex = Convert.ToHexString(id.GetFingerprintPrefix());
        }
        catch { }
    }

    private bool ExtractSharedUris(Intent? intent)
    {
        if (intent is null)
            return false;

        string? action = intent.Action;
        if (action == Intent.ActionSend)
        {
            AndroidUri? uri = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? intent.GetParcelableExtra(Intent.ExtraStream, Java.Lang.Class.FromType(typeof(AndroidUri))) as AndroidUri
                : GetLegacyParcelableUri(intent, Intent.ExtraStream);
            if (uri is not null)
            {
                _selectedSendUris.Clear();
                _selectedSendUris.Add(uri);
                return true;
            }
        }
        else if (action == Intent.ActionSendMultiple)
        {
            var list = GetSharedUriList(intent);
            if (list.Count > 0)
            {
                _selectedSendUris.Clear();
                _selectedSendUris.AddRange(list);
                return true;
            }
        }

        return false;
    }

#pragma warning disable CA1422
    private static AndroidUri? GetLegacyParcelableUri(Intent intent, string key) =>
        intent.GetParcelableExtra(key) as AndroidUri;

    private static List<AndroidUri> GetSharedUriList(Intent intent)
    {
        var result = new List<AndroidUri>();
        var list = intent.GetParcelableArrayListExtra(Intent.ExtraStream);
        if (list is not null)
        {
            foreach (var item in list)
            {
                if (item is AndroidUri uri)
                    result.Add(uri);
            }
        }
        return result;
    }
#pragma warning restore CA1422

    private void OpenFilePicker()
    {
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.PutExtra(Intent.ExtraAllowMultiple, true);
        intent.AddFlags(ActivityFlags.GrantReadUriPermission);
        StartActivityForResult(intent, RequestPickFilesCode);
    }

    private async Task ScanPeersAsync()
    {
        if (_isScanningPeers)
            return;

        _isScanningPeers = true;
        if (_scanPeersButton is not null)
            _scanPeersButton.Text = "Поиск…";

        try
        {
            // LAN UDP broadcast discovery
            var lanTask = LanDiscoveryProtocol.ProbeLanAsync(TimeSpan.FromMilliseconds(1300));

            // Optional BLE scan (Android 12+ requires BLUETOOTH_SCAN)
            BluetoothLeScanner? scanner = null;
            PeerBleScanCallback? callback = null;
            bool canScanBle = !OperatingSystem.IsAndroidVersionAtLeast(31) ||
                              CheckSelfPermission(Manifest.Permission.BluetoothScan) == Permission.Granted;
            if (canScanBle)
            {
                try
                {
                    var btMgr = (BluetoothManager?)GetSystemService(BluetoothService);
                    scanner = btMgr?.Adapter?.BluetoothLeScanner;
                    if (scanner is not null)
                    {
                        callback = new PeerBleScanCallback(UpsertDiscoveredPeer);
                        scanner.StartScan(callback);
                    }
                }
                catch { }
            }

            var lanPeers = await lanTask.ConfigureAwait(false);
            foreach (var peer in lanPeers)
                UpsertDiscoveredPeer(peer);

            if (scanner is not null && callback is not null)
            {
                try { scanner.StopScan(callback); } catch { }
            }
        }
        finally
        {
            _isScanningPeers = false;
            RunOnUiThread(() =>
            {
                if (_scanPeersButton is not null)
                    _scanPeersButton.Text = "Найти устройства";
                RefreshSendUi();
            });
        }
    }

    private void UpsertDiscoveredPeer(BleBeaconData beacon)
    {
        if (!string.IsNullOrEmpty(_selfFingerprintPrefixHex) &&
            string.Equals(beacon.FingerprintHexPrefix, _selfFingerprintPrefixHex, StringComparison.OrdinalIgnoreCase))
            return;

        lock (_discoveredPeers)
            _discoveredPeers[beacon.FingerprintHexPrefix] = beacon;

        RunOnUiThread(RefreshSendUi);
    }

    private void RefreshSendUi()
    {
        if (_sendFilesText is not null)
        {
            _sendFilesText.Text = _selectedSendUris.Count == 0
                ? "Файлы не выбраны (или нажмите «Поделиться» в галерее)"
                : $"Выбрано файлов: {_selectedSendUris.Count}. Нажмите на устройство ниже для отправки:";
            _sendFilesText.SetTextColor(Color.ParseColor(_selectedSendUris.Count == 0 ? "#94A3B8" : "#10B981"));
        }

        if (_sendPinCard is not null && _sendPinTitleText is not null)
        {
            string? awaiting = OperonSendService.AwaitingPinForDevice;
            _sendPinCard.Visibility = awaiting is null ? ViewStates.Gone : ViewStates.Visible;
            if (awaiting is not null)
                _sendPinTitleText.Text = $"Введите 6-значный PIN с «{awaiting}»";
        }

        bool isSending = OperonSendService.IsSending;
        if (_sendStatusText is not null)
        {
            string text = !string.IsNullOrEmpty(OperonSendService.LastError)
                ? $"Ошибка: {OperonSendService.LastError}"
                : OperonSendService.StatusText;
            _sendStatusText.Visibility = string.IsNullOrEmpty(text) ? ViewStates.Gone : ViewStates.Visible;
            _sendStatusText.Text = text;
            _sendStatusText.SetTextColor(Color.ParseColor(!string.IsNullOrEmpty(OperonSendService.LastError) ? "#FDA4AF" : "#38BDF8"));
        }
        if (_sendProgressBar is not null)
        {
            _sendProgressBar.Visibility = isSending ? ViewStates.Visible : ViewStates.Gone;
            _sendProgressBar.Progress = Math.Clamp(OperonSendService.ProgressPercent, 0, 100);
        }
        if (_sendCancelButton is not null)
            _sendCancelButton.Visibility = isSending ? ViewStates.Visible : ViewStates.Gone;

        if (_peersListLayout is null)
            return;

        _peersListLayout.RemoveAllViews();
        List<BleBeaconData> peers;
        lock (_discoveredPeers)
            peers = _discoveredPeers.Values.OrderBy(p => p.DeviceName, StringComparer.OrdinalIgnoreCase).ToList();

        if (peers.Count == 0)
        {
            var hint = new TextView(this)
            {
                Text = "Пока нет найденных устройств. Включите приём на ПК или другом телефоне и нажмите «Найти устройства».",
                TextSize = 11.5f
            };
            hint.SetTextColor(Color.ParseColor("#64748B"));
            _peersListLayout.AddView(hint);
            return;
        }

        foreach (var peer in peers)
        {
            string kind = peer.IsDesktop ? "ПК" : "Android";
            var btn = CreateStyledButton(
                $"{peer.DeviceName} ({kind} • {peer.IpAddress})",
                "#0E121A",
                "#F1F5F9",
                "#2D3B53");
            btn.TextSize = 12.5f;
            btn.Gravity = GravityFlags.Start | GravityFlags.CenterVertical;
            btn.Click += (_, _) =>
            {
                if (_selectedSendUris.Count == 0)
                {
                    OpenFilePicker();
                    return;
                }
                if (OperonSendService.IsSending)
                    return;

                bool useTurbo = _sendTurboCheckBox?.Checked ?? true;
                OperonSendService.StartSend(this, new OperonSendService.SendRequest(
                    peer.IpAddress,
                    peer.Port,
                    peer.DeviceName,
                    _selectedSendUris.ToList(),
                    useTurbo));
            };
            _peersListLayout.AddView(btn, MarginBottom(Dp(6)));
        }
    }

    private void ApplySaveDirectory(string? raw)
    {
        string saved = SaveDirectorySettings.SetSaveRelativePath(this, raw);
        if (_savePathInput is not null)
            _savePathInput.Text = saved;
        if (_savePathStatusText is not null)
        {
            _savePathStatusText.Text = $"✓ Сохраняется в: {saved}";
            _savePathStatusText.SetTextColor(Color.ParseColor("#10B981"));
        }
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
                CheckSelfPermission(Manifest.Permission.BluetoothConnect) != Permission.Granted ||
                CheckSelfPermission(Manifest.Permission.BluetoothScan) != Permission.Granted)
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
            if (CheckSelfPermission(Manifest.Permission.BluetoothScan) != Permission.Granted)
                needed.Add(Manifest.Permission.BluetoothScan);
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

    private sealed class PeerBleScanCallback(Action<BleBeaconData> onBeacon) : ScanCallback
    {
        public override void OnScanResult(ScanCallbackType callbackType, ScanResult? result)
        {
            base.OnScanResult(callbackType, result);
            try
            {
                var record = result?.ScanRecord;
                if (record is null)
                    return;

                var uuid = ParcelUuid.FromString("0000FD9F-0000-1000-8000-00805F9B34FB");
                byte[]? data = record.GetServiceData(uuid);
                if (data is null || data.Length < BleBeaconData.ServiceDataPayloadLength)
                    return;

                string? name = record.DeviceName ?? result?.Device?.Name;
                if (BleBeaconData.TryDecodeServiceData(data, name, out var beacon) && beacon is not null)
                    onBeacon(beacon);
            }
            catch { }
        }
    }
}
