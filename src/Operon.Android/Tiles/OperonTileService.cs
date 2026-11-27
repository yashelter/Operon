using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Service.QuickSettings;
using Operon.Android.Services;

namespace Operon.Android.Tiles;

[Service(
    Label = "@string/tile_label",
    Icon = "@drawable/ic_operon_tile",
    Permission = Manifest.Permission.BindQuickSettingsTile,
    Exported = true)]
[IntentFilter([TileService.ActionQsTile])]
public sealed class OperonTileService : TileService
{
    public override void OnStartListening()
    {
        base.OnStartListening();
        OperonReceiveService.StateChanged += RefreshTile;
        RefreshTile();
    }

    public override void OnStopListening()
    {
        OperonReceiveService.StateChanged -= RefreshTile;
        base.OnStopListening();
    }

    public override void OnClick()
    {
        base.OnClick();

        if (OperonReceiveService.IsRunning)
        {
            var stopIntent = new Intent(this, typeof(OperonReceiveService)).SetAction(OperonReceiveService.ActionStop);
            StartService(stopIntent);
            RefreshTile();
            return;
        }

        if (!HasRequiredPermissions())
        {
            var activityIntent = new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.NewTask);
            if (OperatingSystem.IsAndroidVersionAtLeast(34))
            {
                var pending = PendingIntent.GetActivity(this, 0, activityIntent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                if (pending is not null)
                    StartActivityAndCollapse(pending);
            }
            else
            {
#pragma warning disable CA1422
                StartActivityAndCollapse(activityIntent);
#pragma warning restore CA1422
            }
            return;
        }

        var startIntent = new Intent(this, typeof(OperonReceiveService)).SetAction(OperonReceiveService.ActionStart);
        StartForegroundService(startIntent);
        RefreshTile();
    }

    private void RefreshTile()
    {
        var tile = QsTile;
        if (tile is null) return;

        bool running = OperonReceiveService.IsRunning;
        tile.State = running ? TileState.Active : TileState.Inactive;
        tile.Label = "Operon";
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            tile.Subtitle = running ? OperonReceiveService.LastStatusText : "Выкл";
        tile.UpdateTile();
    }

    private bool HasRequiredPermissions()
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
}
