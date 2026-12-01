using System.Net;
using System.Security.Cryptography;
using Operon.Core.Security;
using Operon.Core.Transfer;

namespace Operon.Core.Tests;

public sealed class EndToEndTransferTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "OperonE2E_" + Guid.NewGuid().ToString("N"));

    public EndToEndTransferTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task ParallelMultiStreamTransfer_WithPinPairingAndAutoAcceptFollowup_TransfersExactBytes()
    {
        string srcDir = Path.Combine(_root, "src");
        string dstDir = Path.Combine(_root, "dst");
        Directory.CreateDirectory(Path.Combine(srcDir, "Photos", "2026"));

        // 10 MB multi-chunk file + small file + nested folder file + 0-byte file
        string largeFile = Path.Combine(srcDir, "large_video.bin");
        byte[] largeBytes = RandomNumberGenerator.GetBytes(10 * 1024 * 1024 + 137);
        await File.WriteAllBytesAsync(largeFile, largeBytes);

        string nestedFile = Path.Combine(srcDir, "Photos", "2026", "shot.bin");
        byte[] nestedBytes = RandomNumberGenerator.GetBytes(250_000);
        await File.WriteAllBytesAsync(nestedFile, nestedBytes);

        string emptyFile = Path.Combine(srcDir, "empty.txt");
        await File.WriteAllBytesAsync(emptyFile, []);

        using var serverId = DeviceIdentity.LoadOrCreate(Path.Combine(_root, "server.pfx"), "Pixel9");
        using var clientId = DeviceIdentity.LoadOrCreate(Path.Combine(_root, "client.pfx"), "WinPC");

        var serverTrust = new FileTrustStore(Path.Combine(_root, "server_trust.json"));
        var clientTrust = new FileTrustStore(Path.Combine(_root, "client_trust.json"));

        await using var receiver = new HighSpeedReceiver(serverId, serverTrust, "Pixel 9 Pro", dstDir);
        string? generatedPin = null;
        var pinTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.PairingPinGenerated += (_, pin) =>
        {
            generatedPin = pin;
            pinTcs.TrySetResult(pin);
        };

        var receiverCompletedTcs = new TaskCompletionSource<TransferResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? receiverError = null;
        receiver.TransferCompleted += res => receiverCompletedTcs.TrySetResult(res);
        receiver.TransferFailed += err => receiverError = err;

        receiver.Start(IPAddress.Loopback, port: 0);

        var sender = new HighSpeedSender(clientId, clientTrust, "TestPC");
        var inputs = new List<TransferInputFile>
        {
            new(largeFile, "large_video.bin", largeBytes.Length),
            new(nestedFile, "Photos/2026/shot.bin", nestedBytes.Length),
            new(emptyFile, "empty.txt", 0)
        };

        var snapshots = new List<TransferProgressSnapshot>();
        var progress = new Progress<TransferProgressSnapshot>(s =>
        {
            lock (snapshots) snapshots.Add(s);
        });

        // Transfer #1: triggers 6-digit PIN pairing
        try
        {
            var result1 = await sender.SendAsync(
                IPAddress.Loopback,
                receiver.ListeningPort,
                inputs,
                requestPinAsync: async (_, ct) => await pinTcs.Task.WaitAsync(ct),
                progress: progress,
                streamCount: 6,
                chunkSize: 1024 * 1024);

            var rxRes = await receiverCompletedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(receiverError);
            Assert.NotNull(generatedPin);
            Assert.Equal(3, result1.FilesTransferred);
            Assert.Equal(3, rxRes.FilesTransferred);
            Assert.Equal(largeBytes.Length + nestedBytes.Length, result1.TotalBytes);
        }
        catch (Exception ex) when (receiverError is not null)
        {
            throw new Exception($"Sender failed: {ex.Message} | Receiver error: {receiverError}", ex);
        }

        // Verify exact contents
        Assert.Equal(largeBytes, await File.ReadAllBytesAsync(Path.Combine(dstDir, "large_video.bin")));
        Assert.Equal(nestedBytes, await File.ReadAllBytesAsync(Path.Combine(dstDir, "Photos", "2026", "shot.bin")));
        Assert.True(File.Exists(Path.Combine(dstDir, "empty.txt")));
        Assert.NotEmpty(snapshots);

        // Transfer #2: same trusted PC -> zero-click auto-accept (requestPinAsync must NOT be called) + conflict rename
        bool pinRequestedAgain = false;
        var result2 = await sender.SendAsync(
            IPAddress.Loopback,
            receiver.ListeningPort,
            [new TransferInputFile(nestedFile, "Photos/2026/shot.bin", nestedBytes.Length)],
            requestPinAsync: (_, _) =>
            {
                pinRequestedAgain = true;
                return Task.FromResult<string?>(null);
            },
            streamCount: 4,
            chunkSize: 1024 * 1024);

        Assert.False(pinRequestedAgain);
        Assert.Equal(1, result2.FilesTransferred);
        Assert.True(File.Exists(Path.Combine(dstDir, "Photos", "2026", "shot (1).bin")));
    }

    [Fact]
    public async Task PairAsync_PairsWithoutSendingFiles_ThenSubsequentSendRequiresNoPin()
    {
        string srcDir = Path.Combine(_root, "pair_src");
        string dstDir = Path.Combine(_root, "pair_dst");
        Directory.CreateDirectory(srcDir);

        string sampleFile = Path.Combine(srcDir, "hello.txt");
        await File.WriteAllTextAsync(sampleFile, "operon-pair-first");

        using var serverId = DeviceIdentity.LoadOrCreate(Path.Combine(_root, "p_server.pfx"), "Pixel 9");
        using var clientId = DeviceIdentity.LoadOrCreate(Path.Combine(_root, "p_client.pfx"), "WinPC");

        var serverTrust = new FileTrustStore(Path.Combine(_root, "p_server_trust.json"));
        var clientTrust = new FileTrustStore(Path.Combine(_root, "p_client_trust.json"));

        await using var receiver = new HighSpeedReceiver(serverId, serverTrust, "Pixel 9 Pro", dstDir);
        var pinTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.PairingPinGenerated += (_, pin) => pinTcs.TrySetResult(pin);
        string? rxError = null;
        receiver.TransferFailed += err => rxError = err;
        receiver.Start(IPAddress.Loopback, port: 0);

        var sender = new HighSpeedSender(clientId, clientTrust, "TestPC");
        string pairedName = await sender.PairAsync(
            IPAddress.Loopback,
            receiver.ListeningPort,
            async (_, ct) => await pinTcs.Task.WaitAsync(ct));

        Assert.Equal("Pixel 9 Pro", pairedName);
        Assert.Null(rxError);
        Assert.True(clientTrust.HasTrustedPrefix(Convert.ToHexString(serverId.GetFingerprintPrefix())));
        Assert.True(serverTrust.IsTrusted(clientId.Fingerprint));

        bool askedPinOnSend = false;
        var result = await sender.SendAsync(
            IPAddress.Loopback,
            receiver.ListeningPort,
            [new TransferInputFile(sampleFile, "hello.txt", new FileInfo(sampleFile).Length)],
            (_, _) =>
            {
                askedPinOnSend = true;
                return Task.FromResult<string?>(null);
            });

        Assert.False(askedPinOnSend);
        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal("operon-pair-first", await File.ReadAllTextAsync(Path.Combine(dstDir, "hello.txt")));
    }

    [Fact]
    public async Task TurboRawTcpTransfer_TransfersMultiChunkExactBytes_WithTlsControlAuth()
    {
        string srcDir = Path.Combine(_root, "turbo_src");
        string dstDir = Path.Combine(_root, "turbo_dst");
        Directory.CreateDirectory(srcDir);

        string bigFile = Path.Combine(srcDir, "movie_chunked.bin");
        byte[] bigBytes = RandomNumberGenerator.GetBytes(9 * 1024 * 1024 + 777);
        await File.WriteAllBytesAsync(bigFile, bigBytes);

        using var serverId = DeviceIdentity.LoadOrCreate(Path.Combine(_root, "t_server.pfx"), "TabS11");
        using var clientId = DeviceIdentity.LoadOrCreate(Path.Combine(_root, "t_client.pfx"), "WinPC");

        var serverTrust = new FileTrustStore(Path.Combine(_root, "t_server_trust.json"));
        var clientTrust = new FileTrustStore(Path.Combine(_root, "t_client_trust.json"));
        serverTrust.Trust(clientId.Fingerprint, "WinPC");

        await using var receiver = new HighSpeedReceiver(serverId, serverTrust, "Tab S11", dstDir);
        string? rxError = null;
        receiver.TransferFailed += err => rxError = err;
        receiver.Start(IPAddress.Loopback, port: 0);

        var sender = new HighSpeedSender(clientId, clientTrust, "WinPC");
        var res = await sender.SendAsync(
            IPAddress.Loopback,
            receiver.ListeningPort,
            [new TransferInputFile(bigFile, "movie_chunked.bin", bigBytes.Length)],
            (_, _) => Task.FromResult<string?>(null),
            streamCount: 4,
            chunkSize: 2 * 1024 * 1024,
            usePlainDataStreams: true);

        Assert.Null(rxError);
        Assert.Equal(1, res.FilesTransferred);
        Assert.Equal(bigBytes, await File.ReadAllBytesAsync(Path.Combine(dstDir, "movie_chunked.bin")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
