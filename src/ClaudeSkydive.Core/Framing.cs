using System.Buffers.Binary;
using System.Text;

namespace ClaudeSkydive;

/// <summary>
/// Length-prefixed framing: a 4-byte big-endian length, then that many bytes of UTF-8 JSON.
/// Unlike "read until the JSON parses", a frame boundary is never ambiguous and a
/// truncated message is always detected.
/// </summary>
public static class Framing
{
    public const int MaxFrameBytes = 32 * 1024 * 1024;

    public static async Task WriteAsync(Stream stream, string json, CancellationToken ct = default)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        if (payload.Length > MaxFrameBytes)
            throw new InvalidDataException($"Frame of {payload.Length} bytes exceeds the {MaxFrameBytes}-byte limit.");
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Returns null on a clean end of stream before any header byte.</summary>
    public static async Task<string?> ReadAsync(Stream stream, CancellationToken ct = default)
    {
        var header = new byte[4];
        var got = await ReadExactlyOrEofAsync(stream, header, ct).ConfigureAwait(false);
        if (got == 0) return null;
        if (got < 4) throw new EndOfStreamException("Connection closed in the middle of a frame header.");
        var length = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (length > MaxFrameBytes)
            throw new InvalidDataException($"Incoming frame of {length} bytes exceeds the {MaxFrameBytes}-byte limit.");
        var payload = new byte[length];
        if (await ReadExactlyOrEofAsync(stream, payload, ct).ConfigureAwait(false) < length)
            throw new EndOfStreamException("Connection closed in the middle of a frame.");
        return Encoding.UTF8.GetString(payload);
    }

    private static async Task<int> ReadExactlyOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
