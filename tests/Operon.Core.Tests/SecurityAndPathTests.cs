using Operon.Core.Security;
using Operon.Core.Transfer;

namespace Operon.Core.Tests;

public sealed class SecurityAndPathTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "OperonTests_" + Guid.NewGuid().ToString("N"));

    public SecurityAndPathTests() => Directory.CreateDirectory(_tempDir);

    [Fact]
    public void DeviceIdentity_PersistsSameFingerprintAcrossReloads()
    {
        string pfx = Path.Combine(_tempDir, "id.pfx");
        using var id1 = DeviceIdentity.LoadOrCreate(pfx, "OperonTest");
        using var id2 = DeviceIdentity.LoadOrCreate(pfx, "OperonTest");

        Assert.Equal(id1.Fingerprint, id2.Fingerprint);
        Assert.Equal(6, id1.GetFingerprintPrefix().Length);
    }

    [Fact]
    public void PairingProof_ValidatesCorrectPinAndRejectsWrongPin()
    {
        string pin = "482917";
        string clientFp = "AABBCC";
        string serverFp = "112233";
        string nonce = "DEADBEEF";

        string proof = PairingProof.ComputeProof(pin, clientFp, serverFp, nonce);
        Assert.True(PairingProof.VerifyProof(pin, clientFp, serverFp, nonce, proof));
        Assert.False(PairingProof.VerifyProof("000000", clientFp, serverFp, nonce, proof));
    }

    [Fact]
    public void ClientProof_VerifiesOwnSignatureAndRejectsForeignOrTamperedOnes()
    {
        using var alice = DeviceIdentity.LoadOrCreate(Path.Combine(_tempDir, "alice.pfx"), "Alice");
        using var mallory = DeviceIdentity.LoadOrCreate(Path.Combine(_tempDir, "mallory.pfx"), "Mallory");

        byte[] payload = ClientAuth.BuildSignedPayload("AABBCCDD", "SERVERFP", alice.Fingerprint);
        byte[] sig = alice.Sign(payload);

        Assert.True(DeviceIdentity.VerifySignature(alice.CertificateDer, payload, sig));
        // Mallory cannot impersonate Alice even if she knows Alice's certificate/fingerprint.
        Assert.False(DeviceIdentity.VerifySignature(alice.CertificateDer, payload, mallory.Sign(payload)));
        // Replay against a different nonce must fail.
        byte[] otherPayload = ClientAuth.BuildSignedPayload("11223344", "SERVERFP", alice.Fingerprint);
        Assert.False(DeviceIdentity.VerifySignature(alice.CertificateDer, otherPayload, sig));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("sub/../../escape.txt")]
    [InlineData("/rooted/file.txt")]
    [InlineData("C:/win/file.txt")]
    public void PathSanitizer_RejectsTraversalAndRootedPaths(string badPath)
    {
        Assert.Throws<InvalidDataException>(() => PathSanitizer.SanitizeRelativePath(badPath));
    }

    [Fact]
    public void GetUniqueDestinationPath_AppendsSuffixWhenFileExists()
    {
        string first = PathSanitizer.GetUniqueDestinationPath(_tempDir, "docs/report.pdf");
        File.WriteAllText(first, "v1");

        string second = PathSanitizer.GetUniqueDestinationPath(_tempDir, "docs/report.pdf");
        Assert.EndsWith("report (1).pdf", second);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
