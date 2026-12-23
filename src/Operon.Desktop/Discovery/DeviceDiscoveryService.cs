using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices.WindowsRuntime;
using Operon.Core.Diagnostics;
using Operon.Core.Discovery;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;

namespace Operon.Desktop.Discovery;

public sealed record DiscoveredDevice(
    string FingerprintPrefixHex,
    string DeviceName,
    IPAddress IpAddress,
    ushort Port,
    bool PairingRequired,
    string DiscoverySource,
    DateTimeOffset LastSeenUtc,
    bool IsDesktop = false);

public sealed class DeviceDiscoveryService(string? selfFingerprintPrefixHex = null) : IDisposable
{
    private readonly string? _selfPrefix = selfFingerprintPrefixHex;
    private readonly ConcurrentDictionary<string, DiscoveredDevice> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<ulong, string> _bleAddressNames = new();
    private readonly ConcurrentDictionary<ulong, byte> _bleLookupInFlight = new();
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
                if (!string.IsNullOrWhiteSpace(localName))
                    _bleAddressNames[args.BluetoothAddress] = localName.Trim();
                else if (_bleAddressNames.TryGetValue(args.BluetoothAddress, out string? cachedName))
                    localName = cachedName;

                if (BleBeaconData.TryDecodeServiceData(bytes.AsSpan(2), localName, out var beacon) && beacon is not null)
                {
                    UpsertBeacon(beacon, "BLE + LAN");

                    if (string.IsNullOrWhiteSpace(args.Advertisement.LocalName) &&
                        !_bleAddressNames.ContainsKey(args.BluetoothAddress) &&
                        _bleLookupInFlight.TryAdd(args.BluetoothAddress, 1))
                    {
                        _ = ResolveBleDeviceNameAsync(args.BluetoothAddress, beacon.FingerprintHexPrefix);
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed external advertisements.
        }
    }

    private async Task ResolveBleDeviceNameAsync(ulong bluetoothAddress, string fingerprintPrefixHex)
    {
        try
        {
            using var leDevice = await BluetoothLEDevice.FromBluetoothAddressAsync(bluetoothAddress);
            string? btName = leDevice?.Name?.Trim();
            if (string.IsNullOrWhiteSpace(btName) || btName.StartsWith("Bluetooth ", StringComparison.OrdinalIgnoreCase))
                return;

            _bleAddressNames[bluetoothAddress] = btName;
            if (_devices.TryGetValue(fingerprintPrefixHex, out var existing))
            {
                _devices[fingerprintPrefixHex] = existing with { DeviceName = btName };
                OperonLog.Info($"[discovery] resolved Bluetooth name '{btName}' for fp={fingerprintPrefixHex}");
                PublishSnapshot();
            }
        }
        catch
        {
            // Ignore BLE GATT name lookup failures.
        }
        finally
        {
            _bleLookupInFlight.TryRemove(bluetoothAddress, out _);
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
        if (!string.IsNullOrEmpty(_selfPrefix) &&
            string.Equals(beacon.FingerprintHexPrefix, _selfPrefix, StringComparison.OrdinalIgnoreCase))
            return;

        var now = DateTimeOffset.UtcNow;
        if (!_devices.ContainsKey(beacon.FingerprintHexPrefix))
            OperonLog.Info(
                $"[discovery] found '{beacon.DeviceName}' ({beacon.Kind}) {beacon.IpAddress}:{beacon.Port} via {source} fp={beacon.FingerprintHexPrefix}");

        var entry = new DiscoveredDevice(
            beacon.FingerprintHexPrefix,
            beacon.DeviceName,
            beacon.IpAddress,
            beacon.Port,
            beacon.Flags.HasFlag(BleBeaconFlags.PairingRequired),
            source,
            now,
            beacon.IsDesktop);

        _devices.AddOrUpdate(beacon.FingerprintHexPrefix, entry, (_, prev) =>
        {
            bool prevFallback = IsFallbackName(prev.DeviceName);
            bool nextFallback = IsFallbackName(entry.DeviceName);

            string bestName;
            if (!prevFallback && nextFallback)
                bestName = prev.DeviceName;
            else if (prevFallback && !nextFallback)
                bestName = entry.DeviceName;
            else if (source == "BLE + LAN" && !prevFallback && prev.DeviceName.Length > entry.DeviceName.Length)
                bestName = prev.DeviceName;
            else
                bestName = entry.DeviceName;

            return entry with { DeviceName = bestName };
        });

        PublishSnapshot();
    }

    private static bool IsFallbackName(string name) =>
        string.IsNullOrWhiteSpace(name) ||
        name.StartsWith("Android-", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("PC-", StringComparison.OrdinalIgnoreCase);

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
