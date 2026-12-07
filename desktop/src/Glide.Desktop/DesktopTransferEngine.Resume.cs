using System.Buffers;
using Glide.Core.Models;
using Glide.Core.Storage;

namespace Glide.Desktop;

public sealed partial class DesktopTransferEngine
{
    private sealed class DesktopResumeCancellation(
        DesktopResumeStore? store, SessionId session, CancellationToken cancellationToken,
        Func<bool>? preserveOnStop = null) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            if (store == null || !cancellationToken.IsCancellationRequested)
                return;
            if (preserveOnStop?.Invoke() == true || DesktopStopForResumeContext.IsRequested)
                return;
            try
            {
                await store.PurgeOriginalSessionAsync(session, CancellationToken.None).ConfigureAwait(false);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<bool> HasUnfinishedAcceptedBatchAsync(
        DesktopResumeStore? store, SessionId sessionId, string role)
    {
        if (store == null)
            return false;
        try
        {
            return await store.HasActiveAcceptedBatchAsync(sessionId, role, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    private sealed class ResumeRecordingStream : Stream
    {
        private readonly Stream _destination;
        private readonly IDesktopReceiverResumeWriter _writer;
        private readonly int _chunkSize;
        private readonly long _total;
        private byte[]? _chunk;
        private long _position;
        private long _nextChunkIndex;
        private int _buffered;

        public ResumeRecordingStream(Stream destination, IDesktopReceiverResumeWriter writer,
            ResumeBatchManifest.Item item, long offset)
        {
            if (item.ChunkSize <= 0 || offset < 0 || offset > item.SizeBytes || offset % item.ChunkSize != 0)
                throw new ArgumentException("Invalid resume chunk boundary.");
            _destination = destination;
            _writer = writer ?? throw new ArgumentNullException(nameof(writer));
            _chunkSize = item.ChunkSize;
            _total = item.SizeBytes;
            _position = offset;
            _nextChunkIndex = offset / _chunkSize;
            _chunk = ArrayPool<byte>.Shared.Rent(_chunkSize);
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, string? completedChunkSha256Hex,
            CancellationToken cancellationToken = default) =>
            WriteCoreAsync(buffer, completedChunkSha256Hex, cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            WriteCoreAsync(buffer, completedChunkSha256Hex: null, cancellationToken);

        private async ValueTask WriteCoreAsync(ReadOnlyMemory<byte> buffer, string? completedChunkSha256Hex,
            CancellationToken cancellationToken)
        {
            byte[] chunk = _chunk ?? throw new ObjectDisposedException(nameof(ResumeRecordingStream));
            if (buffer.Length > _total - _position)
                throw new InvalidDataException("Resume data exceeds the approved length.");
            if (!ReferenceEquals(_destination, Stream.Null))
            {
                await _destination.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            string? pendingDigest = completedChunkSha256Hex;
            while (!buffer.IsEmpty)
            {
                int length = Math.Min(buffer.Length, _chunkSize - _buffered);
                buffer[..length].CopyTo(chunk.AsMemory(_buffered));
                buffer = buffer[length..];
                _position += length;
                _buffered += length;
                if (_buffered == _chunkSize || _position == _total)
                {
                    await _writer.WriteChunkAsync(
                        _nextChunkIndex,
                        chunk.AsMemory(0, _buffered),
                        pendingDigest,
                        cancellationToken).ConfigureAwait(false);
                    pendingDigest = null;
                    _nextChunkIndex++;
                    _buffered = 0;
                }
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => _chunk != null;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => _destination.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _destination.FlushAsync(cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _chunk, null) is { } chunk)
                ArrayPool<byte>.Shared.Return(chunk, clearArray: true);
            base.Dispose(disposing);
        }
    }
}
