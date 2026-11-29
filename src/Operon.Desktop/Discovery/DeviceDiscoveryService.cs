using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices.WindowsRuntime;
using Operon.Core.Discovery;
using Windows.Devices.Bluetooth.Advertisement;

namespace Operon.Desktop.Discovery;

public sealed record DiscoveredDevice(
    string FingerprintPrefixHex,
    string DeviceName,
    IPAddress IpAddress,
    ushort Port,
    bool PairingRequired,
    string DiscoverySource,
    DateTimeOffset LastSeenUtc);

public sealed class DeviceDiscoveryService : IDisposable
{
    private readonly ConcurrentDictionary<string, DiscoveredDevice> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _cts = new();
    private BluetoothLEAdvertisementWatcher? _bleWatcher;
    private Task? _lanLoopTask;

    public event Action<IReadOnlyList<DiscoveredDevice>>? DevicesUpdated;
    public bool IsBleAvailable { get; private set; }

    public void Start()
    {
        StartBleWatcher();
        _lanLoopTask = Task.Run(() => LanAndCleanupLoopAsync(_cts.Token));
    }

    private void StartBleWatcher()
    {
        try
        {
            _bleWatcher = new BluetoothLEAdvertisementWatcher
            {
                ScanningMode = BluetoothLEScanningMode.Active
            };
            _bleWatcher.Received += OnBleAdvertisementReceived;
            _bleWatcher.Start();
            IsBleAvailable = true;
        }
        catch
        {
            // PC may lack Bluetooth hardware or have radio disabled; LAN UDP probe continues working.
            IsBleAvailable = false;
        }
    }

    private void OnBleAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        try
        {
            foreach (var section in args.Advertisement.DataSections)
            {
                // 0x16 = Service Data - 16-bit UUID
                if (section.DataType != 0x16)
                    continue;

                byte[] bytes = section.Data.ToArray();
                if (bytes.Length < 2 + BleBeaconData.ServiceDataPayloadLength)
                    continue;

                ushort uuid16 = (ushort)(bytes[0] | (bytes[1] << 8));
                if (uuid16 != BleBeaconData.ServiceUuid16)
                    continue;

                string? localName = args.Advertisement.LocalName;
                if (BleBeaconData.TryDecodeServiceData(bytes.AsSpan(2), localName, out var beacon) && beacon is not null)
                {
                    UpsertBeacon(beacon, "BLE + LAN");
                }
            }
        }
        catch
        {
            // Ignore malformed external advertisements.
        }
    }

    private async Task LanAndCleanupLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var lanBeacons = await LanDiscoveryProtocol.ProbeLanAsync(TimeSpan.FromMilliseconds(900), ct).ConfigureAwait(false);
                foreach (var beacon in lanBeacons)
                {
                    // Prefer richer full name from LAN probe while preserving BLE+LAN label if recently seen over BLE.
                    bool hadBle = _devices.TryGetValue(beacon.FingerprintHexPrefix, out var existing)
                                  && existing.DiscoverySource.Contains("BLE", StringComparison.Ordinal);
                    UpsertBeacon(beacon, hadBle ? "BLE + LAN" : "LAN Probe");
                }

                PruneStaleDevices();
                await Task.Delay(TimeSpan.FromSeconds(2.5), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            }
        }
    }

    private void UpsertBeacon(BleBeaconData beacon, string source)
    {
        var now = DateTimeOffset.UtcNow;
        if (!_devices.ContainsKey(beacon.FingerprintHexPrefix))
            Operon.Core.Diagnostics.OperonLog.Info(
                $"[discovery] found '{beacon.DeviceName}' {beacon.IpAddress}:{beacon.Port} via {source} fp={beacon.FingerprintHexPrefix}");
        var entry = new DiscoveredDevice(
            beacon.FingerprintHexPrefix,
            beacon.DeviceName,
            beacon.IpAddress,
            beacon.Port,
            beacon.Flags.HasFlag(BleBeaconFlags.PairingRequired),
            source,
            now);

        _devices.AddOrUpdate(beacon.FingerprintHexPrefix, entry, (_, prev) =>
        {
            // Keep fuller name if LAN probe already resolved it and BLE sent truncated name
            string bestName = source == "BLE + LAN" && prev.DeviceName.Length > entry.DeviceName.Length
                ? prev.DeviceName
                : entry.DeviceName;
            return entry with { DeviceName = bestName };
        });

        PublishSnapshot();
    }

    private void PruneStaleDevices()
    {
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-10);
        bool removed = false;
        foreach (var kv in _devices)
        {
            if (kv.Value.LastSeenUtc < cutoff && _devices.TryRemove(kv.Key, out _))
                removed = true;
        }
        if (removed)
            PublishSnapshot();
    }

    private void PublishSnapshot()
    {
        var list = _devices.Values.OrderBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase).ToList();
        DevicesUpdated?.Invoke(list);
    }

    public void Dispose()
    {
        _cts.Cancel();
        if (_bleWatcher is not null)
        {
            try
            {
                _bleWatcher.Received -= OnBleAdvertisementReceived;
                _bleWatcher.Stop();
            }
            catch { }
        }
        _cts.Dispose();
    }
}
