using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Hashing;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;
using Operon.Core.Diagnostics;
using Operon.Core.Protocol;
using Operon.Core.Security;

namespace Operon.Core.Transfer;

public sealed class HighSpeedReceiver : IAsyncDisposable
{
    private const int IoBufferSize = 1024 * 1024;

    private readonly DeviceIdentity _identity;
    private readonly ITrustStore _trustStore;
    private readonly string _deviceName;
    private readonly string _destinationRoot;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    private readonly ConcurrentDictionary<string, ActiveSession> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public ushort ListeningPort { get; private set; }

    public event Action<string, string>? PairingPinGenerated;
    public event Action<string>? PeerPaired;
    public event Action<TransferProgressSnapshot>? TransferProgressChanged;
    public event Action<ReceivedFileInfo>? FileReceived;
    public event Action<TransferResult>? TransferCompleted;
    public event Action<string>? TransferFailed;

    public HighSpeedReceiver(
        DeviceIdentity identity,
        ITrustStore trustStore,
        string deviceName,
        string destinationRoot)
    {
        _identity = identity;
        _trustStore = trustStore;
        _deviceName = deviceName;
        _destinationRoot = destinationRoot;
    }

    public void Start(IPAddress? bindAddress = null, int port = 0)
    {
        if (_listener is not null)
            return;

        Directory.CreateDirectory(_destinationRoot);
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(bindAddress ?? IPAddress.Any, port);
        _listener.Server.NoDelay = true;
        _listener.Server.ReceiveBufferSize = 4 * 1024 * 1024;
        _listener.Start();

        ListeningPort = (ushort)((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                client.ReceiveBufferSize = 4 * 1024 * 1024;
                client.SendBufferSize = 1024 * 1024;
                _ = Task.Run(() => HandleIncomingStreamAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested)
                    break;
            }
        }
    }

    private async Task HandleIncomingStreamAsync(TcpClient tcpClient, CancellationToken ct)
    {
        using var _ = tcpClient;
        string remote = tcpClient.Client.RemoteEndPoint?.ToString() ?? "?";
        await using var netStream = tcpClient.GetStream();
        await using var ssl = new SslStream(netStream, leaveInnerStreamOpen: false);

        try
        {
            OperonLog.Info($"[recv] incoming connection from {remote}");
            using (var tlsCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                tlsCts.CancelAfter(TimeSpan.FromSeconds(15));
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _identity.Certificate,
                    ClientCertificateRequired = false, // client is authenticated at the application layer (see ClientAuth)
                    EnabledSslProtocols = SslProtocols.None
                }, tlsCts.Token).ConfigureAwait(false);
            }
            OperonLog.Info($"[recv] TLS established with {remote} ({ssl.SslProtocol})");

            var (role, sessionToken, streamIndex) = await ProtocolFraming.ReadStreamHelloAsync(ssl, ct).ConfigureAwait(false);
            if (role == StreamRole.Control)
            {
                await HandleControlSessionAsync(ssl, ct).ConfigureAwait(false);
            }
            else if (role == StreamRole.Data)
            {
                string tokenHex = Convert.ToHexString(sessionToken);
                if (!_sessions.TryGetValue(tokenHex, out var session))
                    throw new InvalidOperationException("Unknown or expired transfer session token.");

                await HandleDataStreamAsync(ssl, session, streamIndex, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            OperonLog.Error($"[recv] connection from {remote} failed", ex);
            TransferFailed?.Invoke(OperonLog.Describe(ex));
        }
    }

