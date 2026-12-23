using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Hashing;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using Operon.Core.Diagnostics;
using Operon.Core.Protocol;
using Operon.Core.Security;

namespace Operon.Core.Transfer;

public sealed class HighSpeedSender
{
    public const int DefaultChunkSize = 16 * 1024 * 1024; // 16 MB
    public const int DefaultStreamCount = 4;
    private const int WriteSliceSize = 1024 * 1024; // 1 MB write slices for smooth telemetry & full TCP window
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    private static async Task ConnectWithTimeoutAsync(
        Socket socket, IPAddress ip, ushort port, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await socket.ConnectAsync(ip, port, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Не удалось подключиться к {ip}:{port} за {timeout.TotalSeconds:F0} с. " +
                "Проверьте, что плитка Operon включена и что роутер не изолирует Wi-Fi клиентов (AP/Client isolation).");
        }
    }

    private readonly DeviceIdentity _identity;
    private readonly ITrustStore _trustStore;
    private readonly string _localDeviceName;

    public HighSpeedSender(DeviceIdentity identity, ITrustStore trustStore, string localDeviceName)
    {
        _identity = identity;
        _trustStore = trustStore;
        _localDeviceName = localDeviceName;
    }

    /// <summary>
    /// Pairs with a receiver explicitly via PIN without transferring any files yet.
    /// Returns the receiver's device name once paired.
    /// </summary>
    public async Task<string> PairAsync(
        IPAddress targetIp,
        ushort targetPort,
        Func<string, CancellationToken, Task<string?>> requestPinAsync,
        CancellationToken cancellationToken = default,
        IProgress<string>? status = null)
    {
        void Stage(string message)
        {
            OperonLog.Info($"[pair] {message}");
            status?.Report(message);
        }

        await using var session = await OpenAndAuthenticateControlSessionAsync(
            targetIp, targetPort, requestPinAsync, Stage, cancellationToken).ConfigureAwait(false);

        await ProtocolFraming.WriteControlMessageAsync(
            session.Ssl,
            ControlMessageType.PairComplete,
            new PairCompleteDto(true),
            cancellationToken).ConfigureAwait(false);

        return session.ServerDeviceName;
    }

    public Task<TransferResult> SendAsync(
        IPAddress targetIp,
        ushort targetPort,
        IReadOnlyList<TransferInputFile> files,
        Func<string, CancellationToken, Task<string?>> requestPinAsync,
        IProgress<TransferProgressSnapshot>? progress = null,
        int streamCount = DefaultStreamCount,
        int chunkSize = DefaultChunkSize,
        CancellationToken cancellationToken = default,
        IProgress<string>? status = null,
        bool usePlainDataStreams = false)
    {
        IOutgoingFileSource[] sources = files.Select(f => (IOutgoingFileSource)new LocalPathFileSource(f)).ToArray();
        return SendAsync(
            targetIp,
            targetPort,
            sources,
            requestPinAsync,
            progress,
            streamCount,
            chunkSize,
            cancellationToken,
            status,
            usePlainDataStreams);
    }

    public async Task<TransferResult> SendAsync(
        IPAddress targetIp,
        ushort targetPort,
        IReadOnlyList<IOutgoingFileSource> files,
        Func<string, CancellationToken, Task<string?>> requestPinAsync,
        IProgress<TransferProgressSnapshot>? progress = null,
        int streamCount = DefaultStreamCount,
        int chunkSize = DefaultChunkSize,
        CancellationToken cancellationToken = default,
        IProgress<string>? status = null,
        bool usePlainDataStreams = false)
    {
        if (files.Count == 0)
            throw new ArgumentException("At least one file is required.", nameof(files));

        streamCount = Math.Clamp(streamCount, 1, 8);
        chunkSize = Math.Clamp(chunkSize, 256 * 1024, 32 * 1024 * 1024);

        long totalBytes = files.Sum(f => f.Size);
        int neededBySize = totalBytes <= chunkSize ? 1 : (int)Math.Ceiling((double)totalBytes / chunkSize);
        int effectiveStreams = Math.Clamp(Math.Max(neededBySize, files.Count > 4 ? 2 : 1), 1, streamCount);

        var stopwatch = Stopwatch.StartNew();

        void Stage(string message)
        {
            OperonLog.Info($"[send] {message}");
            status?.Report(message);
        }

        await using var authSession = await OpenAndAuthenticateControlSessionAsync(
            targetIp, targetPort, requestPinAsync, Stage, cancellationToken).ConfigureAwait(false);

        var controlSsl = authSession.Ssl;
        string peerCertFingerprint = authSession.ServerFingerprint;
        byte[] sessionToken = authSession.SessionToken;

        // 3. Send Transfer Manifest
        var manifestEntries = files.Select((f, idx) => new ManifestFileEntry(idx, f.RelativePath, f.Size)).ToList();
        var manifest = new TransferManifestDto(
            Guid.NewGuid().ToString("N"),
            totalBytes,
            chunkSize,
            effectiveStreams,
            manifestEntries,
            usePlainDataStreams);

        await ProtocolFraming.WriteControlMessageAsync(controlSsl, ControlMessageType.TransferManifest, manifest, cancellationToken).ConfigureAwait(false);

        var (ackType, ackPayload) = await ProtocolFraming.ReadControlMessageAsync(controlSsl, cancellationToken).ConfigureAwait(false);
        if (ackType != ControlMessageType.ManifestAck)
            throw new InvalidDataException($"Expected ManifestAck, got {ackType}.");
        var ack = ProtocolFraming.DeserializeControl<ManifestAckDto>(ackPayload);
        if (!ack.Accepted)
            throw new IOException(ack.ErrorMessage ?? "Receiver rejected manifest.");

        // 4. Build chunk work channel + open shared file handles for concurrent RandomAccess reads
        var workChannel = Channel.CreateUnbounded<ChunkWorkItem>(new UnboundedChannelOptions { SingleWriter = true });
        var handles = new SafeFileHandle[files.Count];
        var remainingChunksPerFile = new int[files.Count];

        try
        {
            long chunkSeq = 1;
            for (int fileId = 0; fileId < files.Count; fileId++)
            {
                var f = files[fileId];
                handles[fileId] = f.OpenReadHandle();

                if (f.Size == 0)
                {
                    remainingChunksPerFile[fileId] = 1;
                    workChannel.Writer.TryWrite(new ChunkWorkItem(fileId, Path.GetFileName(f.RelativePath), 0, 0, chunkSeq++));
                    continue;
                }

                int fileChunkCount = (int)((f.Size + chunkSize - 1) / chunkSize);
                remainingChunksPerFile[fileId] = fileChunkCount;

                for (long offset = 0; offset < f.Size; offset += chunkSize)
                {
                    int len = (int)Math.Min(chunkSize, f.Size - offset);
                    workChannel.Writer.TryWrite(new ChunkWorkItem(fileId, Path.GetFileName(f.RelativePath), offset, len, chunkSeq++));
                }
            }
            workChannel.Writer.Complete();

            // 5. Telemetry state across lanes
            long totalSentBytes = 0;
            int completedFiles = 0;
            var laneStates = new LaneState[effectiveStreams];
            for (int i = 0; i < effectiveStreams; i++)
                laneStates[i] = new LaneState(i + 1);

            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var controlCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var telemetryCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token);
            Task? telemetryTask = progress is null ? null : RunTelemetryLoopAsync(
                progress, totalBytes, files.Count, () => Volatile.Read(ref totalSentBytes),
                () => Volatile.Read(ref completedFiles), laneStates, stopwatch, telemetryCts.Token);

            // Listen concurrently on the control channel so a receiver TransferCancel aborts workers immediately.
            // Keep controlCts independent of sessionCts so a worker socket error can still read the real cancel reason.
            string? receiverCancelReason = null;
            bool receiverCompleted = false;
            Exception? controlError = null;
            var controlWatcherTask = Task.Run(async () =>
            {
                try
                {
                    var (doneType, donePayload) = await ProtocolFraming.ReadControlMessageAsync(controlSsl, controlCts.Token).ConfigureAwait(false);
                    if (doneType == ControlMessageType.TransferCancel)
                    {
                        var cancel = ProtocolFraming.DeserializeControl<TransferCancelDto>(donePayload);
                        Volatile.Write(ref receiverCancelReason, cancel.Reason);
                        sessionCts.Cancel();
                    }
                    else if (doneType == ControlMessageType.TransferComplete)
                    {
                        receiverCompleted = true;
                    }
                    else
                    {
                        controlError = new InvalidDataException($"Expected TransferComplete, got {doneType}.");
                        sessionCts.Cancel();
                    }
                }
                catch (OperationCanceledException)
                {
                    // Expected when user cancels or cleanup runs.
                }
                catch (Exception ex)
                {
                    controlError = ex;
                    sessionCts.Cancel();
                }
            }, CancellationToken.None);

            // 6. Launch parallel TCP/TLS Data streams
            var workers = new Task[effectiveStreams];
            for (int s = 0; s < effectiveStreams; s++)
            {
                byte streamIndex = (byte)(s + 1);
                var laneState = laneStates[s];
                workers[s] = RunDataWorkerGuardedAsync(
                    targetIp, targetPort, sessionToken, streamIndex, peerCertFingerprint, chunkSize, usePlainDataStreams,
                    workChannel.Reader, handles, remainingChunksPerFile,
                    laneState,
                    bytesDelta => Interlocked.Add(ref totalSentBytes, bytesDelta),
                    () => Interlocked.Increment(ref completedFiles),
                    sessionCts);
            }

            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch
            {
                // Give the control channel a brief moment to deliver the receiver's TransferCancel reason.
                if (!cancellationToken.IsCancellationRequested && Volatile.Read(ref receiverCancelReason) is null && !controlWatcherTask.IsCompleted)
                {
                    try { await controlWatcherTask.WaitAsync(TimeSpan.FromMilliseconds(750), cancellationToken).ConfigureAwait(false); }
                    catch { }
                }
                controlCts.Cancel();

                // If receiver sent an explicit cancel reason, surface that exact message instead of a generic socket abort.
                if (Volatile.Read(ref receiverCancelReason) is { } reasonFromReceiver)
                    throw new IOException(reasonFromReceiver);
                if (controlError is not null && !cancellationToken.IsCancellationRequested)
                    throw controlError;
                throw;
            }
            finally
            {
                telemetryCts.Cancel();
                if (telemetryTask is not null)
                {
                    try { await telemetryTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
                }
            }

            if (Volatile.Read(ref receiverCancelReason) is { } cancelMsg)
                throw new IOException(cancelMsg);
            if (controlError is not null)
                throw controlError;

            // 7. Wait for TransferComplete confirmation from receiver (bounded so a dead receiver never hangs the sender).
            if (!receiverCompleted)
            {
                try
                {
                    await controlWatcherTask.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    controlCts.Cancel();
                    sessionCts.Cancel();
                    throw new TimeoutException("Получатель не подтвердил завершение передачи (возможно, соединение оборвалось).");
                }
            }
            controlCts.Cancel();

            if (Volatile.Read(ref receiverCancelReason) is { } lateCancelMsg)
                throw new IOException(lateCancelMsg);
            if (controlError is not null)
                throw controlError;
            if (!receiverCompleted)
                throw new IOException("Передача прервана получателем.");

            stopwatch.Stop();
            double finalSec = stopwatch.Elapsed.TotalSeconds;
            progress?.Report(new TransferProgressSnapshot(
                totalBytes,
                totalBytes,
                100,
                finalSec > 0 ? totalBytes / finalSec : totalBytes,
                0,
                Path.GetFileName(files[^1].RelativePath),
                files.Count,
                files.Count,
                laneStates.Select(l => l.Snapshot(finalSec, 0)).ToList()));

            double avgBps = stopwatch.Elapsed.TotalSeconds > 0 ? totalBytes / stopwatch.Elapsed.TotalSeconds : totalBytes;
            return new TransferResult(files.Count, totalBytes, stopwatch.Elapsed, avgBps);
        }
        finally
        {
            foreach (var h in handles)
                h?.Dispose();
        }
    }

    private async Task RunDataWorkerGuardedAsync(
        IPAddress targetIp,
        ushort targetPort,
        byte[] sessionToken,
        byte streamIndex,
        string expectedServerFingerprint,
        int maxChunkSize,
        bool usePlainDataStreams,
        ChannelReader<ChunkWorkItem> reader,
        SafeFileHandle[] handles,
        int[] remainingChunksPerFile,
        LaneState laneState,
        Action<long> addSentBytes,
        Action onFileFinished,
        CancellationTokenSource sessionCts)
    {
        try
        {
            await RunDataWorkerAsync(
                targetIp, targetPort, sessionToken, streamIndex, expectedServerFingerprint, maxChunkSize,
                usePlainDataStreams, reader, handles, remainingChunksPerFile, laneState, addSentBytes,
                onFileFinished, sessionCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Abort sibling streams immediately instead of waiting on them to hang or finish.
            sessionCts.Cancel();
            throw;
        }
    }

    private async Task RunDataWorkerAsync(
        IPAddress targetIp,
        ushort targetPort,
        byte[] sessionToken,
        byte streamIndex,
        string expectedServerFingerprint,
        int maxChunkSize,
        bool usePlainDataStreams,
        ChannelReader<ChunkWorkItem> reader,
        SafeFileHandle[] handles,
        int[] remainingChunksPerFile,
        LaneState laneState,
        Action<long> addSentBytes,
        Action onFileFinished,
        CancellationToken ct)
    {
        var socket = CreateTunedSocket();
        using var cancelReg = ct.Register(() => { try { socket.Dispose(); } catch { } });
        await ConnectWithTimeoutAsync(socket, targetIp, targetPort, ConnectTimeout, ct).ConfigureAwait(false);
        await using var netStream = new NetworkStream(socket, ownsSocket: true);

        Stream dataStream;
        SslStream? ssl = null;
        if (usePlainDataStreams)
        {
            dataStream = netStream;
        }
        else
        {
            ssl = new SslStream(netStream, leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "operon-peer",
                EnabledSslProtocols = SslProtocols.None,
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    cert is not null && string.Equals(DeviceIdentity.ComputeCertFingerprint(cert), expectedServerFingerprint, StringComparison.OrdinalIgnoreCase)
            }, ct).ConfigureAwait(false);
            dataStream = ssl;
        }

        byte[] headerBuf = new byte[ProtocolFraming.DataHeaderSize];
        byte[] bufA = ArrayPool<byte>.Shared.Rent(maxChunkSize);
        byte[] bufB = ArrayPool<byte>.Shared.Rent(maxChunkSize);

        try
        {
            await ProtocolFraming.WriteStreamHelloAsync(dataStream, StreamRole.Data, sessionToken, streamIndex, ct).ConfigureAwait(false);

            async Task<(ChunkWorkItem Item, ulong Hash)?> LoadNextChunkAsync(byte[] targetBuf)
            {
                if (!await reader.WaitToReadAsync(ct).ConfigureAwait(false))
                    return null;
                if (!reader.TryRead(out var item))
                    return null;

                ulong hash = 0;
                if (item.Length > 0)
                {
                    int filled = 0;
                    while (filled < item.Length)
                    {
                        int read = await RandomAccess.ReadAsync(
                            handles[item.FileId],
                            targetBuf.AsMemory(filled, item.Length - filled),
                            item.Offset + filled,
                            ct).ConfigureAwait(false);
                        if (read == 0)
                            throw new EndOfStreamException($"Unexpected EOF reading {item.FileName} at {item.Offset + filled}.");
                        filled += read;
                    }
                    hash = XxHash64.HashToUInt64(targetBuf.AsSpan(0, item.Length));
                }
                return (item, hash);
            }

            // Double-buffered send: prefetch next chunk into nextBuf while currentBuf streams to the network.
            byte[] currentBuf = bufA;
            byte[] nextBuf = bufB;
            var currentLoaded = await LoadNextChunkAsync(currentBuf).ConfigureAwait(false);

            while (currentLoaded is { } active)
            {
                var prefetchTask = Task.Run(() => LoadNextChunkAsync(nextBuf), ct);

                var item = active.Item;
                laneState.BeginChunk(item.ChunkId, item.FileName, item.Length);

                ProtocolFraming.WriteDataChunkHeader(headerBuf, item.FileId, item.Offset, item.Length, active.Hash);
                await dataStream.WriteAsync(headerBuf, ct).ConfigureAwait(false);

                int sent = 0;
                while (sent < item.Length)
                {
                    int slice = Math.Min(WriteSliceSize, item.Length - sent);
                    await dataStream.WriteAsync(currentBuf.AsMemory(sent, slice), ct).ConfigureAwait(false);
                    sent += slice;
                    addSentBytes(slice);
                    laneState.AddBytes(slice);
                }

                laneState.CompleteChunk();
                if (Interlocked.Decrement(ref remainingChunksPerFile[item.FileId]) == 0)
                    onFileFinished();

                currentLoaded = await prefetchTask.ConfigureAwait(false);
                (currentBuf, nextBuf) = (nextBuf, currentBuf);
            }

            ProtocolFraming.WriteDataEndHeader(headerBuf);
            await dataStream.WriteAsync(headerBuf, ct).ConfigureAwait(false);
            await dataStream.FlushAsync(ct).ConfigureAwait(false);

            // Wait for graceful server EOF (drains TLS 1.3 tickets on SslStream or FIN on Raw TCP) to avoid Winsock RST.
            // Bounded with a short timeout so a half-open or crashed receiver cannot hang the sender.
            using (var eofCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                eofCts.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    while (await dataStream.ReadAsync(bufA.AsMemory(0, 16), eofCts.Token).ConfigureAwait(false) > 0) { }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Timed out draining EOF; proceed to close cleanly.
                }
            }

            if (ssl is not null)
                await ssl.ShutdownAsync().ConfigureAwait(false);
            laneState.SetIdle();
        }
        finally
        {
            if (ssl is not null)
                await ssl.DisposeAsync().ConfigureAwait(false);
            ArrayPool<byte>.Shared.Return(bufA);
            ArrayPool<byte>.Shared.Return(bufB);
        }
    }

    private static async Task RunTelemetryLoopAsync(
        IProgress<TransferProgressSnapshot> progress,
        long totalBytes,
        int totalFiles,
        Func<long> getSentBytes,
        Func<int> getCompletedFiles,
        LaneState[] lanes,
        Stopwatch sw,
        CancellationToken ct)
    {
        var window = new Queue<(double TimeSec, long Bytes)>();
        window.Enqueue((0, 0));
        double smoothedSpeed = 0;
        double prevSec = 0;

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
            long nowBytes = getSentBytes();
            double nowSec = sw.Elapsed.TotalSeconds;
            double dt = Math.Max(0.05, nowSec - prevSec);
            prevSec = nowSec;

            window.Enqueue((nowSec, nowBytes));
            while (window.Count > 2 && nowSec - window.Peek().TimeSec > 2.5)
                window.Dequeue();

            var oldest = window.Peek();
            double windowDt = Math.Max(0.1, nowSec - oldest.TimeSec);
            double windowSpeed = Math.Max(0, (nowBytes - oldest.Bytes) / windowDt);

            if (smoothedSpeed <= 0)
                smoothedSpeed = windowSpeed;
            else
                smoothedSpeed = smoothedSpeed * 0.72 + windowSpeed * 0.28;

            double avgSpeed = nowSec > 0.2 ? nowBytes / nowSec : smoothedSpeed;
            double etaSpeed = nowSec >= 1.5 ? (smoothedSpeed * 0.7 + avgSpeed * 0.3) : smoothedSpeed;

            int pct = totalBytes > 0 ? (int)Math.Clamp(nowBytes * 100.0 / totalBytes, 0, 99) : 100;
            double eta = etaSpeed > 1024 ? Math.Max(0, (totalBytes - nowBytes) / etaSpeed) : -1;

            var laneSnapshots = lanes.Select(l => l.Snapshot(nowSec, dt)).ToList();
            string activeFile = laneSnapshots.FirstOrDefault(l => l.IsActive)?.CurrentFileName ?? string.Empty;

            progress.Report(new TransferProgressSnapshot(
                totalBytes,
                nowBytes,
                pct,
                smoothedSpeed,
                eta,
                activeFile,
                getCompletedFiles(),
                totalFiles,
                laneSnapshots));
        }
    }

    private async Task<AuthenticatedControlSession> OpenAndAuthenticateControlSessionAsync(
        IPAddress targetIp,
        ushort targetPort,
        Func<string, CancellationToken, Task<string?>> requestPinAsync,
        Action<string> stage,
        CancellationToken cancellationToken)
    {
        stage($"Подключение к {targetIp}:{targetPort}…");
        var controlTcp = CreateTunedSocket();
        await ConnectWithTimeoutAsync(controlTcp, targetIp, targetPort, ConnectTimeout, cancellationToken).ConfigureAwait(false);

        var controlNetStream = new NetworkStream(controlTcp, ownsSocket: true);
        var controlSsl = new SslStream(controlNetStream, leaveInnerStreamOpen: false);

        try
        {
            stage("TLS-рукопожатие…");
            string? peerCertFingerprint = null;
            using (var tlsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                tlsCts.CancelAfter(HandshakeTimeout);
                try
                {
                    await controlSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = "operon-peer",
                        EnabledSslProtocols = SslProtocols.None,
                        RemoteCertificateValidationCallback = (_, cert, _, _) =>
                        {
                            if (cert is null) return false;
                            peerCertFingerprint = DeviceIdentity.ComputeCertFingerprint(cert);
                            return true;
                        }
                    }, tlsCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("Телефон не ответил на TLS-рукопожатие (проверьте, что плитка Operon включена).");
                }
            }

            if (string.IsNullOrEmpty(peerCertFingerprint))
                throw new AuthenticationException("Peer did not present a TLS certificate.");

            await ProtocolFraming.WriteStreamHelloAsync(controlSsl, StreamRole.Control, new byte[16], 0, cancellationToken).ConfigureAwait(false);

            stage("Аутентификация…");
            await ProtocolFraming.WriteControlMessageAsync(
                controlSsl,
                ControlMessageType.AuthRequest,
                new AuthRequestDto(_localDeviceName, _identity.Fingerprint, Convert.ToBase64String(_identity.CertificateDer)),
                cancellationToken).ConfigureAwait(false);

            var (challengeType, challengePayload) = await ProtocolFraming.ReadControlMessageAsync(controlSsl, cancellationToken).ConfigureAwait(false);
            if (challengeType != ControlMessageType.AuthChallenge)
                throw new InvalidDataException($"Expected AuthChallenge, got {challengeType}.");

            var challenge = ProtocolFraming.DeserializeControl<AuthChallengeDto>(challengePayload);
            if (!string.Equals(challenge.ServerFingerprint, peerCertFingerprint, StringComparison.OrdinalIgnoreCase))
                throw new AuthenticationException("Server fingerprint mismatch.");

            byte[] signature = _identity.Sign(ClientAuth.BuildSignedPayload(
                challenge.ServerNonceHex, challenge.ServerFingerprint, _identity.Fingerprint));
            await ProtocolFraming.WriteControlMessageAsync(
                controlSsl,
                ControlMessageType.ClientProof,
                new ClientProofDto(Convert.ToBase64String(signature)),
                cancellationToken).ConfigureAwait(false);

            if (challenge.PairingRequired)
            {
                stage($"Ожидание PIN с телефона «{challenge.ServerDeviceName}»…");
                string? pin = await requestPinAsync(challenge.ServerDeviceName, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(pin))
                    throw new OperationCanceledException("Pairing cancelled by user.");

                stage("Проверка PIN…");
                string proof = PairingProof.ComputeProof(pin, _identity.Fingerprint, peerCertFingerprint, challenge.ServerNonceHex);
                await ProtocolFraming.WriteControlMessageAsync(
                    controlSsl,
                    ControlMessageType.PinVerifyRequest,
                    new PinVerifyRequestDto(proof),
                    cancellationToken).ConfigureAwait(false);
            }

            var (authResType, authResPayload) = await ProtocolFraming.ReadControlMessageAsync(controlSsl, cancellationToken).ConfigureAwait(false);
            if (authResType != ControlMessageType.AuthResult)
                throw new InvalidDataException($"Expected AuthResult, got {authResType}.");

            var authRes = ProtocolFraming.DeserializeControl<AuthResultDto>(authResPayload);
            if (!authRes.Success || string.IsNullOrEmpty(authRes.SessionTokenHex))
                throw new AuthenticationException(authRes.ErrorMessage ?? "Authentication rejected by receiver.");

            _trustStore.Trust(peerCertFingerprint, challenge.ServerDeviceName);
            byte[] sessionToken = Convert.FromHexString(authRes.SessionTokenHex);
            return new AuthenticatedControlSession(controlSsl, challenge.ServerDeviceName, peerCertFingerprint, sessionToken);
        }
        catch
        {
            await controlSsl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class AuthenticatedControlSession(
        SslStream ssl,
        string serverDeviceName,
        string serverFingerprint,
        byte[] sessionToken) : IAsyncDisposable
    {
        public SslStream Ssl => ssl;
        public string ServerDeviceName => serverDeviceName;
        public string ServerFingerprint => serverFingerprint;
        public byte[] SessionToken => sessionToken;

        public ValueTask DisposeAsync() => ssl.DisposeAsync();
    }

    private static Socket CreateTunedSocket()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
            SendBufferSize = 4 * 1024 * 1024,
            ReceiveBufferSize = 1024 * 1024
        };
        return socket;
    }

    private sealed record ChunkWorkItem(int FileId, string FileName, long Offset, int Length, long ChunkId);

    private sealed class LaneState(int laneIndex)
    {
        private long _chunkId;
        private string _fileName = "";
        private long _chunkLength;
        private long _chunkSent;
        private long _cumulativeBytes;
        private double _smoothedBps;
        private readonly Queue<(double TimeSec, long Bytes)> _window = new();
        private bool _active;

        public void BeginChunk(long chunkId, string fileName, long length)
        {
            Volatile.Write(ref _chunkId, chunkId);
            Volatile.Write(ref _fileName, fileName);
            Volatile.Write(ref _chunkLength, length);
            Volatile.Write(ref _chunkSent, 0);
            Volatile.Write(ref _active, true);
        }

        public void AddBytes(int count)
        {
            Interlocked.Add(ref _chunkSent, count);
            Interlocked.Add(ref _cumulativeBytes, count);
        }

        public void CompleteChunk() => Volatile.Write(ref _chunkSent, Volatile.Read(ref _chunkLength));
        public void SetIdle() => Volatile.Write(ref _active, false);

        public LaneProgress Snapshot(double nowSec, double dt)
        {
            long cum = Volatile.Read(ref _cumulativeBytes);
            double bps = 0;
            if (dt > 0)
            {
                if (_window.Count == 0)
                    _window.Enqueue((Math.Max(0, nowSec - dt), 0));
                _window.Enqueue((nowSec, cum));
                while (_window.Count > 2 && nowSec - _window.Peek().TimeSec > 2.0)
                    _window.Dequeue();

                var oldest = _window.Peek();
                double wDt = Math.Max(0.1, nowSec - oldest.TimeSec);
                double wBps = Math.Max(0, (cum - oldest.Bytes) / wDt);
                _smoothedBps = _smoothedBps <= 0 ? wBps : (_smoothedBps * 0.70 + wBps * 0.30);
                bps = _smoothedBps;
            }

            long len = Volatile.Read(ref _chunkLength);
            long sent = Volatile.Read(ref _chunkSent);

            int pct = len > 0 ? (int)Math.Clamp(sent * 100.0 / len, 0, 100) : 100;
            return new LaneProgress(
                laneIndex,
                Volatile.Read(ref _chunkId),
                Volatile.Read(ref _fileName),
                pct,
                bps,
                Volatile.Read(ref _active));
        }
    }
}
