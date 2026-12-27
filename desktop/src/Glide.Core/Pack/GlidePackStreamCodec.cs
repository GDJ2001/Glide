using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Glide.Core.Pack;

public sealed class PackIntegrityException : IOException
{
    public PackIntegrityException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

public sealed record PackWriteResult(
    long ActualStreamBytes,
    string PackDigestHex,
    IReadOnlyDictionary<string, string> ItemDigestsHex);

public sealed record PackReadResult(
    long ActualStreamBytes,
    string PackDigestHex,
    int VerifiedCount,
    long TotalVerifiedBytes);

/// <summary>
/// Deterministic, zero-copy big-endian binary codec for <c>pack-v1</c> coalesced dataset streaming.
/// Matches Android <c>GlidePackStreamCodec</c> byte-for-byte.
/// </summary>
public static class GlidePackStreamCodec
{
    public static ReadOnlySpan<byte> PackMagic => "GLPK"u8;
    public static ReadOnlySpan<byte> EntryMagic => "GPKE"u8;

    public const int FormatVersion = 1;
    public const int PackHeaderBytes = 12;
    public const int EntryHeaderBytes = 28;
    public const int EntryTrailerBytes = 40;
    public const int EntryFramingBytes = EntryHeaderBytes + EntryTrailerBytes; // 68
    public const int CopyBufferBytes = 65_536;

    public static long ExpectedPackedBytes(IReadOnlyList<PackPlanItem> items)
    {
        long total = PackHeaderBytes;
        for (int i = 0; i < items.Count; i++)
        {
            long size = items[i].SizeBytes;
            if (size < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(items), $"Item size must be non-negative: {size}");
            }
            total = checked(total + EntryFramingBytes + size);
        }
        return total;
    }

