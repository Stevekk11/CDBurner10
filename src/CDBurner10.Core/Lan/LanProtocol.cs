using System.Buffers.Binary;
using System.Text.Json;

namespace CDBurner10.Core.Lan;

public enum LanMessageType : byte
{
    AuthChallenge = 1,
    AuthResponse = 2,
    AuthResult = 3,

    StatusRequest = 10,
    StatusResponse = 11,

    OperationStart = 20,
    OperationAck = 21,
    FileChunk = 22,
    FileComplete = 23,
    OperationProgress = 24,
    OperationCancel = 25,
    OperationFinished = 26,

    Ping = 30,
    Pong = 31
}

public sealed record LanDiscoveryPacket(
    int ProtocolVersion,
    string Kind, // "ANNOUNCE" or "DISCOVER"
    string PeerId,
    string DisplayName,
    string AppVersion,
    int TcpPort,
    string CertFingerprint,
    bool AcceptsRemoteOperations,
    long TimestampUnixSeconds,
    string Nonce,
    string? ClusterTagHex = null);

public sealed record LanAuthChallengePayload(
    int ProtocolVersion,
    string ServerPeerId,
    string ServerDisplayName,
    string ServerAppVersion,
    string ServerCertFingerprint,
    string ServerNonceBase64);

public sealed record LanAuthResponsePayload(
    int ProtocolVersion,
    string ClientPeerId,
    string ClientDisplayName,
    string ClientCertFingerprint,
    string ClientNonceBase64,
    string ClientProofBase64);

public sealed record LanAuthResultPayload(
    bool Accepted,
    string? RejectionReason,
    string? ServerProofBase64);

public sealed record LanOperationAckPayload(
    string OperationId,
    bool Accepted,
    string? RejectionReason,
    string? ResolvedDriveDisplayName);

public sealed record LanFileCompletePayload(
    string OperationId,
    long TotalBytesSent,
    string Sha256Hex,
    string? FileName = null);

public sealed record LanOperationCancelPayload(
    string OperationId,
    string Reason);

public sealed record LanOperationProgressPayload(
    string OperationId,
    LanPeerOpState State,
    int Percent,
    int BufferPercent,
    double TimeRemainingSeconds,
    string Message,
    string DriveDisplayName);

public sealed record LanOperationFinishedPayload(
    string OperationId,
    LanPeerOpState FinalState,
    string Message,
    string? ErrorMessage);

public readonly record struct LanFrame(LanMessageType Type, byte[] Payload);

public static class LanProtocol
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static async Task WriteJsonFrameAsync<T>(
        Stream stream,
        LanMessageType type,
        T payload,
        CancellationToken ct = default)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        if (bytes.Length > LanConstants.MaxControlFrameBytes)
            throw new LanSecurityException($"Control frame exceeds maximum allowed size ({bytes.Length} bytes).");

        await WriteRawFrameAsync(stream, type, bytes, ct).ConfigureAwait(false);
    }

    public static async Task WriteEmptyFrameAsync(
        Stream stream,
        LanMessageType type,
        CancellationToken ct = default)
    {
        await WriteRawFrameAsync(stream, type, ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false);
    }

    public static async Task WriteFileChunkFrameAsync(
        Stream stream,
        long offset,
        ReadOnlyMemory<byte> chunk,
        CancellationToken ct = default)
    {
        if (chunk.Length > LanConstants.FileChunkSizeBytes)
            throw new LanSecurityException($"File chunk exceeds max size ({chunk.Length} bytes).");

        int payloadLen = 8 + chunk.Length;
        byte[] header = new byte[5 + 8];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), payloadLen);
        header[4] = (byte)LanMessageType.FileChunk;
        BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(5, 8), offset);

        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (!chunk.IsEmpty)
            await stream.WriteAsync(chunk, ct).ConfigureAwait(false);
    }

    public static async Task WriteRawFrameAsync(
        Stream stream,
        LanMessageType type,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default)
    {
        byte[] header = new byte[5];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), payload.Length);
        header[4] = (byte)type;

        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (!payload.IsEmpty)
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<LanFrame?> ReadFrameAsync(
        Stream stream,
        int maxPayloadBytes = LanConstants.MaxControlFrameBytes,
        CancellationToken ct = default)
    {
        byte[] header = new byte[5];
        int read = await ReadExactOrEofAsync(stream, header, ct).ConfigureAwait(false);
        if (read == 0)
            return null;
        if (read < header.Length)
            throw new EndOfStreamException("Unexpected end of stream while reading LAN frame header.");

        int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
        var type = (LanMessageType)header[4];

        if (length < 0 || length > maxPayloadBytes)
            throw new LanSecurityException($"Rejected LAN frame of type {type} with invalid length {length} (max {maxPayloadBytes}).");

        if (length == 0)
            return new LanFrame(type, Array.Empty<byte>());

        byte[] payload = new byte[length];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return new LanFrame(type, payload);
    }

    public static T DeserializeJson<T>(ReadOnlySpan<byte> payload)
    {
        var result = JsonSerializer.Deserialize<T>(payload, JsonOptions);
        if (result is null)
            throw new LanSecurityException($"Failed to deserialize LAN message of type {typeof(T).Name}.");
        return result;
    }

    public static (long Offset, ReadOnlyMemory<byte> Data) ParseFileChunk(byte[] payload)
    {
        if (payload.Length < 8)
            throw new LanSecurityException("Malformed file chunk frame (missing offset header).");

        long offset = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(0, 8));
        if (offset < 0)
            throw new LanSecurityException("Negative file chunk offset rejected.");

        return (offset, payload.AsMemory(8));
    }

    private static async Task<int> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (n == 0)
                return total;
            total += n;
        }
        return total;
    }
}
