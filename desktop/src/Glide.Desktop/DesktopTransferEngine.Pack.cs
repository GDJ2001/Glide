using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Glide.Core.Models;
using Glide.Core.Pack;
using Glide.Core.Security;
using Glide.Core.Storage;
using Glide.Core.Transport.Lan;
using Glide.Desktop.Diagnostics;
using Glide.Transport.Framing;

namespace Glide.Desktop;

public sealed partial class DesktopTransferEngine
{
    private readonly record struct PackAttemptOutcome(
        int VerifiedCount,
        long VerifiedBytes,
        long CumulativeTransferred,
        bool PausedForResume,
        DesktopTransferResult? EarlyResult);

    private readonly record struct PendingPackCommit(
        DesktopOfferItem OfferItem,
        long ReceivedBytes,
        string DigestHex,
        ResumeBatchManifest.Item? Retained);

    private sealed class LanPackWriterStream : Stream
    {
        private readonly LanRecordChannel _channel;
        private readonly BulkRef _bulkRef;
        private readonly byte[] _buffer;
        private readonly Action<int, long>? _onWriteMetrics;
        private int _buffered;

        public LanPackWriterStream(
            LanRecordChannel channel,
            BulkRef bulkRef,
            int bufferSize = StreamBufferBytes,
            Action<int, long>? onWriteMetrics = null)
        {
            _channel = channel;
            _bulkRef = bulkRef;
            _buffer = new byte[Math.Clamp(bufferSize, 4096, StreamBufferBytes)];
            _onWriteMetrics = onWriteMetrics;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadOnlyMemory<byte> remaining = buffer;
            while (!remaining.IsEmpty)
            {
                int space = _buffer.Length - _buffered;
                if (space == 0)
                {
                    await FlushBufferAsync(cancellationToken).ConfigureAwait(false);
                    space = _buffer.Length;
                }
                int toCopy = Math.Min(space, remaining.Length);
                remaining.Span[..toCopy].CopyTo(_buffer.AsSpan(_buffered, toCopy));
                _buffered += toCopy;
                remaining = remaining[toCopy..];
                if (_buffered == _buffer.Length)
                {
                    await FlushBufferAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }

        public override void Flush() =>
            FlushAsync(CancellationToken.None).GetAwaiter().GetResult();

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            FlushBufferAsync(cancellationToken);

        private async Task FlushBufferAsync(CancellationToken cancellationToken)
        {
            if (_buffered == 0) return;
            int count = _buffered;
            _buffered = 0;
            long start = Stopwatch.GetTimestamp();
            await _channel.WriteDataChunkAsync(_bulkRef, _buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            _onWriteMetrics?.Invoke(count, Stopwatch.GetTimestamp() - start);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class LanPackReaderStream : Stream
    {
        private readonly LanRecordChannel _channel;
        private readonly BulkRef _bulkRef;
        private readonly long _expectedStreamBytes;
        private readonly CancellationTokenSource _itemTimeoutCts;
        private readonly TimeSpan _timeout;
        private readonly Action<int, long>? _onReadMetrics;

        private LanRecord.OwnedData? _currentOwned;
        private byte[]? _currentArray;
        private int _currentOffset;
        private int _currentLength;
        private long _totalRead;
        private bool _streamEnded;

        public LanPackReaderStream(
            LanRecordChannel channel,
            BulkRef bulkRef,
            long expectedStreamBytes,
            CancellationTokenSource itemTimeoutCts,
            TimeSpan timeout,
            Action<int, long>? onReadMetrics = null)
        {
            _channel = channel;
            _bulkRef = bulkRef;
            _expectedStreamBytes = expectedStreamBytes;
            _itemTimeoutCts = itemTimeoutCts;
            _timeout = timeout;
            _onReadMetrics = onReadMetrics;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _expectedStreamBytes;
        public override long Position { get => _totalRead; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0) return 0;

            while (_currentOffset >= _currentLength)
            {
                ReleaseCurrentChunk();
                if (_streamEnded)
                {
                    return 0;
                }

                long readStart = Stopwatch.GetTimestamp();
                LanRecord? record = await DesktopControlSequence.ReadOwnedRecordWithDeadlineAsync(
                    _channel,
                    _bulkRef,
                    _itemTimeoutCts,
                    cancellationToken,
                    timeout: _timeout).ConfigureAwait(false);
                long readTicks = Stopwatch.GetTimestamp() - readStart;

                if (record == null)
                {
                    throw new EndOfStreamException("Connection terminated during packed payload transfer.");
                }

                if (record is LanRecord.OwnedData ownedData)
                {
                    if (!string.Equals(ownedData.BulkRef.Value, _bulkRef.Value, StringComparison.Ordinal))
                    {
                        ownedData.Dispose();
                        throw new ProtocolViolationException(WireErrorCodes.MalformedMessage, "Unmatched bulkRef in packed DATA record.");
                    }
                    _totalRead = checked(_totalRead + ownedData.ChunkLength);
                    if (_totalRead > _expectedStreamBytes)
                    {
                        ownedData.Dispose();
                        throw new ProtocolViolationException(WireErrorCodes.LimitExceeded, "Packed stream exceeded declared packedStreamBytes.");
                    }
                    _onReadMetrics?.Invoke(ownedData.ChunkLength, readTicks);
                    _currentOwned = ownedData;
                    _currentArray = null;
                    _currentOffset = 0;
                    _currentLength = ownedData.ChunkLength;
                }
                else if (record is LanRecord.Data dataRecord)
                {
                    if (!string.Equals(dataRecord.BulkRef.Value, _bulkRef.Value, StringComparison.Ordinal))
                    {
                        throw new ProtocolViolationException(WireErrorCodes.MalformedMessage, "Unmatched bulkRef in packed DATA record.");
                    }
                    _totalRead = checked(_totalRead + dataRecord.Chunk.Length);
                    if (_totalRead > _expectedStreamBytes)
                    {
                        throw new ProtocolViolationException(WireErrorCodes.LimitExceeded, "Packed stream exceeded declared packedStreamBytes.");
                    }
                    _onReadMetrics?.Invoke(dataRecord.Chunk.Length, readTicks);
                    _currentOwned = null;
                    _currentArray = dataRecord.Chunk;
                    _currentOffset = 0;
                    _currentLength = dataRecord.Chunk.Length;
                }
                else if (record is LanRecord.StreamEnd streamEnd)
                {
                    if (!string.Equals(streamEnd.BulkRef.Value, _bulkRef.Value, StringComparison.Ordinal))
                    {
                        throw new ProtocolViolationException(WireErrorCodes.MalformedMessage, "Unmatched bulkRef in packed STREAM_END record.");
                    }
                    if (streamEnd.ActualBytes != _totalRead || _totalRead != _expectedStreamBytes)
                    {
                        throw new PackIntegrityException(
                            $"Packed STREAM_END actualBytes {streamEnd.ActualBytes} does not match expected {_expectedStreamBytes} (read {_totalRead}).");
                    }
                    _streamEnded = true;
                    return 0;
                }
                else
                {
                    throw new ProtocolViolationException(
                        WireErrorCodes.ProtocolOrder,
                        $"Unexpected record kind during packed data stream: {record.Kind}.");
                }
            }

            int available = _currentLength - _currentOffset;
            int toCopy = Math.Min(available, buffer.Length);
            if (_currentOwned != null)
            {
                _currentOwned.ChunkSpan.Slice(_currentOffset, toCopy).CopyTo(buffer.Span[..toCopy]);
            }
            else if (_currentArray != null)
            {
                _currentArray.AsSpan(_currentOffset, toCopy).CopyTo(buffer.Span[..toCopy]);
            }
            _currentOffset += toCopy;
            if (_currentOffset >= _currentLength)
            {
                ReleaseCurrentChunk();
            }
            return toCopy;
        }

        private void ReleaseCurrentChunk()
        {
            _currentOwned?.Dispose();
            _currentOwned = null;
            _currentArray = null;
            _currentOffset = 0;
            _currentLength = 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ReleaseCurrentChunk();
            }
            base.Dispose(disposing);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private async Task<PackAttemptOutcome> ExecuteSenderPackAsync(
        LanRecordChannel channel,
        DesktopControlSequence sequence,
        SessionId sessionId,
        BatchId batchId,
        string peerName,
        TransferExecutionUnit.CoalescedPack packUnit,
        IReadOnlyList<PreparedSendItem> preparedItems,
        long cumulativeBeforePack,
        long totalBatchBytes,
        int totalItemCount,
        int verifiedCountSoFar,
        long verifiedBytesSoFar,
        DesktopResumeStore? resumeStore,
        IDesktopTransferInteraction interaction,
        IDesktopTransferAttemptDiagnostics diag,
        CancellationToken cancellationToken)
    {
        string packId = Guid.NewGuid().ToString("D").ToLowerInvariant();
        var bulkRef = new BulkRef(Guid.NewGuid().ToString("D").ToLowerInvariant());

        var preparedById = new Dictionary<string, PreparedSendItem>(packUnit.ItemCount, StringComparer.Ordinal);
        long packPayloadBytes = 0;
        for (int i = 0; i < packUnit.ItemCount; i++)
        {
            PreparedSendItem prepared = preparedItems[packUnit.StartIndex + i];
            preparedById[prepared.ItemId.Value] = prepared;
            packPayloadBytes += prepared.DeclaredSize;
        }

        interaction.OnItemStatus(
            DesktopTransferDirection.Send,
            packUnit.Items[0].Name,
            "Sending");

        await channel.WriteEnvelopeAsync(
            sequence.Create(
                MessageTypes.PackStart,
                sessionId,
                new JsonObject
                {
                    ["batchId"] = batchId.Value,
                    ["packId"] = packId,
                    ["bulkRef"] = bulkRef.Value,
                    ["startItemIndex"] = packUnit.StartIndex,
                    ["itemCount"] = packUnit.ItemCount,
                    ["packedStreamBytes"] = packUnit.PackedStreamBytes.ToString()
                }),
            cancellationToken).ConfigureAwait(false);

        Envelope packReady = await sequence.ReadExpectedAsync(
            channel,
            MessageTypes.PackReady,
            sessionId,
            cancellationToken).ConfigureAwait(false);
        RequireExactString(packReady, "batchId", batchId.Value);
        RequireExactString(packReady, "packId", packId);

        long lastCumulative = cumulativeBeforePack;
        var writerStream = new LanPackWriterStream(
            channel,
            bulkRef,
            StreamBufferBytes,
            onWriteMetrics: (bytes, ticks) => diag.AddTlsWrite(bytes, ticks));

        PackWriteResult writeResult;
        await using (writerStream)
        {
            writeResult = await GlidePackStreamCodec.WritePackStreamAsync(
                packUnit.Items,
                openSourceAsync: (planItem, ct) =>
                {
                    PreparedSendItem prepared = preparedById[planItem.ItemId];
                    Stream fs = new FileStream(
                        prepared.File.FilePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        1_048_576,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    return ValueTask.FromResult(fs);
                },
                output: writerStream,
                onItemCompletedAsync: async (_, planItem, digestHex, _) =>
                {
                    PreparedSendItem prepared = preparedById[planItem.ItemId];
                    var afterTransfer = new FileInfo(prepared.File.FilePath);
                    if (afterTransfer.Length != prepared.DeclaredSize ||
                        afterTransfer.LastWriteTimeUtc != prepared.LastWriteTimeUtc)
                    {
                        throw new ProtocolViolationException(
                            WireErrorCodes.SourceUnavailable,
                            $"Source '{prepared.File.Name}' changed during transfer.");
                    }
                    if (prepared.ResumeDigest is not null && prepared.ResumeDigest != digestHex)
                    {
                        if (resumeStore != null)
                        {
                            await resumeStore.PurgeOriginalSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
                        }
                        throw new ProtocolViolationException(
                            WireErrorCodes.IntegrityMismatch,
                            "The source digest changed after the offer.");
                    }
                },
                onProgress: (localIdx, planItem, packBytesSoFar) =>
                {
                    lastCumulative = cumulativeBeforePack + packBytesSoFar;
                    interaction.OnProgress(
                        new DesktopTransferProgress(
                            DesktopTransferDirection.Send,
                            peerName,
                            planItem.Name,
                            lastCumulative,
                            totalBatchBytes,
                            packUnit.StartIndex + localIdx + 1,
                            totalItemCount));
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (writeResult.ActualStreamBytes != packUnit.PackedStreamBytes)
        {
            throw new ProtocolViolationException(
                WireErrorCodes.SourceUnavailable,
                $"Packed stream size mismatch: emitted {writeResult.ActualStreamBytes}, expected {packUnit.PackedStreamBytes}.");
        }

        await channel.WriteStreamEndAsync(
            bulkRef,
            writeResult.ActualStreamBytes,
            cancellationToken).ConfigureAwait(false);

        await channel.WriteEnvelopeAsync(
            sequence.Create(
                MessageTypes.PackEnd,
                sessionId,
                new JsonObject
                {
                    ["batchId"] = batchId.Value,
                    ["packId"] = packId,
                    ["actualStreamBytes"] = writeResult.ActualStreamBytes.ToString(),
                    ["sha256"] = writeResult.PackDigestHex
                }),
            cancellationToken).ConfigureAwait(false);

        interaction.OnStatus(
            DesktopTransferDirection.Send,
            "Waiting for receiver confirmation…");
        interaction.OnPhase(DesktopTransferDirection.Send, DesktopTransferPhase.WaitingForConfirmation);
        diag.OnPhaseChanged(DesktopTransferPhase.WaitingForConfirmation);

        TimeSpan packDeadline = _timeoutPolicy.CalculateFinalizationDeadline(packPayloadBytes);
        Envelope packResult;
        try
        {
            packResult = await sequence.ReadExpectedAsync(
                channel,
                MessageTypes.PackResult,
                sessionId,
                cancellationToken,
                timeout: packDeadline).ConfigureAwait(false);
        }
        catch (Exception ackError) when (!cancellationToken.IsCancellationRequested && IsUncertainAckFailure(ackError))
        {
            if (await HasUnfinishedAcceptedBatchAsync(resumeStore, sessionId, DesktopResumeJournalRoles.Sender).ConfigureAwait(false))
            {
                return new PackAttemptOutcome(
                    verifiedCountSoFar,
                    verifiedBytesSoFar,
                    lastCumulative,
                    PausedForResume: true,
                    EarlyResult: DesktopTransferResult.PausedForResume(
                        "Transfer paused. Resume when ready.",
                        sessionId.Value,
                        verifiedCountSoFar,
                        verifiedBytesSoFar));
            }
            string uncertainMessage =
                $"Confirmation uncertain for package ({packUnit.ItemCount} files): the connection closed after all bytes and digest were sent, " +
                "while waiting for final receiver confirmation. Check the receiving device before resending.";
            interaction.OnStatus(DesktopTransferDirection.Send, uncertainMessage);
            return new PackAttemptOutcome(
                verifiedCountSoFar,
                verifiedBytesSoFar,
                lastCumulative,
                PausedForResume: false,
                EarlyResult: DesktopTransferResult.Failed(
                    uncertainMessage,
                    TransferErrorCategory.Network,
                    verifiedCountSoFar,
                    verifiedBytesSoFar));
        }

        RequireExactString(packResult, "batchId", batchId.Value);
        RequireExactString(packResult, "packId", packId);

        string status = packResult.Body["status"]?.ToString() ?? "failed";
        if (!string.Equals(status, "verified", StringComparison.Ordinal))
        {
            string code = packResult.Body["code"]?.ToString() ?? WireErrorCodes.WriteFailure;
            throw new ProtocolViolationException(code, $"Receiver rejected package ({code}).");
        }

        RequireExactLong(packResult, "verifiedCount", packUnit.ItemCount);
        RequireExactLong(packResult, "totalVerifiedBytes", packPayloadBytes);
        RequireExactString(packResult, "sha256", writeResult.PackDigestHex);

        var historyEntries = new List<DesktopHistoryEntry>(packUnit.ItemCount);
        var verifiedNames = new List<string>(packUnit.ItemCount);
        DateTimeOffset verifiedAt = DateTimeOffset.Now;
        int nextVerifiedCount = verifiedCountSoFar;
        long nextVerifiedBytes = verifiedBytesSoFar;
        for (int i = 0; i < packUnit.ItemCount; i++)
        {
            PreparedSendItem prepared = preparedItems[packUnit.StartIndex + i];
            nextVerifiedCount++;
            nextVerifiedBytes += prepared.DeclaredSize;
            diag.OnItemVerified(prepared.DeclaredSize);
            verifiedNames.Add(prepared.File.Name);
            historyEntries.Add(new DesktopHistoryEntry(
                DesktopTransferDirection.Send,
                prepared.File.Name,
                prepared.DeclaredSize,
                prepared.File.FilePath,
                peerName,
                verifiedAt));
        }
        interaction.OnItemStatusBatch(DesktopTransferDirection.Send, verifiedNames, "Verified");
        interaction.OnHistoryBatch(historyEntries);

        return new PackAttemptOutcome(
            nextVerifiedCount,
            nextVerifiedBytes,
            cumulativeBeforePack + packPayloadBytes,
            PausedForResume: false,
            EarlyResult: null);
    }

    private async Task<PackAttemptOutcome> ExecuteReceiverPackAsync(
        Envelope packStart,
        LanRecordChannel channel,
        DesktopControlSequence sequence,
        SessionId sessionId,
        string batchId,
        string peerName,
        IReadOnlyList<DesktopOfferItem> allItems,
        int processedItems,
        long cumulativeBeforePack,
        long totalBatchBytes,
        int verifiedCountSoFar,
        long verifiedBytesSoFar,
        DesktopReceiveRequest request,
        bool discardStorage,
        DesktopResumeStore? resumeStore,
        Dictionary<string, ResumeBatchManifest.Item>? resumeItemsById,
        IDesktopTransferInteraction interaction,
        IDesktopTransferAttemptDiagnostics diag,
        CancellationToken cancellationToken)
    {
        RequireExactString(packStart, "batchId", batchId);
        string packId = packStart.Body["packId"]!.ToString();
        string bulkRefText = packStart.Body["bulkRef"]!.ToString();
        var bulkRef = new BulkRef(bulkRefText);

        int startItemIndex = checked((int)long.Parse(packStart.Body["startItemIndex"]!.ToString()));
        int itemCount = checked((int)long.Parse(packStart.Body["itemCount"]!.ToString()));
        if (startItemIndex != processedItems || itemCount < 1 || startItemIndex + itemCount > allItems.Count)
        {
            throw new ProtocolViolationException(
                WireErrorCodes.ProtocolOrder,
                $"PACK_START slice [{startItemIndex}..{startItemIndex + itemCount}) does not match expected position {processedItems} of {allItems.Count}.");
        }

        var sliceOffers = new List<DesktopOfferItem>(itemCount);
        var slicePlan = new List<PackPlanItem>(itemCount);
        long packPayloadBytes = 0;
        for (int i = 0; i < itemCount; i++)
        {
            DesktopOfferItem offer = allItems[startItemIndex + i];
            ResumeBatchManifest.Item? retained = resumeItemsById?.GetValueOrDefault(offer.ItemId);
            sliceOffers.Add(offer);
            slicePlan.Add(new PackPlanItem(offer.ItemId, offer.Name, offer.SizeBytes, retained?.Digest));
            packPayloadBytes += offer.SizeBytes;
        }

        long expectedPackedStreamBytes = GlidePackStreamCodec.ExpectedPackedBytes(slicePlan);
        RequireExactLong(packStart, "packedStreamBytes", expectedPackedStreamBytes);

        interaction.OnItemStatus(
            DesktopTransferDirection.Receive,
            sliceOffers[0].Name,
            "Receiving");

        await channel.WriteEnvelopeAsync(
            sequence.Create(
                MessageTypes.PackReady,
                sessionId,
                new JsonObject
                {
                    ["batchId"] = batchId,
                    ["packId"] = packId
                }),
            cancellationToken).ConfigureAwait(false);

        var commitChannel = Channel.CreateBounded<PendingPackCommit>(new BoundedChannelOptions(4)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        var historyEntries = new List<DesktopHistoryEntry>(itemCount);
        var committedItemIds = new HashSet<string>(StringComparer.Ordinal);
        var verifiedNames = new List<string>(itemCount);
        int committedInPack = 0;
        long committedBytesInPack = 0;
        Exception? commitFailure = null;
        using var commitCts = new CancellationTokenSource();

        Task commitWorker = Task.Run(async () =>
        {
            try
            {
                await foreach (PendingPackCommit pending in commitChannel.Reader.ReadAllAsync(commitCts.Token).ConfigureAwait(false))
                {
                    var itemId = new ItemId(pending.OfferItem.ItemId);
                    string finalPath;
                    if (discardStorage)
                    {
                        finalPath = Path.Combine(request.StagingStore.DestinationRoot, pending.OfferItem.RelativePath);
                    }
                    else
                    {
                        QuarantineCommitResult commitResult = await request.StagingStore
                            .CommitVerifiedQuarantineFileWithMetricsAsync(
                                sessionId,
                                itemId,
                                pending.OfferItem.RelativePath,
                                new Sha256Digest(pending.DigestHex),
                                pending.ReceivedBytes,
                                commitCts.Token,
                                onBeforePublish: null,
                                storageProgressTimeout: _timeoutPolicy.NoPayloadProgressTimeout,
                                onPublishCandidate: pending.Retained == null ? null : (path, token) =>
                                    resumeStore!.RecordBatchPublishCandidateAsync(sessionId, itemId, path, token))
                            .ConfigureAwait(false);
                        finalPath = commitResult.CommittedPath;
                        diag.AddVerificationRead(pending.ReceivedBytes, commitResult.VerificationReadStopwatchTicks);
                        diag.AddCommit(commitResult.CommitStopwatchTicks);
                    }

                    if (pending.Retained != null)
                    {
                        if (!await resumeStore!.RecordVerifiedBatchCommitAsync(
                                sessionId, itemId, pending.ReceivedBytes, pending.DigestHex, CancellationToken.None)
                            .ConfigureAwait(false))
                        {
                            throw new IOException("The verified file was saved, but the resume receipt could not be recorded.");
                        }
                        await resumeStore.PurgeItemAsync(sessionId, itemId, CancellationToken.None).ConfigureAwait(false);
                    }

                    lock (committedItemIds)
                    {
                        committedItemIds.Add(pending.OfferItem.ItemId);
                    }
                    diag.OnItemVerified(pending.OfferItem.SizeBytes);
                    committedInPack++;
                    committedBytesInPack += pending.OfferItem.SizeBytes;
                    verifiedNames.Add(pending.OfferItem.Name);
                    historyEntries.Add(new DesktopHistoryEntry(
                        DesktopTransferDirection.Receive,
                        pending.OfferItem.Name,
                        pending.OfferItem.SizeBytes,
                        finalPath,
                        peerName,
                        DateTimeOffset.Now));
                }
            }
            catch (Exception ex)
            {
                commitFailure = ex;
                commitChannel.Writer.TryComplete(ex);
                try { commitCts.Cancel(); } catch { }
            }
        });

        using var itemTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        long lastCumulative = cumulativeBeforePack;
        PackReadResult readResult;
        try
        {
            using var readerStream = new LanPackReaderStream(
                channel,
                bulkRef,
                expectedPackedStreamBytes,
                itemTimeoutCts,
                _timeoutPolicy.NoPayloadProgressTimeout,
                onReadMetrics: (bytes, ticks) => diag.AddTlsRead(bytes, ticks));

            readResult = await GlidePackStreamCodec.DemuxPackStreamAsync(
                readerStream,
                slicePlan,
                openEntryStagingAsync: (planItem, _) =>
                {
                    if (commitFailure != null)
                    {
                        throw new IOException($"Commit worker failed: {commitFailure.Message}", commitFailure);
                    }
                    if (discardStorage)
                    {
                        return ValueTask.FromResult(Stream.Null);
                    }
                    return ValueTask.FromResult(request.StagingStore.OpenQuarantineWrite(sessionId, new ItemId(planItem.ItemId)));
                },
                onEntryVerifiedAsync: async (idx, planItem, actualBytes, digestHex, ct) =>
                {
                    var itemId = new ItemId(planItem.ItemId);
                    if (!discardStorage)
                    {
                        request.StagingStore.RecordVerifiedQuarantineDigest(
                            sessionId, itemId, new Sha256Digest(digestHex), actualBytes);
                    }
                    if (commitFailure != null)
                    {
                        throw new IOException($"Commit worker failed: {commitFailure.Message}", commitFailure);
                    }
                    await commitChannel.Writer.WriteAsync(
                        new PendingPackCommit(
                            sliceOffers[idx],
                            actualBytes,
                            digestHex,
                            resumeItemsById?.GetValueOrDefault(planItem.ItemId)),
                        ct).ConfigureAwait(false);
                },
                onEntryFailedAsync: (_, planItem, _, _) =>
                {
                    if (!discardStorage)
                    {
                        request.StagingStore.PurgeQuarantine(sessionId, new ItemId(planItem.ItemId));
                    }
                    return ValueTask.CompletedTask;
                },
                onProgress: (idx, planItem, packBytesSoFar) =>
                {
                    lastCumulative = cumulativeBeforePack + packBytesSoFar;
                    interaction.OnProgress(
                        new DesktopTransferProgress(
                            DesktopTransferDirection.Receive,
                            peerName,
                            planItem.Name,
                            lastCumulative,
                            totalBatchBytes,
                            startItemIndex + idx + 1,
                            allItems.Count));
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ex is PackIntegrityException)
            {
                commitChannel.Writer.TryComplete(ex);
                try { commitCts.Cancel(); } catch { }
            }
            else
            {
                // Preserve already-verified queued entries on disconnect or pause-for-resume.
                commitChannel.Writer.TryComplete();
            }
            try { await commitWorker.ConfigureAwait(false); } catch { }
            if (!discardStorage)
            {
                foreach (DesktopOfferItem offer in sliceOffers)
                {
                    bool alreadyCommitted;
                    lock (committedItemIds)
                    {
                        alreadyCommitted = committedItemIds.Contains(offer.ItemId);
                    }
                    if (!alreadyCommitted)
                    {
                        request.StagingStore.PurgeQuarantine(sessionId, new ItemId(offer.ItemId));
                    }
                }
            }
            if (!cancellationToken.IsCancellationRequested &&
                ex is PackIntegrityException or ProtocolViolationException)
            {
                string failCode = ex is PackIntegrityException
                    ? WireErrorCodes.IntegrityMismatch
                    : ((ProtocolViolationException)ex).FailureCode;
                try
                {
                    await channel.WriteEnvelopeAsync(
                        sequence.Create(
                            MessageTypes.PackResult,
                            sessionId,
                            new JsonObject
                            {
                                ["batchId"] = batchId,
                                ["packId"] = packId,
                                ["status"] = "failed",
                                ["verifiedCount"] = committedInPack,
                                ["totalVerifiedBytes"] = committedBytesInPack.ToString(),
                                ["code"] = failCode
                            }),
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }
            throw;
        }

        interaction.OnPhase(DesktopTransferDirection.Receive, DesktopTransferPhase.Verifying);
        diag.OnPhaseChanged(DesktopTransferPhase.Verifying);

        Envelope packEnd = await sequence.ReadExpectedAsync(
            channel,
            MessageTypes.PackEnd,
            sessionId,
            cancellationToken).ConfigureAwait(false);
        RequireExactString(packEnd, "batchId", batchId);
        RequireExactString(packEnd, "packId", packId);
        RequireExactLong(packEnd, "actualStreamBytes", readResult.ActualStreamBytes);

        string declaredPackSha = packEnd.Body["sha256"]!.ToString();
        if (!string.Equals(declaredPackSha, readResult.PackDigestHex, StringComparison.Ordinal))
        {
            commitChannel.Writer.TryComplete(new PackIntegrityException("PACK_END sha256 mismatch."));
            try { commitCts.Cancel(); } catch { }
            try { await commitWorker.ConfigureAwait(false); } catch { }
            if (resumeStore != null)
            {
                await resumeStore.PurgeOriginalSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            }
            if (!discardStorage)
            {
                foreach (DesktopOfferItem offer in sliceOffers)
                {
                    request.StagingStore.PurgeQuarantine(sessionId, new ItemId(offer.ItemId));
                }
            }
            await channel.WriteEnvelopeAsync(
                sequence.Create(
                    MessageTypes.PackResult,
                    sessionId,
                    new JsonObject
                    {
                        ["batchId"] = batchId,
                        ["packId"] = packId,
                        ["status"] = "failed",
                        ["verifiedCount"] = committedInPack,
                        ["totalVerifiedBytes"] = committedBytesInPack.ToString(),
                        ["code"] = WireErrorCodes.IntegrityMismatch
                    }),
                cancellationToken).ConfigureAwait(false);
            throw new ProtocolViolationException(WireErrorCodes.IntegrityMismatch, "PACK_END sha256 mismatch.");
        }

        interaction.OnPhase(DesktopTransferDirection.Receive, DesktopTransferPhase.Saving);
        diag.OnPhaseChanged(DesktopTransferPhase.Saving);
        commitChannel.Writer.Complete();
        await commitWorker.ConfigureAwait(false);
        if (commitFailure != null)
        {
            throw new IOException($"Failed to save verified package files: {commitFailure.Message}", commitFailure);
        }

        await channel.WriteEnvelopeAsync(
            sequence.Create(
                MessageTypes.PackResult,
                sessionId,
                new JsonObject
                {
                    ["batchId"] = batchId,
                    ["packId"] = packId,
                    ["status"] = "verified",
                    ["verifiedCount"] = readResult.VerifiedCount,
                    ["totalVerifiedBytes"] = readResult.TotalVerifiedBytes.ToString(),
                    ["sha256"] = readResult.PackDigestHex
                }),
            cancellationToken).ConfigureAwait(false);

        interaction.OnItemStatusBatch(DesktopTransferDirection.Receive, verifiedNames, "Verified");
        interaction.OnHistoryBatch(historyEntries);

        return new PackAttemptOutcome(
            verifiedCountSoFar + committedInPack,
            verifiedBytesSoFar + committedBytesInPack,
            cumulativeBeforePack + packPayloadBytes,
            PausedForResume: false,
            EarlyResult: null);
    }
}
