using System.Net;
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
    bool PairingRequired);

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
            beacon.Flags.HasFlag(BleBeaconFlags.PairingRequired));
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

            var flags = packet.PairingRequired ? BleBeaconFlags.PairingRequired : BleBeaconFlags.None;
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
        var target = new IPEndPoint(IPAddress.Broadcast, BleBeaconData.LanProbePort);
        try
        {
            await udp.SendAsync(req, req.Length, target).ConfigureAwait(false);
        }
        catch
        {
            return Array.Empty<BleBeaconData>();
        }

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
}