    public static byte[] BuildPackHeader(int itemCount)
    {
        if (itemCount is < 1 or > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(itemCount), "itemCount must be in 1..1000.");
        }
        var header = new byte[PackHeaderBytes];
        PackMagic.CopyTo(header.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), FormatVersion);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8, 4), (uint)itemCount);
        return header;
    }

    public static byte[] BuildEntryHeader(string itemId, long declaredSizeBytes)
    {
        if (declaredSizeBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(declaredSizeBytes));
        }
        if (!Guid.TryParse(itemId, out Guid guid))
        {
            throw new FormatException($"Invalid UUID '{itemId}'.");
        }
        var header = new byte[EntryHeaderBytes];
        EntryMagic.CopyTo(header.AsSpan(0, 4));
        if (!guid.TryWriteBytes(header.AsSpan(4, 16), bigEndian: true, out int written) || written != 16)
        {
            throw new InvalidOperationException("Failed to serialize UUID in big-endian byte order.");
        }
        BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(20, 8), declaredSizeBytes);
        return header;
    }

    public static byte[] BuildEntryTrailer(long actualBytes, ReadOnlySpan<byte> rawSha256)
    {
        if (rawSha256.Length != 32)
        {
            throw new ArgumentException("SHA-256 digest must be exactly 32 bytes.", nameof(rawSha256));
        }
        var trailer = new byte[EntryTrailerBytes];
        BinaryPrimitives.WriteInt64BigEndian(trailer.AsSpan(0, 8), actualBytes);
        rawSha256.CopyTo(trailer.AsSpan(8, 32));
        return trailer;
    }

    public static void ValidatePackHeader(ReadOnlySpan<byte> header, int expectedItemCount)
    {
        if (header.Length != PackHeaderBytes)
        {
            throw new PackIntegrityException($"Invalid pack header length: {header.Length}");
        }
        if (!header[..4].SequenceEqual(PackMagic))
        {
            throw new PackIntegrityException("Invalid pack stream magic header.");
        }
        uint version = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(4, 4));
        if (version != FormatVersion)
        {
            throw new PackIntegrityException($"Unsupported pack format version: {version}");
        }
        uint declaredCount = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(8, 4));
        if (declaredCount != (uint)expectedItemCount)
        {
            throw new PackIntegrityException($"Pack header itemCount {declaredCount} does not match expected {expectedItemCount}.");
        }
    }

    public static void ValidateEntryHeader(ReadOnlySpan<byte> header, PackPlanItem expectedItem, int entryIndex)
    {
        if (header.Length != EntryHeaderBytes)
        {
            throw new PackIntegrityException($"Invalid entry header length at index {entryIndex}.");
        }
        if (!header[..4].SequenceEqual(EntryMagic))
        {
            throw new PackIntegrityException($"Invalid entry magic header at index {entryIndex}.");
        }
        var entryGuid = new Guid(header.Slice(4, 16), bigEndian: true);
        string entryUuid = entryGuid.ToString("D").ToLowerInvariant();
        if (!string.Equals(entryUuid, expectedItem.ItemId, StringComparison.OrdinalIgnoreCase))
        {
            throw new PackIntegrityException($"Entry UUID mismatch at index {entryIndex}: got {entryUuid}, expected {expectedItem.ItemId}.");
        }
        long declaredSize = BinaryPrimitives.ReadInt64BigEndian(header.Slice(20, 8));
        if (declaredSize != expectedItem.SizeBytes)
        {
            throw new PackIntegrityException($"Entry size mismatch for '{expectedItem.Name}': got {declaredSize}, expected {expectedItem.SizeBytes}.");
        }
    }

    public static string ValidateEntryTrailer(
        ReadOnlySpan<byte> trailer,
        PackPlanItem expectedItem,
        ReadOnlySpan<byte> actualRawSha256)
    {
        if (trailer.Length != EntryTrailerBytes)
        {
            throw new PackIntegrityException($"Invalid entry trailer length for '{expectedItem.Name}'.");
        }
        long trailerBytes = BinaryPrimitives.ReadInt64BigEndian(trailer.Slice(0, 8));
        if (trailerBytes != expectedItem.SizeBytes)
        {
            throw new PackIntegrityException($"Entry trailer byte count mismatch for '{expectedItem.Name}': got {trailerBytes}, expected {expectedItem.SizeBytes}.");
        }
        ReadOnlySpan<byte> expectedRaw = trailer.Slice(8, 32);
        if (!CryptographicOperations.FixedTimeEquals(expectedRaw, actualRawSha256))
        {
            throw new PackIntegrityException($"Entry SHA-256 mismatch for '{expectedItem.Name}'.");
        }
        string digestHex = Convert.ToHexStringLower(actualRawSha256);
        if (expectedItem.ExpectedDigestHex != null &&
            !string.Equals(expectedItem.ExpectedDigestHex, digestHex, StringComparison.OrdinalIgnoreCase))
        {
            throw new PackIntegrityException($"Entry digest does not match offered digest for '{expectedItem.Name}'.");
        }
        return digestHex;
    }

    public static async Task<PackWriteResult> WritePackStreamAsync(
        IReadOnlyList<PackPlanItem> items,
        Func<PackPlanItem, CancellationToken, ValueTask<Stream>> openSourceAsync,
        Stream output,
        Func<int, PackPlanItem, string, CancellationToken, ValueTask>? onItemCompletedAsync = null,
        Action<int, PackPlanItem, long>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
        {
            throw new ArgumentException("Pack must contain at least 1 item.", nameof(items));
        }

        using var packHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var itemHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var itemDigests = new Dictionary<string, string>(items.Count, StringComparer.Ordinal);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
        byte[] rawItemHash = new byte[32];
        long totalStreamBytes = 0;
        long totalPayloadBytes = 0;

        async ValueTask EmitAsync(ReadOnlyMemory<byte> data)
        {
            if (data.Length == 0) return;
            await output.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            packHash.AppendData(data.Span);
            totalStreamBytes += data.Length;
        }

        try
        {
            byte[] packHeader = BuildPackHeader(items.Count);
            await EmitAsync(packHeader).ConfigureAwait(false);

            for (int idx = 0; idx < items.Count; idx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PackPlanItem item = items[idx];

                byte[] entryHeader = BuildEntryHeader(item.ItemId, item.SizeBytes);
                await EmitAsync(entryHeader).ConfigureAwait(false);

                long itemBytes = 0;
                await using (Stream source = await openSourceAsync(item, cancellationToken).ConfigureAwait(false))
                {
                    while (true)
                    {
                        int read = await source.ReadAsync(buffer.AsMemory(0, CopyBufferBytes), cancellationToken).ConfigureAwait(false);
                        if (read <= 0) break;
                        itemBytes = checked(itemBytes + read);
                        if (itemBytes > item.SizeBytes)
                        {
                            throw new IOException($"Source '{item.Name}' grew beyond declared size {item.SizeBytes} bytes.");
                        }
                        itemHash.AppendData(buffer.AsSpan(0, read));
                        await EmitAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                        totalPayloadBytes += read;
                        onProgress?.Invoke(idx, item, totalPayloadBytes);
                    }
                }

                if (itemBytes != item.SizeBytes)
                {
                    throw new EndOfStreamException($"Source '{item.Name}' ended early: expected {item.SizeBytes} bytes, read {itemBytes}.");
                }

                itemHash.GetHashAndReset(rawItemHash);
                string itemDigestHex = Convert.ToHexStringLower(rawItemHash);
                if (item.ExpectedDigestHex != null &&
                    !string.Equals(item.ExpectedDigestHex, itemDigestHex, StringComparison.OrdinalIgnoreCase))
                {
                    throw new PackIntegrityException($"Source '{item.Name}' digest changed after offer.");
                }

                byte[] trailer = BuildEntryTrailer(itemBytes, rawItemHash);
                await EmitAsync(trailer).ConfigureAwait(false);

                itemDigests[item.ItemId] = itemDigestHex;
                if (onItemCompletedAsync != null)
                {
                    await onItemCompletedAsync(idx, item, itemDigestHex, cancellationToken).ConfigureAwait(false);
                }
                if (item.SizeBytes == 0)
                {
                    onProgress?.Invoke(idx, item, totalPayloadBytes);
                }
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            return new PackWriteResult(
                ActualStreamBytes: totalStreamBytes,
                PackDigestHex: Convert.ToHexStringLower(packHash.GetHashAndReset()),
                ItemDigestsHex: itemDigests);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async Task<PackReadResult> DemuxPackStreamAsync(
        Stream input,
        IReadOnlyList<PackPlanItem> expectedItems,
        Func<PackPlanItem, CancellationToken, ValueTask<Stream>> openEntryStagingAsync,
        Func<int, PackPlanItem, long, string, CancellationToken, ValueTask> onEntryVerifiedAsync,
        Func<int, PackPlanItem, Exception, CancellationToken, ValueTask>? onEntryFailedAsync = null,
        Action<int, PackPlanItem, long>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (expectedItems.Count == 0)
        {
            throw new ArgumentException("Expected items list must be non-empty.", nameof(expectedItems));
        }

        using var packHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var itemHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long totalStreamBytes = 0;
        long totalPayloadBytes = 0;

        async ValueTask ReadExactAsync(byte[] target, int count, string context)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = await input.ReadAsync(target.AsMemory(offset, count - offset), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    throw new EndOfStreamException($"Unexpected end of pack stream while reading {context} (got {offset} of {count} bytes).");
                }
                offset += read;
            }
            packHash.AppendData(target.AsSpan(0, count));
            totalStreamBytes += count;
        }

        byte[] packHeader = new byte[PackHeaderBytes];
        await ReadExactAsync(packHeader, PackHeaderBytes, "pack header").ConfigureAwait(false);
        ValidatePackHeader(packHeader, expectedItems.Count);

        byte[] entryHeader = new byte[EntryHeaderBytes];
        byte[] entryTrailer = new byte[EntryTrailerBytes];
        byte[] actualRawHash = new byte[32];
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);

        try
        {
            for (int idx = 0; idx < expectedItems.Count; idx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PackPlanItem item = expectedItems[idx];

                await ReadExactAsync(entryHeader, EntryHeaderBytes, $"entry header #{idx}").ConfigureAwait(false);
                ValidateEntryHeader(entryHeader, item, idx);

                long remaining = item.SizeBytes;
                bool entryVerified = false;
                try
                {
                    await using (Stream staging = await openEntryStagingAsync(item, cancellationToken).ConfigureAwait(false))
                    {
                        while (remaining > 0)
                        {
                            int toRead = (int)Math.Min(remaining, CopyBufferBytes);
                            int read = await input.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                            if (read <= 0)
                            {
                                throw new EndOfStreamException($"Unexpected end of pack stream during payload for '{item.Name}'.");
                            }
                            await staging.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                            itemHash.AppendData(buffer.AsSpan(0, read));
                            packHash.AppendData(buffer.AsSpan(0, read));
                            totalStreamBytes += read;
                            totalPayloadBytes += read;
                            remaining -= read;
                            onProgress?.Invoke(idx, item, totalPayloadBytes);
                        }
                        await staging.FlushAsync(cancellationToken).ConfigureAwait(false);
                    }

                    await ReadExactAsync(entryTrailer, EntryTrailerBytes, $"entry trailer #{idx}").ConfigureAwait(false);
                    itemHash.GetHashAndReset(actualRawHash);
                    string actualDigestHex = ValidateEntryTrailer(entryTrailer, item, actualRawHash);

                    entryVerified = true;
                    await onEntryVerifiedAsync(idx, item, item.SizeBytes, actualDigestHex, cancellationToken).ConfigureAwait(false);
                    if (item.SizeBytes == 0)
                    {
                        onProgress?.Invoke(idx, item, totalPayloadBytes);
                    }
                }
                catch (Exception ex)
                {
                    if (!entryVerified && onEntryFailedAsync != null)
                    {
                        await onEntryFailedAsync(idx, item, ex, CancellationToken.None).ConfigureAwait(false);
                    }
                    throw;
                }
            }

            byte[] trailing = new byte[1];
            int extra = await input.ReadAsync(trailing.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (extra > 0)
            {
                throw new PackIntegrityException("Unexpected trailing bytes after final pack entry trailer.");
            }

            return new PackReadResult(
                ActualStreamBytes: totalStreamBytes,
                PackDigestHex: Convert.ToHexStringLower(packHash.GetHashAndReset()),
                VerifiedCount: expectedItems.Count,
                TotalVerifiedBytes: totalPayloadBytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
