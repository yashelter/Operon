using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using Operon.Android.Services;
using Operon.Core.Security;

namespace Operon.Android;

[Activity(Label = "@string/app_name", MainLauncher = true)]
public sealed class MainActivity : Activity
{
    private const int RequestPermissionsCode = 4001;

    private TextView? _statusText;
    private Button? _toggleButton;
    private TextView? _trustedText;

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
            Text = "OPERON RECEIVER",
            TextSize = 22f
        };
        title.SetTextColor(Color.ParseColor("#38BDF8"));
        title.SetTypeface(null, TypefaceStyle.Bold);
        root.AddView(title);

        var subtitle = new TextView(this)
        {
            Text = "Основное управление — через плитку «Operon» в шторке быстрых настроек. Это окно нужно только для выдачи разрешений и сброса доверенных ПК.",
            TextSize = 14f
        };
        subtitle.SetTextColor(Color.ParseColor("#94A3B8"));
        subtitle.SetPadding(0, 16, 0, 32);
        root.AddView(subtitle);

        _statusText = new TextView(this)
        {
            TextSize = 15f
        };
        _statusText.SetTextColor(Color.ParseColor("#F1F5F9"));
        _statusText.SetPadding(0, 0, 0, 24);
        root.AddView(_statusText);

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
        var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = 20
        };
        permButton.LayoutParameters = lp;
        permButton.Click += (_, _) => RequestMissingPermissions();
        root.AddView(permButton);

        _trustedText = new TextView(this)
        {
            TextSize = 13f
        };
        _trustedText.SetTextColor(Color.ParseColor("#94A3B8"));
        _trustedText.SetPadding(0, 36, 0, 0);
        root.AddView(_trustedText);

        SetContentView(root);
        RequestMissingPermissions();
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

        var trustStore = new FileTrustStore(System.IO.Path.Combine(FilesDir!.AbsolutePath, "trusted_peers.json"));
        var peers = trustStore.GetAll();
        _trustedText.Text = peers.Count == 0
            ? "Доверенные ПК: пока нет (при первом подключении потребуется PIN из уведомления)."
            : "Доверенные ПК:\n" + string.Join("\n", peers.Select(p => $"• {p.DeviceName} ({p.Fingerprint[..8]}…)"));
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
}
