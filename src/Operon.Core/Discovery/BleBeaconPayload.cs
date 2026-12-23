using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace Operon.Core.Discovery;

[Flags]
public enum BleBeaconFlags : byte
{
    None = 0,
    PairingRequired = 1 << 0,
    Busy = 1 << 1,
    IsDesktop = 1 << 2
}

public enum PeerKind : byte
{
    Android = 0,
    Desktop = 1
}

/// <summary>
/// Compact 13-byte BLE Service Data payload (UUID16 0xFD9F) + optional short name,
/// designed to fit within the 31-byte BLE 4.x legacy advertisement packet limit.
/// </summary>
public sealed record BleBeaconData(
    byte Version,
    BleBeaconFlags Flags,
    IPAddress IpAddress,
    ushort Port,
    byte[] FingerprintPrefix,
    string DeviceName)
{
    public const ushort ServiceUuid16 = 0xFD9F;
    public const byte CurrentVersion = 1;
    public const int ServiceDataPayloadLength = 13;
    public const int FingerprintPrefixLength = 6;
    public const int LanProbePort = 51840;

    public static byte[] EncodeServiceData(
        IPAddress ipv4,
        ushort port,
        ReadOnlySpan<byte> fingerprintPrefix,
        BleBeaconFlags flags = BleBeaconFlags.None)
    {
        if (ipv4.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new ArgumentException("Only IPv4 addresses are supported in compact BLE beacon.", nameof(ipv4));
        if (fingerprintPrefix.Length < FingerprintPrefixLength)
            throw new ArgumentException($"Fingerprint prefix must be at least {FingerprintPrefixLength} bytes.", nameof(fingerprintPrefix));

        byte[] buffer = new byte[ServiceDataPayloadLength];
        buffer[0] = (byte)((CurrentVersion << 4) | ((byte)flags & 0x0F));
        ipv4.TryWriteBytes(buffer.AsSpan(1, 4), out _);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(5, 2), port);
        fingerprintPrefix[..FingerprintPrefixLength].CopyTo(buffer.AsSpan(7, FingerprintPrefixLength));
        return buffer;
    }

    public static bool TryDecodeServiceData(
        ReadOnlySpan<byte> serviceData,
        string? deviceName,
        out BleBeaconData? result)
    {
        result = null;
        if (serviceData.Length < ServiceDataPayloadLength)
            return false;

        byte header = serviceData[0];
        byte version = (byte)(header >> 4);
        if (version != CurrentVersion)
            return false;

        var flags = (BleBeaconFlags)(header & 0x0F);
        var ip = new IPAddress(serviceData.Slice(1, 4));
        ushort port = BinaryPrimitives.ReadUInt16BigEndian(serviceData.Slice(5, 2));
        byte[] prefix = serviceData.Slice(7, FingerprintPrefixLength).ToArray();

        string fallbackPrefix = flags.HasFlag(BleBeaconFlags.IsDesktop) ? "PC" : "Android";
        string cleanName = string.IsNullOrWhiteSpace(deviceName) ? $"{fallbackPrefix}-{Convert.ToHexString(prefix[..2])}" : deviceName.Trim();
        result = new BleBeaconData(version, flags, ip, port, prefix, cleanName);
        return true;
    }

    /// <summary>
    /// Truncates a UTF-8 device name so it fits inside a legacy 31-byte BLE advertisement packet.
    /// Flags (3B) + ServiceData AD (2B header + 2B UUID + 13B payload = 17B) = 20B used -> 11B left (2B AD header + 9B UTF-8).
    /// </summary>
    public static string TruncateForLegacyBleName(string name, int maxUtf8Bytes = 9)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Operon";

        var trimmed = name.Trim();
        var encoding = Encoding.UTF8;
        if (encoding.GetByteCount(trimmed) <= maxUtf8Bytes)
            return trimmed;

        var sb = new StringBuilder();
        int bytes = 0;
        foreach (var rune in trimmed.EnumerateRunes())
        {
            int runeBytes = rune.Utf8SequenceLength;
            if (bytes + runeBytes > maxUtf8Bytes)
                break;
            sb.Append(rune.ToString());
            bytes += runeBytes;
        }
        return sb.Length > 0 ? sb.ToString() : "Operon";
    }

    public string FingerprintHexPrefix => Convert.ToHexString(FingerprintPrefix);
    public bool IsDesktop => Flags.HasFlag(BleBeaconFlags.IsDesktop);
    public PeerKind Kind => IsDesktop ? PeerKind.Desktop : PeerKind.Android;
}
