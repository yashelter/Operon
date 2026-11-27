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
}