    private async Task HandleControlSessionAsync(SslStream ssl, CancellationToken ct)
    {
        var (authType, authPayload) = await ProtocolFraming.ReadControlMessageAsync(ssl, ct).ConfigureAwait(false);
        if (authType != ControlMessageType.AuthRequest)
            throw new InvalidDataException($"Expected AuthRequest, got {authType}.");

        var authReq = ProtocolFraming.DeserializeControl<AuthRequestDto>(authPayload);

        byte[] clientCertDer;
        try
        {
            clientCertDer = Convert.FromBase64String(authReq.CertDerBase64);
        }
        catch (FormatException)
        {
            await RejectAsync(ssl, "Invalid client certificate.", ct).ConfigureAwait(false);
            return;
        }

        string effectiveFingerprint = DeviceIdentity.ComputeFingerprintFromDer(clientCertDer);
        if (!string.Equals(effectiveFingerprint, authReq.CertFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            await RejectAsync(ssl, "Client fingerprint mismatch.", ct).ConfigureAwait(false);
            return;
        }

        bool isTrusted = _trustStore.IsTrusted(effectiveFingerprint);
        string serverNonceHex = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        OperonLog.Info($"[recv] AuthRequest from '{authReq.DeviceName}' fp={effectiveFingerprint[..12]} trusted={isTrusted}");

        await ProtocolFraming.WriteControlMessageAsync(
            ssl,
            ControlMessageType.AuthChallenge,
            new AuthChallengeDto(!isTrusted, _deviceName, _identity.Fingerprint, serverNonceHex),
            ct).ConfigureAwait(false);

        // Proof of private-key possession: nobody can reuse a trusted fingerprint without the key.
        var (proofType, proofPayload) = await ProtocolFraming.ReadControlMessageAsync(ssl, ct).ConfigureAwait(false);
        if (proofType != ControlMessageType.ClientProof)
        {
            await RejectAsync(ssl, "Client proof required.", ct).ConfigureAwait(false);
            return;
        }

        var proofDto = ProtocolFraming.DeserializeControl<ClientProofDto>(proofPayload);
        byte[] signed = ClientAuth.BuildSignedPayload(serverNonceHex, _identity.Fingerprint, effectiveFingerprint);
        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(proofDto.SignatureBase64);
        }
        catch (FormatException)
        {
            await RejectAsync(ssl, "Invalid client proof.", ct).ConfigureAwait(false);
            return;
        }

        if (!DeviceIdentity.VerifySignature(clientCertDer, signed, signature))
        {
            await RejectAsync(ssl, "Client proof verification failed.", ct).ConfigureAwait(false);
            return;
        }

        if (!isTrusted)
        {
            string pin = PairingProof.GeneratePin();
            OperonLog.Info($"[recv] pairing PIN generated for '{authReq.DeviceName}'");
            PairingPinGenerated?.Invoke(authReq.DeviceName, pin);

            using var pinCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            pinCts.CancelAfter(TimeSpan.FromMinutes(2));

            (ControlMessageType pinType, byte[] pinPayload) pinMsg;
            try
            {
                pinMsg = await ProtocolFraming.ReadControlMessageAsync(ssl, pinCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("PIN was not entered within 2 minutes.");
            }

            if (pinMsg.pinType != ControlMessageType.PinVerifyRequest)
            {
                await RejectAsync(ssl, "PIN verification required.", ct).ConfigureAwait(false);
                return;
            }

            var pinReq = ProtocolFraming.DeserializeControl<PinVerifyRequestDto>(pinMsg.pinPayload);
            if (!PairingProof.VerifyProof(pin, effectiveFingerprint, _identity.Fingerprint, serverNonceHex, pinReq.PinProofHex))
            {
                await RejectAsync(ssl, "Invalid pairing PIN.", ct).ConfigureAwait(false);
                return;
            }

            _trustStore.Trust(effectiveFingerprint, authReq.DeviceName);
            OperonLog.Info($"[recv] '{authReq.DeviceName}' paired successfully");
            PeerPaired?.Invoke(authReq.DeviceName);
        }

        byte[] tokenBytes = RandomNumberGenerator.GetBytes(16);
        string tokenHex = Convert.ToHexString(tokenBytes);

        await ProtocolFraming.WriteControlMessageAsync(
            ssl,
            ControlMessageType.AuthResult,
            new AuthResultDto(true, tokenHex, null),
            ct).ConfigureAwait(false);

        // Wait for either PairComplete (explicit pair-only flow) or TransferManifest.
        var (manType, manPayload) = await ProtocolFraming.ReadControlMessageAsync(ssl, ct).ConfigureAwait(false);
        if (manType == ControlMessageType.PairComplete)
        {
            OperonLog.Info($"[recv] pair-only session finished for '{authReq.DeviceName}'");
            return;
        }
        if (manType != ControlMessageType.TransferManifest)
            throw new InvalidDataException($"Expected TransferManifest, got {manType}.");

        var manifest = ProtocolFraming.DeserializeControl<TransferManifestDto>(manPayload);
        using var session = new ActiveSession(tokenHex, manifest, _destinationRoot);

        try
        {
            session.PrepareFiles();
        }
        catch (Exception ex)
        {
            await ProtocolFraming.WriteControlMessageAsync(
                ssl, ControlMessageType.ManifestAck, new ManifestAckDto(false, ex.Message), ct).ConfigureAwait(false);
            return;
        }

        _sessions[tokenHex] = session;
        try
        {
            await ProtocolFraming.WriteControlMessageAsync(
                ssl, ControlMessageType.ManifestAck, new ManifestAckDto(true, null), ct).ConfigureAwait(false);

            // Report live progress until all data streams finish
            using var progressCts = CancellationTokenSource.CreateLinkedTokenSource(ct, session.AllCompletedToken);
            _ = Task.Run(() => ReportSessionProgressLoopAsync(session, progressCts.Token), CancellationToken.None);

            await session.WaitAllCompletedAsync(ct).ConfigureAwait(false);
            session.FinalizeAllFiles(info => FileReceived?.Invoke(info));

            var result = new TransferResult(
                manifest.Files.Count,
                manifest.TotalBytes,
                session.Elapsed,
                session.Elapsed.TotalSeconds > 0 ? manifest.TotalBytes / session.Elapsed.TotalSeconds : manifest.TotalBytes);

            await ProtocolFraming.WriteControlMessageAsync(
                ssl,
                ControlMessageType.TransferComplete,
                new TransferCompleteDto(manifest.Files.Count, manifest.TotalBytes),
                ct).ConfigureAwait(false);

            TransferCompleted?.Invoke(result);
        }
        finally
        {
            _sessions.TryRemove(tokenHex, out _);
        }
    }

    private static Task RejectAsync(SslStream ssl, string reason, CancellationToken ct)
    {
        OperonLog.Info($"[recv] rejecting client: {reason}");
        return ProtocolFraming.WriteControlMessageAsync(
            ssl, ControlMessageType.AuthResult, new AuthResultDto(false, null, reason), ct);
    }

    private async Task HandleDataStreamAsync(SslStream ssl, ActiveSession session, byte streamIndex, CancellationToken ct)
    {
        byte[] header = new byte[ProtocolFraming.DataHeaderSize];
        byte[] ioBuf = ArrayPool<byte>.Shared.Rent(IoBufferSize);
        var hasher = new XxHash64();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await ssl.ReadExactlyAsync(header, ct).ConfigureAwait(false);
                var (frameType, fileId, offset, length, expectedHash) = ProtocolFraming.ReadDataHeader(header);

                if (frameType == ProtocolFraming.DataFrameEnd)
                {
                    await ssl.ShutdownAsync().ConfigureAwait(false);
                    break;
                }
                if (frameType != ProtocolFraming.DataFrameChunk)
                    throw new InvalidDataException($"Unknown data frame type 0x{frameType:X2}.");

                var targetFile = session.GetFile(fileId);
                if (offset < 0 || length < 0 || offset + length > targetFile.Size)
                    throw new InvalidDataException($"Chunk out of bounds for file {fileId}: offset={offset}, len={length}.");

                hasher.Reset();
                long writePos = offset;
                int remaining = length;

                while (remaining > 0)
                {
                    int toRead = Math.Min(ioBuf.Length, remaining);
                    int read = await ssl.ReadAsync(ioBuf.AsMemory(0, toRead), ct).ConfigureAwait(false);
                    if (read == 0)
                        throw new EndOfStreamException($"Stream #{streamIndex} closed mid-chunk.");

                    hasher.Append(ioBuf.AsSpan(0, read));
                    await RandomAccess.WriteAsync(targetFile.Handle!, ioBuf.AsMemory(0, read), writePos, ct).ConfigureAwait(false);

                    writePos += read;
                    remaining -= read;
                    session.AddBytesReceived(read);
                }

                ulong actualHash = length > 0 ? hasher.GetCurrentHashAsUInt64() : 0;
                if (actualHash != expectedHash)
                    throw new InvalidDataException($"XxHash64 mismatch on fileId={fileId} offset={offset}.");

                targetFile.AddBytesWritten(length);
                session.MarkChunkDone(targetFile.RelativePath);
            }
        }
        catch (Exception ex)
        {
            if (!session.IsCompleted)
                session.Fail(ex);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(ioBuf);
        }
    }

    private async Task ReportSessionProgressLoopAsync(ActiveSession session, CancellationToken ct)
    {
        long prevBytes = 0;
        double prevSec = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(220, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            long nowBytes = session.BytesReceived;
            double nowSec = session.Elapsed.TotalSeconds;
            double dt = Math.Max(0.05, nowSec - prevSec);
            double speed = (nowBytes - prevBytes) / dt;
            prevBytes = nowBytes;
            prevSec = nowSec;

            long total = session.Manifest.TotalBytes;
            int pct = total > 0 ? (int)Math.Clamp(nowBytes * 100.0 / total, 0, 99) : 100;
            double eta = speed > 1024 ? Math.Max(0, (total - nowBytes) / speed) : 0;

            TransferProgressChanged?.Invoke(new TransferProgressSnapshot(
                total,
                nowBytes,
                pct,
                speed,
                eta,
                session.CurrentFileName,
                session.CompletedFiles,
                session.Manifest.Files.Count,
                Array.Empty<LaneProgress>()));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
            await _cts.CancelAsync().ConfigureAwait(false);
        _listener?.Stop();
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
        }
        _cts?.Dispose();
    }

    private sealed class ActiveSession : IDisposable
    {
        public string TokenHex { get; }
        public TransferManifestDto Manifest { get; }
        private readonly string _destinationRoot;
        private readonly FileState[] _files;
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private readonly CancellationTokenSource _allCompletedCts = new();
        private readonly TaskCompletionSource _completionTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private long _bytesReceived;
        private int _remainingFiles;
        private string _currentFileName = "";

        public long BytesReceived => Volatile.Read(ref _bytesReceived);
        public int CompletedFiles => _files.Length - Volatile.Read(ref _remainingFiles);
        public bool IsCompleted => Volatile.Read(ref _remainingFiles) == 0;
        public string CurrentFileName => Volatile.Read(ref _currentFileName);
        public TimeSpan Elapsed => _sw.Elapsed;
        public CancellationToken AllCompletedToken => _allCompletedCts.Token;

        public ActiveSession(string tokenHex, TransferManifestDto manifest, string destinationRoot)
        {
            TokenHex = tokenHex;
            Manifest = manifest;
            _destinationRoot = destinationRoot;
            _files = new FileState[manifest.Files.Count];
            _remainingFiles = manifest.Files.Count;
        }

        public void PrepareFiles()
        {
            for (int i = 0; i < Manifest.Files.Count; i++)
            {
                var entry = Manifest.Files[i];
                string sanitized = PathSanitizer.SanitizeRelativePath(entry.RelativePath);
                string finalPath = PathSanitizer.GetUniqueDestinationPath(_destinationRoot, sanitized);
                string tempPath = finalPath + ".operon.part";

                var handle = File.OpenHandle(tempPath, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.Asynchronous | FileOptions.RandomAccess);
                if (entry.Size > 0)
                    RandomAccess.SetLength(handle, entry.Size);

                _files[i] = new FileState(sanitized, tempPath, finalPath, entry.Size, handle, () =>
                {
                    if (Interlocked.Decrement(ref _remainingFiles) == 0)
                    {
                        _sw.Stop();
                        _allCompletedCts.Cancel();
                        _completionTcs.TrySetResult();
                    }
                });
            }

            if (_files.Length == 0)
            {
                _allCompletedCts.Cancel();
                _completionTcs.TrySetResult();
            }
        }

        public FileState GetFile(int fileId) => _files[fileId];

        public void AddBytesReceived(long delta) => Interlocked.Add(ref _bytesReceived, delta);

        public void MarkChunkDone(string fileName) => Volatile.Write(ref _currentFileName, Path.GetFileName(fileName));

        public Task WaitAllCompletedAsync(CancellationToken ct) => _completionTcs.Task.WaitAsync(ct);

        public void Fail(Exception ex)
        {
            _allCompletedCts.Cancel();
            _completionTcs.TrySetException(ex);
        }

        public void FinalizeAllFiles(Action<ReceivedFileInfo> onFileReceived)
        {
            foreach (var f in _files)
            {
                f.CloseHandle();
                File.Move(f.TempPath, f.FinalPath, overwrite: true);
                onFileReceived(new ReceivedFileInfo(f.RelativePath, f.FinalPath, f.Size));
            }
        }

        public void Dispose()
        {
            _allCompletedCts.Dispose();
            foreach (var f in _files)
            {
                f?.Dispose();
                if (f is not null && File.Exists(f.TempPath))
                {
                    try { File.Delete(f.TempPath); } catch { }
                }
            }
        }
    }

    private sealed class FileState(
        string relativePath,
        string tempPath,
        string finalPath,
        long size,
        SafeFileHandle handle,
        Action onCompleted) : IDisposable
    {
        private long _bytesWritten;
        private int _completed;

        public string RelativePath { get; } = relativePath;
        public string TempPath { get; } = tempPath;
        public string FinalPath { get; } = finalPath;
        public long Size { get; } = size;
        public SafeFileHandle? Handle { get; private set; } = handle;

        public void AddBytesWritten(int delta)
        {
            long written = Interlocked.Add(ref _bytesWritten, delta);
            if (written >= Size && Interlocked.Exchange(ref _completed, 1) == 0)
                onCompleted();
        }

        public void CloseHandle()
        {
            Handle?.Dispose();
            Handle = null;
        }

        public void Dispose() => CloseHandle();
    }
}
