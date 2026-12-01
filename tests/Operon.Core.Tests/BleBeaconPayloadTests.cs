using System.Net;
using Operon.Core.Discovery;

namespace Operon.Core.Tests;

public sealed class BleBeaconPayloadTests
{
    [Fact]
    public void EncodeAndDecode_RoundTripsWithin13Bytes()
    {
        var ip = IPAddress.Parse("192.168.1.42");
        byte[] prefix = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF];

        byte[] payload = BleBeaconData.EncodeServiceData(ip, 51842, prefix, BleBeaconFlags.PairingRequired);
        Assert.Equal(BleBeaconData.ServiceDataPayloadLength, payload.Length);

        bool ok = BleBeaconData.TryDecodeServiceData(payload, "Pixel 9", out var decoded);
        Assert.True(ok);
        Assert.NotNull(decoded);
        Assert.Equal(ip, decoded.IpAddress);
        Assert.Equal((ushort)51842, decoded.Port);
        Assert.Equal(prefix, decoded.FingerprintPrefix);
        Assert.True(decoded.Flags.HasFlag(BleBeaconFlags.PairingRequired));
        Assert.Equal("Pixel 9", decoded.DeviceName);
    }

    [Fact]
    public void TruncateForLegacyBleName_RespectsUtf8ByteLimit()
    {
        string truncated = BleBeaconData.TruncateForLegacyBleName("Телефон_Андрея_Pro", maxUtf8Bytes: 9);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(truncated) <= 9);
        Assert.False(string.IsNullOrEmpty(truncated));
    }

    [Fact]
    public void LanProbeResponse_RoundTripsFullDeviceName()
    {
        var beacon = new BleBeaconData(
            1,
            BleBeaconFlags.None,
            IPAddress.Parse("10.0.0.15"),
            49152,
            [1, 2, 3, 4, 5, 6],
            "Samsung Galaxy S25 Ultra");

        byte[] bytes = LanDiscoveryProtocol.BuildProbeResponse(beacon);
        bool ok = LanDiscoveryProtocol.TryParseProbeResponse(bytes, out var parsed);

        Assert.True(ok);
        Assert.NotNull(parsed);
        Assert.Equal("Samsung Galaxy S25 Ultra", parsed.DeviceName);
        Assert.Equal(IPAddress.Parse("10.0.0.15"), parsed.IpAddress);
        Assert.Equal((ushort)49152, parsed.Port);
    }

    [Fact]
    public void LanIpSelector_SkipsVpnTunAndTestNet_PicksWlan0LanIp()
    {
        var candidates = new[]
        {
            new NetworkInterfaceCandidate("tun0", IPAddress.Parse("192.0.2.1")),
            new NetworkInterfaceCandidate("tun1", IPAddress.Parse("10.8.0.2")),
            new NetworkInterfaceCandidate("rmnet_data0", IPAddress.Parse("100.64.12.5")),
            new NetworkInterfaceCandidate("wlan0", IPAddress.Parse("192.168.1.42")),
            new NetworkInterfaceCandidate("lo", IPAddress.Parse("127.0.0.1"))
        };

        var picked = LanIpSelector.SelectBestLanIpv4(candidates);
        Assert.Equal(IPAddress.Parse("192.168.1.42"), picked);
    }

    [Fact]
    public void LanIpSelector_RejectsFakeVpnRangesEvenOnUnknownInterfaceName()
    {
        var candidates = new[]
        {
            new NetworkInterfaceCandidate("vpn_iface", IPAddress.Parse("192.0.2.1")),
            new NetworkInterfaceCandidate("clash0", IPAddress.Parse("198.18.0.1"))
        };

        Assert.Null(LanIpSelector.SelectBestLanIpv4(candidates));
    }
}
