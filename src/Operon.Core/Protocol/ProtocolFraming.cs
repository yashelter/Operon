using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace Operon.Core.Protocol;

public enum StreamRole : byte
{
    Control = 0,
    Data = 1
}

public enum ControlMessageType : byte
{
    AuthRequest = 1,
    AuthChallenge = 2,
    PinVerifyRequest = 3,
    AuthResult = 4,
    TransferManifest = 5,
    ManifestAck = 6,
    TransferComplete = 7,
    TransferCancel = 8,
    ClientProof = 9,
    PairComplete = 10
}

public sealed record PairCompleteDto(bool Paired);

public sealed record AuthRequestDto(string DeviceName, string CertFingerprint, string CertDerBase64);

public sealed record ClientProofDto(string SignatureBase64);

public sealed record AuthChallengeDto(bool PairingRequired, string ServerDeviceName, string ServerFingerprint, string ServerNonceHex);

public sealed record PinVerifyRequestDto(string PinProofHex);

public sealed record AuthResultDto(bool Success, string? SessionTokenHex, string? ErrorMessage);

public sealed record ManifestFileEntry(int FileId, string RelativePath, long Size);

public sealed record TransferManifestDto(
    string SessionId,
    long TotalBytes,
    int ChunkSize,
    int StreamCount,
    IReadOnlyList<ManifestFileEntry> Files,
    bool UsePlainDataStreams = false);

public sealed record ManifestAckDto(bool Accepted, string? ErrorMessage);

public sealed record TransferCompleteDto(int VerifiedFiles, long TotalBytes);

public sealed record TransferCancelDto(string Reason);

public static class ProtocolFraming
{
    public static ReadOnlySpan<byte> Magic => "OPRN"u8;
    public const byte ProtocolVersion = 1;
    public const int HelloSize = 23; // 4 Magic + 1 Ver + 1 Role + 16 Token + 1 StreamIndex
    public const int DataHeaderSize = 25; // 1 Type + 4 FileId + 8 Offset + 4 Length + 8 XxHash64

    public const byte DataFrameChunk = 0x01;
    public const byte DataFrameEnd = 0xFF;

    public static async Task WriteStreamHelloAsync(
        Stream stream,
        StreamRole role,
        ReadOnlyMemory<byte> sessionToken16,
        byte streamIndex,
        CancellationToken ct)
    {
        if (sessionToken16.Length != 16)
            throw new ArgumentException("Session token must be 16 bytes.", nameof(sessionToken16));

        byte[] buf = ArrayPool<byte>.Shared.Rent(HelloSize);
        try
        {
            Magic.CopyTo(buf);
            buf[4] = ProtocolVersion;
            buf[5] = (byte)role;
            sessionToken16.Span.CopyTo(buf.AsSpan(6, 16));
            buf[22] = streamIndex;
            await stream.WriteAsync(buf.AsMemory(0, HelloSize), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    public static async Task<(StreamRole Role, byte[] SessionToken, byte StreamIndex)> ReadStreamHelloAsync(
        Stream stream,
        CancellationToken ct)
    {
        byte[] buf = new byte[HelloSize];
        await stream.ReadExactlyAsync(buf, ct).ConfigureAwait(false);

        if (!buf.AsSpan(0, 4).SequenceEqual(Magic))
            throw new InvalidDataException("Invalid Operon stream magic.");
        if (buf[4] != ProtocolVersion)
            throw new InvalidDataException($"Unsupported Operon protocol version {buf[4]}.");

        var role = (StreamRole)buf[5];
        var token = buf.AsSpan(6, 16).ToArray();
        byte index = buf[22];
        return (role, token, index);
    }

    public static async Task WriteControlMessageAsync<T>(
        Stream stream,
        ControlMessageType type,
        T payload,
        CancellationToken ct)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[] header = new byte[5];
        header[0] = (byte)type;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1, 4), json.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(json, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<(ControlMessageType Type, byte[] Payload)> ReadControlMessageAsync(
        Stream stream,
        CancellationToken ct)
    {
        byte[] header = new byte[5];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var type = (ControlMessageType)header[0];
        int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1, 4));
        if (length is < 0 or > 16 * 1024 * 1024)
            throw new InvalidDataException($"Invalid control message length {length}.");

        byte[] payload = new byte[length];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return (type, payload);
    }

    public static T DeserializeControl<T>(byte[] payload) =>
        JsonSerializer.Deserialize<T>(payload)
        ?? throw new InvalidDataException($"Failed to deserialize control payload to {typeof(T).Name}.");

    public static void WriteDataChunkHeader(
        Span<byte> target25,
        int fileId,
        long offset,
        int length,
        ulong xxHash64)
    {
        target25[0] = DataFrameChunk;
        BinaryPrimitives.WriteInt32BigEndian(target25.Slice(1, 4), fileId);
        BinaryPrimitives.WriteInt64BigEndian(target25.Slice(5, 8), offset);
        BinaryPrimitives.WriteInt32BigEndian(target25.Slice(13, 4), length);
        BinaryPrimitives.WriteUInt64BigEndian(target25.Slice(17, 8), xxHash64);
    }

    public static void WriteDataEndHeader(Span<byte> target25)
    {
        target25.Clear();
        target25[0] = DataFrameEnd;
    }

    public static (byte FrameType, int FileId, long Offset, int Length, ulong XxHash64) ReadDataHeader(ReadOnlySpan<byte> source25)
    {
        byte frameType = source25[0];
        int fileId = BinaryPrimitives.ReadInt32BigEndian(source25.Slice(1, 4));
        long offset = BinaryPrimitives.ReadInt64BigEndian(source25.Slice(5, 8));
        int length = BinaryPrimitives.ReadInt32BigEndian(source25.Slice(13, 4));
        ulong hash = BinaryPrimitives.ReadUInt64BigEndian(source25.Slice(17, 8));
        return (frameType, fileId, offset, length, hash);
    }
}
