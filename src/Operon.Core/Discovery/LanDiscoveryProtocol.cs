using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Operon.Core.Discovery;

public sealed record LanProbePacket(
    string Magic,
    string DeviceName,
    string IpAddress,
    ushort Port,
    string FingerprintPrefixHex,
    bool PairingRequired,
    bool IsDesktop = false);

/// <summary>
/// Lightweight UDP broadcast/multicast fallback so devices on the same LAN can still
/// exchange full device names or discover each other if a PC lacks Bluetooth or uses multiple NICs.
/// </summary>
public static class LanDiscoveryProtocol
{
    public const string ProbeRequestMagic = "OPERON_WHO";
    public const string ProbeResponseMagic = "OPERON_HERE";

    public static byte[] BuildProbeRequest() => Encoding.UTF8.GetBytes(ProbeRequestMagic);

    public static bool IsProbeRequest(ReadOnlySpan<byte> data) =>
        Encoding.UTF8.GetString(data).Equals(ProbeRequestMagic, StringComparison.Ordinal);

    public static byte[] BuildProbeResponse(BleBeaconData beacon)
    {
        var packet = new LanProbePacket(
            ProbeResponseMagic,
            beacon.DeviceName,
            beacon.IpAddress.ToString(),
            beacon.Port,
            beacon.FingerprintHexPrefix,
            beacon.Flags.HasFlag(BleBeaconFlags.PairingRequired),
            beacon.Flags.HasFlag(BleBeaconFlags.IsDesktop));
        return JsonSerializer.SerializeToUtf8Bytes(packet);
    }

    public static bool TryParseProbeResponse(ReadOnlySpan<byte> data, out BleBeaconData? beacon)
    {
        beacon = null;
        try
        {
            var packet = JsonSerializer.Deserialize<LanProbePacket>(data);
            if (packet is null || packet.Magic != ProbeResponseMagic)
                return false;
            if (!IPAddress.TryParse(packet.IpAddress, out var ip))
                return false;
            byte[] prefix = Convert.FromHexString(packet.FingerprintPrefixHex);
            if (prefix.Length < BleBeaconData.FingerprintPrefixLength)
                return false;

            var flags = BleBeaconFlags.None;
            if (packet.PairingRequired) flags |= BleBeaconFlags.PairingRequired;
            if (packet.IsDesktop) flags |= BleBeaconFlags.IsDesktop;
            beacon = new BleBeaconData(BleBeaconData.CurrentVersion, flags, ip, packet.Port, prefix, packet.DeviceName);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<IReadOnlyList<BleBeaconData>> ProbeLanAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, BleBeaconData>(StringComparer.OrdinalIgnoreCase);
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;
        udp.Client.ReceiveTimeout = (int)timeout.TotalMilliseconds;

        byte[] req = BuildProbeRequest();
        var targets = new HashSet<IPAddress> { IPAddress.Broadcast };
        foreach (var bcast in GetLanSubnetBroadcasts())
            targets.Add(bcast);

        bool sentAny = false;
        foreach (var ip in targets)
        {
            try
            {
                await udp.SendAsync(req, req.Length, new IPEndPoint(ip, BleBeaconData.LanProbePort)).ConfigureAwait(false);
                sentAny = true;
            }
            catch
            {
                // Ignore unreachable interfaces.
            }
        }

        if (!sentAny)
            return Array.Empty<BleBeaconData>();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);

        while (!linked.IsCancellationRequested)
        {
            try
            {
                var recv = await udp.ReceiveAsync(linked.Token).ConfigureAwait(false);
                if (TryParseProbeResponse(recv.Buffer, out var beacon) && beacon is not null)
                {
                    results[beacon.FingerprintHexPrefix] = beacon;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                break;
            }
        }

        return results.Values.ToList();
    }

    private static IEnumerable<IPAddress> GetLanSubnetBroadcasts()
    {
        var list = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                foreach (var uni in nic.GetIPProperties().UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork || uni.IPv4Mask is null)
                        continue;

                    byte[] ip = uni.Address.GetAddressBytes();
                    if (LanIpSelector.IsNonRoutableOrTestNet(ip) || !LanIpSelector.IsRfc1918Private(ip))
                        continue;

                    byte[] mask = uni.IPv4Mask.GetAddressBytes();
                    byte[] bcast = new byte[4];
                    for (int i = 0; i < 4; i++)
                        bcast[i] = (byte)(ip[i] | ~mask[i]);
                    list.Add(new IPAddress(bcast));
                }
            }
        }
        catch { }
        return list;
    }
}

/// <summary>
/// Shared UDP probe responder used by both Android and Desktop receivers so any peer
/// on the LAN can discover them via <see cref="LanDiscoveryProtocol.ProbeLanAsync"/>.
/// </summary>
public sealed class LanProbeResponder(Func<BleBeaconData> beaconProvider) : IDisposable
{
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public bool IsRunning => _udp is not null;

    public void Start(int port = BleBeaconData.LanProbePort)
    {
        if (_udp is not null)
            return;

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.Bind(new IPEndPoint(IPAddress.Any, port));

        _udp = new UdpClient { Client = socket };
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loopTask = Task.Run(() => RunLoopAsync(_udp, token), token);
    }

    private async Task RunLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var recv = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                if (!LanDiscoveryProtocol.IsProbeRequest(recv.Buffer))
                    continue;

                var beacon = beaconProvider();
                byte[] resp = LanDiscoveryProtocol.BuildProbeResponse(beacon);
                await udp.SendAsync(resp, resp.Length, recv.RemoteEndPoint).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // Ignore transient UDP socket errors.
            }
        }
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _udp?.Close(); } catch { }
        try { _udp?.Dispose(); } catch { }
        _udp = null;
        _cts?.Dispose();
        _cts = null;
        _loopTask = null;
    }

    public void Dispose() => Stop();
}
