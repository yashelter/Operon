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

    [Fact]
    public async Task MultiFileTransfer_CommitsEachFileImmediatelyUponCompletion()
    {
        string srcDir = Path.Combine(_root, "imm_src");
        string dstDir = Path.Combine(_root, "imm_dst");
        Directory.CreateDirectory(srcDir);

        string smallFile = Path.Combine(srcDir, "first_small.bin");
        byte[] smallBytes = RandomNumberGenerator.GetBytes(32 * 1024);
        await File.WriteAllBytesAsync(smallFile, smallBytes);

        string bigFile = Path.Combine(srcDir, "second_large.bin");
        byte[] bigBytes = RandomNumberGenerator.GetBytes(6 * 1024 * 1024);
        await File.WriteAllBytesAsync(bigFile, bigBytes);

        using var serverId = DeviceIdentity.LoadOrCreate(Path.Combine(_root, "i_server.pfx"), "Pixel");
        using var clientId = DeviceIdentity.LoadOrCreate(Path.Combine(_root, "i_client.pfx"), "WinPC");

        var serverTrust = new FileTrustStore(Path.Combine(_root, "i_server_trust.json"));
        var clientTrust = new FileTrustStore(Path.Combine(_root, "i_client_trust.json"));
        serverTrust.Trust(clientId.Fingerprint, "WinPC");

        await using var receiver = new HighSpeedReceiver(serverId, serverTrust, "Pixel", dstDir);
        bool firstWasCommittedOnEvent = false;
        var receivedNames = new List<string>();
        receiver.FileReceived += info =>
        {
            lock (receivedNames)
            {
                receivedNames.Add(info.RelativePath);
                if (info.RelativePath == "first_small.bin")
                    firstWasCommittedOnEvent = File.Exists(info.SavedFullPath);
            }
        };
        receiver.Start(IPAddress.Loopback, port: 0);

        var sender = new HighSpeedSender(clientId, clientTrust, "WinPC");
        await sender.SendAsync(
            IPAddress.Loopback,
            receiver.ListeningPort,
            [
                new TransferInputFile(smallFile, "first_small.bin", smallBytes.Length),
                new TransferInputFile(bigFile, "second_large.bin", bigBytes.Length)
            ],
            (_, _) => Task.FromResult<string?>(null),
            streamCount: 2,
            chunkSize: 1024 * 1024,
            usePlainDataStreams: true);

        Assert.True(firstWasCommittedOnEvent);
        Assert.Contains("first_small.bin", receivedNames);
        Assert.Contains("second_large.bin", receivedNames);
    }

    [Fact]
    public void BleBeaconAndLanProbe_PreservePeerKindAndBackwardCompatibility()
    {
        byte[] prefix = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF];
        var ip = IPAddress.Parse("192.168.1.42");

        byte[] desktopEncoded = Operon.Core.Discovery.BleBeaconData.EncodeServiceData(
            ip, 51841, prefix, Operon.Core.Discovery.BleBeaconFlags.IsDesktop | Operon.Core.Discovery.BleBeaconFlags.PairingRequired);
        Assert.True(Operon.Core.Discovery.BleBeaconData.TryDecodeServiceData(desktopEncoded, null, out var desktopBeacon));
        Assert.NotNull(desktopBeacon);
        Assert.True(desktopBeacon.IsDesktop);
        Assert.Equal(Operon.Core.Discovery.PeerKind.Desktop, desktopBeacon.Kind);
        Assert.StartsWith("PC-", desktopBeacon.DeviceName);

        byte[] resp = Operon.Core.Discovery.LanDiscoveryProtocol.BuildProbeResponse(
            desktopBeacon with { DeviceName = "Workstation" });
        Assert.True(Operon.Core.Discovery.LanDiscoveryProtocol.TryParseProbeResponse(resp, out var parsedDesktop));
        Assert.NotNull(parsedDesktop);
        Assert.True(parsedDesktop.IsDesktop);
        Assert.Equal("Workstation", parsedDesktop.DeviceName);

        // Older packet without IsDesktop field should default to Android
        byte[] legacyJson = System.Text.Encoding.UTF8.GetBytes(
            """{"Magic":"OPERON_HERE","DeviceName":"Pixel 9","IpAddress":"192.168.1.50","Port":51841,"FingerprintPrefixHex":"AABBCCDDEEFF","PairingRequired":false}""");
        Assert.True(Operon.Core.Discovery.LanDiscoveryProtocol.TryParseProbeResponse(legacyJson, out var parsedLegacy));
        Assert.NotNull(parsedLegacy);
        Assert.False(parsedLegacy.IsDesktop);
        Assert.Equal(Operon.Core.Discovery.PeerKind.Android, parsedLegacy.Kind);
    }

    [Fact]
    public async Task SendAsync_WithCustomOutgoingFileSource_TransfersExactBytes()
    {
        string srcDir = Path.Combine(_root, "custom_src");
        string dstDir = Path.Combine(_root, "custom_dst");
        Directory.CreateDirectory(srcDir);

        string filePath = Path.Combine(srcDir, "payload.bin");
        byte[] data = RandomNumberGenerator.GetBytes(512 * 1024 + 99);
        await File.WriteAllBytesAsync(filePath, data);

        using var serverId = DeviceIdentity.LoadOrCreate(Path.Combine(_root, "c_server.pfx"), "DesktopRx");
        using var clientId = DeviceIdentity.LoadOrCreate(Path.Combine(_root, "c_client.pfx"), "PhoneTx");

        var serverTrust = new FileTrustStore(Path.Combine(_root, "c_server_trust.json"));
        var clientTrust = new FileTrustStore(Path.Combine(_root, "c_client_trust.json"));
        serverTrust.Trust(clientId.Fingerprint, "PhoneTx");

        await using var receiver = new HighSpeedReceiver(serverId, serverTrust, "DesktopRx", dstDir);
        receiver.Start(IPAddress.Loopback, port: 0);

        IOutgoingFileSource[] sources =
        [
            new LocalPathFileSource(new TransferInputFile(filePath, "from_phone.bin", data.Length))
        ];

        var sender = new HighSpeedSender(clientId, clientTrust, "PhoneTx");
        var res = await sender.SendAsync(
            IPAddress.Loopback,
            receiver.ListeningPort,
            sources,
            (_, _) => Task.FromResult<string?>(null),
            streamCount: 2,
            chunkSize: 256 * 1024,
            usePlainDataStreams: true);

        Assert.Equal(1, res.FilesTransferred);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(dstDir, "from_phone.bin")));
    }

    [Fact]
    public async Task LowFreeSpace_PreFlightRejectsBeforeSending_AndReflectsPreviousFileUsage()
    {
        string srcDir = Path.Combine(_root, "space_src");
        string dstDir = Path.Combine(_root, "space_dst");
        Directory.CreateDirectory(srcDir);

        byte[] data1 = RandomNumberGenerator.GetBytes(300 * 1024);
        byte[] data2 = RandomNumberGenerator.GetBytes(300 * 1024);
        string file1 = Path.Combine(srcDir, "first.bin");
        string file2 = Path.Combine(srcDir, "second.bin");
        await File.WriteAllBytesAsync(file1, data1);
        await File.WriteAllBytesAsync(file2, data2);

        // Enough for first.bin (300 KB), NOT enough for second.bin after first.bin consumes space.
        var limitedStorage = new SimulatedQuotaStorage(new DirectoryFileStorage(dstDir), initialFreeBytes: 450 * 1024);

        using var serverId = DeviceIdentity.LoadOrCreate(Path.Combine(_root, "s_server.pfx"), "Pixel");
        using var clientId = DeviceIdentity.LoadOrCreate(Path.Combine(_root, "s_client.pfx"), "WinPC");

        var serverTrust = new FileTrustStore(Path.Combine(_root, "s_server_trust.json"));
        var clientTrust = new FileTrustStore(Path.Combine(_root, "s_client_trust.json"));
        serverTrust.Trust(clientId.Fingerprint, "WinPC");

        await using var receiver = new HighSpeedReceiver(serverId, serverTrust, "Pixel", limitedStorage);
        receiver.Start(IPAddress.Loopback, port: 0);

        var sender = new HighSpeedSender(clientId, clientTrust, "WinPC");

        // File 1 fits -> succeeds and consumes 300 KB from simulated quota.
        var res1 = await sender.SendAsync(
            IPAddress.Loopback,
            receiver.ListeningPort,
            [new TransferInputFile(file1, "first.bin", data1.Length)],
            (_, _) => Task.FromResult<string?>(null),
            streamCount: 2,
            chunkSize: 128 * 1024,
            usePlainDataStreams: true);
        Assert.Equal(1, res1.FilesTransferred);

        // File 2 no longer fits -> rejected immediately with InsufficientStorage message.
        var ex = await Assert.ThrowsAsync<IOException>(() => sender.SendAsync(
            IPAddress.Loopback,
            receiver.ListeningPort,
            [new TransferInputFile(file2, "second.bin", data2.Length)],
            (_, _) => Task.FromResult<string?>(null),
            streamCount: 2,
            chunkSize: 128 * 1024,
            usePlainDataStreams: true));
        Assert.Contains("Недостаточно места", ex.Message);
    }

    [Fact]
    public async Task ReceiverCommitFailureMidTransfer_CancelsSenderImmediatelyWithoutHanging()
    {
        string srcDir = Path.Combine(_root, "fail_src");
        string dstDir = Path.Combine(_root, "fail_dst");
        Directory.CreateDirectory(srcDir);

        byte[] data = RandomNumberGenerator.GetBytes(2 * 1024 * 1024);
        string file = Path.Combine(srcDir, "boom.bin");
        await File.WriteAllBytesAsync(file, data);

        var failingStorage = new FailingCommitStorage(new DirectoryFileStorage(dstDir));

        using var serverId = DeviceIdentity.LoadOrCreate(Path.Combine(_root, "f_server.pfx"), "Pixel");
        using var clientId = DeviceIdentity.LoadOrCreate(Path.Combine(_root, "f_client.pfx"), "WinPC");

        var serverTrust = new FileTrustStore(Path.Combine(_root, "f_server_trust.json"));
        var clientTrust = new FileTrustStore(Path.Combine(_root, "f_client_trust.json"));
        serverTrust.Trust(clientId.Fingerprint, "WinPC");

        await using var receiver = new HighSpeedReceiver(serverId, serverTrust, "Pixel", failingStorage);
        receiver.Start(IPAddress.Loopback, port: 0);

        var sender = new HighSpeedSender(clientId, clientTrust, "WinPC");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ex = await Assert.ThrowsAsync<IOException>(() => sender.SendAsync(
            IPAddress.Loopback,
            receiver.ListeningPort,
            [new TransferInputFile(file, "boom.bin", data.Length)],
            (_, _) => Task.FromResult<string?>(null),
            streamCount: 2,
            chunkSize: 512 * 1024,
            cancellationToken: cts.Token,
            usePlainDataStreams: true));

        Assert.Contains("Недостаточно места", ex.Message);
    }

    private sealed class SimulatedQuotaStorage(IReceivedFileStorage inner, long initialFreeBytes) : IReceivedFileStorage
    {
        private long _freeBytes = initialFreeBytes;

        public long? GetAvailableFreeSpaceBytes() => Interlocked.Read(ref _freeBytes);

        public IReceivedFileHandle OpenForWrite(string sanitizedRelativePath, long expectedSize)
        {
            var handle = inner.OpenForWrite(sanitizedRelativePath, expectedSize);
            return new QuotaHandle(handle, expectedSize, this);
        }

        private sealed class QuotaHandle(IReceivedFileHandle inner, long expectedSize, SimulatedQuotaStorage owner) : IReceivedFileHandle
        {
            public string RelativePath => inner.RelativePath;
            public string DisplayPath => inner.DisplayPath;
            public Microsoft.Win32.SafeHandles.SafeFileHandle Handle => inner.Handle;
            public void Commit()
            {
                inner.Commit();
                Interlocked.Add(ref owner._freeBytes, -expectedSize);
            }
            public void Abort() => inner.Abort();
            public void Dispose() => inner.Dispose();
        }
    }

    private sealed class FailingCommitStorage(IReceivedFileStorage inner) : IReceivedFileStorage
    {
        public IReceivedFileHandle OpenForWrite(string sanitizedRelativePath, long expectedSize)
            => new FailingHandle(inner.OpenForWrite(sanitizedRelativePath, expectedSize));

        private sealed class FailingHandle(IReceivedFileHandle inner) : IReceivedFileHandle
        {
            public string RelativePath => inner.RelativePath;
            public string DisplayPath => inner.DisplayPath;
            public Microsoft.Win32.SafeHandles.SafeFileHandle Handle => inner.Handle;
            public void Commit() => throw new InsufficientStorageException("Недостаточно места на получателе (disk full).");
            public void Abort() => inner.Abort();
            public void Dispose() => inner.Dispose();
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
