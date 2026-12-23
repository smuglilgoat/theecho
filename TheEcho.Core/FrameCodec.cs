using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheEcho.Core.Sync;

public static class FrameCodec
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static byte[] Encode(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        if (payload.Length is <= 0 or > ProtocolConstants.MaxFrameBytes)
            throw new ArgumentException($"Frame payload must be 1..{ProtocolConstants.MaxFrameBytes} bytes.", nameof(message));

        byte[] frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), payload.Length);
        payload.CopyTo(frame.AsSpan(4));
        return frame;
    }

    public static Message Decode(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 4)
            throw new InvalidDataException("Frame is missing its length prefix.");
        int length = BinaryPrimitives.ReadInt32LittleEndian(frame[..4]);
        if (length is <= 0 or > ProtocolConstants.MaxFrameBytes)
            throw new InvalidDataException($"Invalid frame length {length}.");
        if (frame.Length != 4 + length)
            throw new InvalidDataException($"Frame length mismatch: expected {4 + length} bytes, got {frame.Length}.");

        try
        {
            return JsonSerializer.Deserialize<Message>(frame[4..], JsonOptions)
                   ?? throw new InvalidDataException("Frame payload decoded to null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Frame payload is not valid protocol JSON.", ex);
        }
    }

    public static async Task WriteAsync(Stream stream, Message message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] frame = Encode(message);
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<Message?> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] header = new byte[4];
        int read = await stream.ReadAtLeastAsync(header, 4, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (read == 0)
            return null;
        if (read != 4)
            throw new EndOfStreamException("Stream ended inside a frame header.");

        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > ProtocolConstants.MaxFrameBytes)
            throw new InvalidDataException($"Invalid frame length {length}.");

        byte[] payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);

        try
        {
            return JsonSerializer.Deserialize<Message>(payload, JsonOptions)
                   ?? throw new InvalidDataException("Frame payload decoded to null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Frame payload is not valid protocol JSON.", ex);
        }
    }
}
