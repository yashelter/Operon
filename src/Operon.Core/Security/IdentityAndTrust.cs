using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Operon.Core.Security;

public sealed record TrustedPeer(string Fingerprint, string DeviceName, DateTimeOffset PairedAtUtc);

public interface ITrustStore
{
    bool IsTrusted(string fingerprint);
    bool HasTrustedPrefix(string fingerprintPrefixHex);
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

    public bool HasTrustedPrefix(string fingerprintPrefixHex)
    {
        if (string.IsNullOrWhiteSpace(fingerprintPrefixHex))
            return false;

        lock (_gate)
        {
            return _peers.Keys.Any(fp => fp.StartsWith(fingerprintPrefixHex, StringComparison.OrdinalIgnoreCase));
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

/// <summary>
/// Device identity = self-signed RSA-2048 X.509 certificate.
/// RSA is used (instead of ECDSA) because it is the most widely supported key type for
/// SslStream server mode on Android. The same key also signs the application-layer
/// authentication proof, so no TLS client certificate (mTLS) is required.
/// </summary>
public sealed class DeviceIdentity : IDisposable
{
    public X509Certificate2 Certificate { get; }
    public string Fingerprint { get; }
    public byte[] FingerprintBytes { get; }
    public byte[] CertificateDer { get; }

    private DeviceIdentity(X509Certificate2 certificate)
    {
        Certificate = certificate;
        CertificateDer = certificate.RawData;
        FingerprintBytes = SHA256.HashData(CertificateDer);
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

                bool usable = loaded.NotAfter > DateTime.UtcNow.AddDays(30)
                              && loaded.HasPrivateKey
                              && loaded.GetRSAPrivateKey() is not null;
                if (usable)
                    return new DeviceIdentity(loaded);
                loaded.Dispose();
            }
            catch
            {
                // Regenerate corrupted or incompatible (e.g. legacy ECDSA) identity.
            }
        }

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={commonName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], false)); // serverAuth + clientAuth

        var now = DateTimeOffset.UtcNow;
        using var cert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(10));
        byte[] pfxBytes = cert.Export(X509ContentType.Pkcs12);

        var dir = Path.GetDirectoryName(pfxPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllBytes(pfxPath, pfxBytes);

        var persisted = X509CertificateLoader.LoadPkcs12(pfxBytes, password: null, X509KeyStorageFlags.Exportable);
        return new DeviceIdentity(persisted);
    }

    public static string ComputeCertFingerprint(X509Certificate cert) =>
        Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));

    public static string ComputeFingerprintFromDer(ReadOnlySpan<byte> der) =>
        Convert.ToHexString(SHA256.HashData(der));

    /// <summary>Proves possession of this identity's private key (RSA PKCS#1 v1.5 / SHA-256).</summary>
    public byte[] Sign(ReadOnlySpan<byte> data)
    {
        using var rsa = Certificate.GetRSAPrivateKey()
                        ?? throw new InvalidOperationException("Identity has no RSA private key.");
        return rsa.SignData(data.ToArray(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    public static bool VerifySignature(ReadOnlySpan<byte> certificateDer, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        try
        {
            using var cert = X509CertificateLoader.LoadCertificate(certificateDer);
            using var rsa = cert.GetRSAPublicKey();
            return rsa is not null &&
                   rsa.VerifyData(data.ToArray(), signature.ToArray(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose() => Certificate.Dispose();
}

/// <summary>
/// Application-layer client authentication: the client signs the server's random nonce together with
/// both fingerprints. This replaces TLS client certificates, which are unreliable in Android server mode.
/// </summary>
public static class ClientAuth
{
    public static byte[] BuildSignedPayload(string serverNonceHex, string serverFingerprint, string clientFingerprint) =>
        Encoding.UTF8.GetBytes(
            $"operon-auth-v1|{serverNonceHex}|{serverFingerprint.ToUpperInvariant()}|{clientFingerprint.ToUpperInvariant()}");
}

/// <summary>
/// Binds the 6-digit pairing PIN to both certificate fingerprints and the server's random nonce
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
