using System.Buffers.Binary;
using Glide.Core.Codec;
using Glide.Core.Models;

namespace Glide.Transport.Framing;

public sealed class LengthPrefixedFrameChannel
{
    public const int MaxControlBytes = 16384;
    public const int ChunkSize = 65536; // 64 KiB

    private readonly Stream _stream;

    public LengthPrefixedFrameChannel(Stream stream)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }

    public async Task WriteEnvelopeAsync(Envelope envelope, CancellationToken cancellationToken = default)
    {
        byte[] payload = ProtocolCodec.Encode(envelope);
        if (payload.Length > MaxControlBytes)
        {
            throw new ProtocolViolationException(
                WireErrorCodes.LimitExceeded,
                $"Control payload size {payload.Length} exceeds maximum {MaxControlBytes} bytes");
        }

        int totalLen = 4 + payload.Length;
        byte[] frame = System.Buffers.ArrayPool<byte>.Shared.Rent(totalLen);
        try
        {
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)payload.Length);
            payload.AsSpan().CopyTo(frame.AsSpan(4, payload.Length));

            await _stream.WriteAsync(frame.AsMemory(0, totalLen), cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(frame);
        }
    }

    public async Task<Envelope> ReadEnvelopeAsync(CancellationToken cancellationToken = default)
    {
        byte[] header = System.Buffers.ArrayPool<byte>.Shared.Rent(4);
        uint len;
        try
        {
            await ReadExactAsync(_stream, header, 0, 4, cancellationToken).ConfigureAwait(false);
            len = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(header);
        }
        if (len == 0)
        {
            throw new ProtocolViolationException(
                WireErrorCodes.MalformedMessage,
                "Framed message length must be positive (got 0)");
        }

        if (len > MaxControlBytes)
        {
            throw new ProtocolViolationException(
                WireErrorCodes.LimitExceeded,
                $"Framed control message size {len} exceeds maximum {MaxControlBytes} bytes");
        }

        byte[] payload = new byte[len];
        await ReadExactAsync(_stream, payload, 0, (int)len, cancellationToken);

        return ProtocolCodec.Decode(payload);
    }

    public async Task WriteBulkStreamAsync(Stream sourceStream, long totalBytes, CancellationToken cancellationToken = default)
    {
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(ChunkSize);
        try
        {
            long remaining = totalBytes;

            while (remaining > 0)
            {
                int toRead = (int)Math.Min(ChunkSize, remaining);
                int read = await sourceStream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    throw new ProtocolViolationException(
                        WireErrorCodes.ReadFailure,
                        $"Premature EOF reading bulk stream: expected {totalBytes} bytes, stopped at {totalBytes - remaining}");
                }

                await _stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                remaining -= read;
            }

            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        int readTotal = 0;
        while (readTotal < count)
        {
            int r = await stream.ReadAsync(buffer.AsMemory(offset + readTotal, count - readTotal), cancellationToken);
            if (r <= 0)
            {
                if (readTotal == 0) throw new EndOfStreamException("End of stream reached");
                throw new ProtocolViolationException(
                    WireErrorCodes.MalformedMessage,
                    $"Stream truncated: expected {count} bytes, read only {readTotal}");
            }
            readTotal += r;
        }
    }
}
