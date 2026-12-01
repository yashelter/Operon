using System.Net;
using System.Net.Sockets;

namespace Operon.Core.Discovery;

public sealed record NetworkInterfaceCandidate(string InterfaceName, IPAddress Address, bool IsUp = true);

/// <summary>
/// Selects the best physical Wi-Fi / LAN IPv4 address while filtering out VPN tunnels (tun0, wg0, etc.)
/// and non-LAN / RFC 5737 TEST-NET addresses such as 192.0.2.1.
/// </summary>
public static class LanIpSelector
{
    private static readonly string[] ExcludedInterfacePrefixes =
    [
        "tun", "tap", "wg", "ppp", "utun", "ipsec", "rmnet", "ccmni", "pdp", "dummy", "lo", "v4-"
    ];

    private static readonly string[] PreferredWifiPrefixes =
    [
        "wlan", "swlan", "ap", "wifi", "eth"
    ];

    public static IPAddress? SelectBestLanIpv4(IEnumerable<NetworkInterfaceCandidate> candidates)
    {
        IPAddress? bestAddress = null;
        int bestScore = int.MinValue;

        foreach (var c in candidates)
        {
            if (!c.IsUp || c.Address.AddressFamily != AddressFamily.InterNetwork)
                continue;
            if (IPAddress.IsLoopback(c.Address))
                continue;

            byte[] b = c.Address.GetAddressBytes();
            if (IsNonRoutableOrTestNet(b))
                continue;

            string iface = (c.InterfaceName ?? string.Empty).Trim().ToLowerInvariant();
            if (ExcludedInterfacePrefixes.Any(p => iface.StartsWith(p, StringComparison.Ordinal)))
                continue;

            int score = 0;

            if (PreferredWifiPrefixes.Any(p => iface.StartsWith(p, StringComparison.Ordinal)))
                score += 100;

            if (IsRfc1918Private(b))
                score += 50;
            else if (IsCgnat(b))
                score -= 40; // e.g. Tailscale / carrier NAT 100.64.0.0/10

            if (iface == "wlan0")
                score += 20;

            if (score > bestScore)
            {
                bestScore = score;
                bestAddress = c.Address;
            }
        }

        return bestAddress;
    }

    public static bool IsRfc1918Private(byte[] b) =>
        b[0] == 10 ||
        (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
        (b[0] == 192 && b[1] == 168);

    public static bool IsCgnat(byte[] b) =>
        b[0] == 100 && b[1] >= 64 && b[1] <= 127;

    public static bool IsNonRoutableOrTestNet(byte[] b) =>
        b[0] == 0 ||
        b[0] == 127 ||
        (b[0] == 169 && b[1] == 254) ||                 // APIPA link-local
        (b[0] == 192 && b[1] == 0 && b[2] == 2) ||      // 192.0.2.0/24 TEST-NET-1 (often used by Android VPNs)
        (b[0] == 198 && b[1] == 51 && b[2] == 100) ||   // 198.51.100.0/24 TEST-NET-2
        (b[0] == 203 && b[1] == 0 && b[2] == 113) ||    // 203.0.113.0/24 TEST-NET-3
        (b[0] == 198 && (b[1] == 18 || b[1] == 19)) ||  // 198.18.0.0/15 benchmarking / Clash / Sing-box TUN
        b[0] >= 224;                                    // Multicast / reserved
}
