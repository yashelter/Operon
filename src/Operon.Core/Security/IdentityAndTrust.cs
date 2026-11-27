using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Operon.Core.Security;

public sealed record TrustedPeer(string Fingerprint, string DeviceName, DateTimeOffset PairedAtUtc);

public interface ITrustStore
{
    bool IsTrusted(string fingerprint);
    void Trust(string fingerprint, string deviceName);
    void Revoke(string fingerprint);
    IReadOnlyList<TrustedPeer> GetAll();
}

public sealed class FileTrustStore : ITrustStore
{
    private readonly string _filePath;
    private readonly Lock _gate = new();
    private Dictionary<string, TrustedPeer> _peers = new(StringComparer.OrdinalIgnoreCase);

    public FileTrustStore(string filePath)
    {
        _filePath = filePath;
        Load();
    }

    public bool IsTrusted(string fingerprint)
    {
        lock (_gate)
        {
            return _peers.ContainsKey(fingerprint);
        }
    }

    public void Trust(string fingerprint, string deviceName)
    {
        lock (_gate)
        {
            _peers[fingerprint] = new TrustedPeer(fingerprint.ToUpperInvariant(), deviceName, DateTimeOffset.UtcNow);
            Save();
        }
    }

    public void Revoke(string fingerprint)
    {
        lock (_gate)
        {
            if (_peers.Remove(fingerprint))
                Save();
        }
    }

    public IReadOnlyList<TrustedPeer> GetAll()
    {
        lock (_gate)
        {
            return _peers.Values.OrderByDescending(p => p.PairedAtUtc).ToList();
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath))
                return;
            var json = File.ReadAllText(_filePath);
            var list = JsonSerializer.Deserialize<List<TrustedPeer>>(json);
            if (list is null)
                return;
            _peers = list.ToDictionary(p => p.Fingerprint, p => p, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            _peers = new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void Save()
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(_peers.Values.ToList(), new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_filePath, json);
    }
}

public sealed class DeviceIdentity : IDisposable
{
    public X509Certificate2 Certificate { get; }
    public string Fingerprint { get; }
    public byte[] FingerprintBytes { get; }

    private DeviceIdentity(X509Certificate2 certificate)
    {
        Certificate = certificate;
        FingerprintBytes = certificate.GetCertHash(HashAlgorithmName.SHA256);
        Fingerprint = Convert.ToHexString(FingerprintBytes);
    }

    public byte[] GetFingerprintPrefix(int length = 6) => FingerprintBytes[..length];

    public static DeviceIdentity LoadOrCreate(string pfxPath, string commonName)
    {
        if (File.Exists(pfxPath))
        {
            try
            {
                var loaded = X509CertificateLoader.LoadPkcs12FromFile(
                    pfxPath,
                    password: null,
                    X509KeyStorageFlags.Exportable);
                if (loaded.NotAfter > DateTime.UtcNow.AddDays(30))
                    return new DeviceIdentity(loaded);
                loaded.Dispose();
            }
            catch
            {
                // Regenerate corrupted or incompatible cert.
            }
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN={commonName}", ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyAgreement, false));

        var now = DateTimeOffset.UtcNow;
        var cert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(10));
        var pfxBytes = cert.Export(X509ContentType.Pkcs12);
        cert.Dispose();

        var dir = Path.GetDirectoryName(pfxPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllBytes(pfxPath, pfxBytes);

        var persisted = X509CertificateLoader.LoadPkcs12(pfxBytes, password: null, X509KeyStorageFlags.Exportable);
        return new DeviceIdentity(persisted);
    }

    public static string ComputeCertFingerprint(X509Certificate cert) =>
        Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));

    public void Dispose() => Certificate.Dispose();
}

/// <summary>
/// Binds the 6-digit pairing PIN to both TLS certificate fingerprints and the server's random nonce
/// via HMAC-SHA256 so the PIN is never transmitted over the wire.
/// </summary>
public static class PairingProof
{
    public static string GeneratePin() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    public static string ComputeProof(string pin, string clientFingerprint, string serverFingerprint, string serverNonceHex)
    {
        byte[] key = Encoding.UTF8.GetBytes(pin.Trim());
        byte[] message = Encoding.UTF8.GetBytes($"{clientFingerprint.ToUpperInvariant()}|{serverFingerprint.ToUpperInvariant()}|{serverNonceHex}");
        byte[] mac = HMACSHA256.HashData(key, message);
        return Convert.ToHexString(mac);
    }

    public static bool VerifyProof(string expectedPin, string clientFingerprint, string serverFingerprint, string serverNonceHex, string providedProofHex)
    {
        try
        {
            string expectedHex = ComputeProof(expectedPin, clientFingerprint, serverFingerprint, serverNonceHex);
            byte[] a = Convert.FromHexString(expectedHex);
            byte[] b = Convert.FromHexString(providedProofHex);
            return CryptographicOperations.FixedTimeEquals(a, b);
        }
        catch
        {
            return false;
        }
    }
}
