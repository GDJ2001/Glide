using System.Diagnostics;
using System.Runtime.CompilerServices;
using Glide.Transport.Sockets;
using Glide.Desktop.Diagnostics;
using Glide.Desktop.Services;
using Glide.Core.Security;
using Glide.Core.Storage;
using Glide.Core.Pairing;

namespace Glide.Desktop;

internal static class DesktopStopForResumeContext
{
    private static readonly AsyncLocal<StrongBox<bool>?> CurrentFlag = new();

    public static bool IsRequested => CurrentFlag.Value?.Value == true;

    public static IDisposable Enter(StrongBox<bool> flag)
    {
        var previous = CurrentFlag.Value;
        CurrentFlag.Value = flag;
        return new Scope(previous);
    }

    private sealed class Scope(StrongBox<bool>? previous) : IDisposable
    {
        public void Dispose() => CurrentFlag.Value = previous;
    }
}

public sealed record DesktopCancellationTiming(
    long RequestedTimestamp,
    long UiUpdatedTimestamp,
    long ResourcesReleasedTimestamp,
    double UiCancelLatencyMs,
    double ResourceReleaseLatencyMs);

/// <summary>
/// Owns the single active desktop batch. Both GUI and CLI callers use this boundary so a second
/// incoming or outgoing request cannot race an active consent or transfer session.
/// </summary>
public sealed class DesktopTransferRuntime : IAsyncDisposable
{
    private readonly IDesktopTransferExecutor _executor;
    private readonly SemaphoreSlim _activeBatch = new(1, 1);
    private readonly object _gate = new();
    private CancellationTokenSource? _activeCancellation;
    private StrongBox<bool>? _activeStopForResume;
    private Task? _activeTransferTask;
    private DesktopTransferSnapshot _snapshot = DesktopTransferSnapshot.Idle;
    private long _activeCancelRequestedTimestamp;
    private long _activeCancelUiUpdatedTimestamp;

    public DesktopTransferRuntime(IDesktopTransferExecutor? executor = null)
    {
        _executor = executor ?? new DesktopTransferEngine();
    }

    public event EventHandler<DesktopTransferSnapshot>? SnapshotChanged;
    public event EventHandler<TransferEvent>? EventOccurred;

    public DesktopCancellationTiming? LastCancellationTiming { get; private set; }
    public R3DiagnosticReport? LastR3DiagnosticReport { get; private set; }

    public DesktopTransferSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return _snapshot;
            }
        }
    }

    public bool IsBusy => _activeBatch.CurrentCount == 0;

    public void UpdateAdaptiveIoOptions(DesktopTransferIoOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (_executor is DesktopTransferEngine engine)
        {
            engine.UpdateAdaptiveIoOptions(options);
        }
    }

    public bool CancelActiveTransfer()
    {
        lock (_gate)
        {
            if (_activeCancellation == null || _activeCancellation.IsCancellationRequested)
            {
                return false;
            }

            if (_activeStopForResume != null)
            {
                _activeStopForResume.Value = false;
            }
            Volatile.Write(ref _activeCancelRequestedTimestamp, Stopwatch.GetTimestamp());
            _activeCancellation.Cancel();
            return true;
        }
    }

    public bool StopActiveTransferForResume()
    {
        lock (_gate)
        {
            if (_activeCancellation == null || _activeCancellation.IsCancellationRequested)
            {
                return false;
            }

            if (_activeStopForResume != null)
            {
                _activeStopForResume.Value = true;
            }
            _activeCancellation.Cancel();
            return true;
        }
    }

    public bool ClearPausedState(string message = "Transfer cancelled.")
    {
        DesktopTransferSnapshot current;
        lock (_gate)
        {
            if (_snapshot.Phase != DesktopTransferPhase.Paused)
            {
                return false;
            }
            current = _snapshot;
        }

        DesktopTransferResult result = DesktopTransferResult.CancelledByUser(message);
        SetSnapshot(new DesktopTransferSnapshot(
            DesktopTransferPhase.Cancelled,
            current.Direction,
            current.PeerName,
            message,
            result,
            current.RunId));
        NotifyEvent(new TransferEvent.Failed(result.ErrorCategory, message));
        return true;
    }

    public Task<DesktopTransferResult> SendAsync(
        DesktopSendRequest request,
        IDesktopTransferInteraction interaction,
        CancellationToken cancellationToken = default) =>
        RunAsync(
            DesktopTransferDirection.Send,
            request.Invitation?.Name ?? "Pending peer",
            (observer, token) => _executor.SendAsync(request, observer, token),
            interaction,
            cancellationToken);

    public Task<DesktopTransferResult> SendTrustedAsync(
        DesktopSendRequest request,
        IDesktopTransferInteraction interaction,
        CancellationToken cancellationToken = default) =>
        RunAsync(
            DesktopTransferDirection.Send,
            "Paired device",
            (observer, token) => _executor.SendTrustedAsync(request, observer, token),
            interaction,
            cancellationToken);

    public Task<DesktopTransferResult> ReceiveAsync(
        TlsSocketConnection connection,
        DesktopReceiveRequest request,
        IDesktopTransferInteraction interaction,
        CancellationToken cancellationToken = default) =>
        RunAsync(
            DesktopTransferDirection.Receive,
            "Incoming peer",
            (observer, token) => _executor.ReceiveAsync(connection, request, observer, token),
            interaction,
            cancellationToken);

    public async Task<DesktopTransferResult> ReceiveTrustedAsync(
        TlsSocketConnection connection,
        Glide.Core.Pairing.Profile2Message.SessionOpen open,
        DesktopReceiveRequest request,
        IDesktopTransferInteraction interaction,
        CancellationToken cancellationToken = default)
    {
        string peerName = string.IsNullOrWhiteSpace(open.InitiatorDeviceName)
            ? "Paired device"
            : open.InitiatorDeviceName;
        return await RunAsync(
            DesktopTransferDirection.Receive,
            peerName,
            (observer, token) => _executor.ReceiveTrustedAsync(
                connection, open, request, observer, isBusy: false, token),
            interaction,
            cancellationToken,
            (token) => _executor.ReceiveTrustedAsync(
                connection, open, request, SilentInteraction.Instance, isBusy: true, token));
    }

    public Task<DesktopTransferResult> ReceiveFromInvitationAsync(
        DesktopReceiveRequest request,
        IDesktopTransferInteraction interaction,
        CancellationToken cancellationToken = default) =>
        RunAsync(
            DesktopTransferDirection.Receive,
            request.Invitation?.Name ?? "Sending peer",
            (observer, token) => _executor.ReceiveFromInvitationAsync(request, observer, token),
            interaction,
            cancellationToken);

    public Task<DesktopTransferResult> ResumeTrustedAsync(
        DesktopResumeRequest request, IDesktopTransferInteraction interaction,
        CancellationToken cancellationToken = default) =>
        RunAsync(request.Batch.Role == DesktopResumeJournalRoles.Sender
                ? DesktopTransferDirection.Send : DesktopTransferDirection.Receive,
            "Paired device", (observer, token) => _executor.ResumeTrustedAsync(request, observer, token),
            interaction, cancellationToken);

    public Task<DesktopTransferResult> ReceiveTrustedResumeAsync(
        TlsSocketConnection connection, Profile2Message.SessionOpen open, DesktopReceiveRequest request,
        IDesktopTransferInteraction interaction, CancellationToken cancellationToken = default) =>
        RunAsync(open.InitiatorRole == DesktopResumeJournalRoles.Sender
                ? DesktopTransferDirection.Receive : DesktopTransferDirection.Send,
            open.InitiatorDeviceName,
            (observer, token) => _executor.ReceiveTrustedResumeAsync(connection, open, request, observer, false, token),
            interaction, cancellationToken,
            token => _executor.ReceiveTrustedResumeAsync(connection, open, request, SilentInteraction.Instance, true, token));

    public Task<DesktopTransferResult> SendHostedAsync(
        TlsSocketConnection connection,
        DesktopSendRequest request,
        IDesktopTransferInteraction interaction,
        CancellationToken cancellationToken = default) =>
        RunAsync(
            DesktopTransferDirection.Send,
            "Connecting device",
            (observer, token) => _executor.SendHostedAsync(connection, request, observer, token),
            interaction,
            cancellationToken);

    private async Task<DesktopTransferResult> RunAsync(
        DesktopTransferDirection direction,
        string peerName,
        Func<IDesktopTransferInteraction, CancellationToken, Task<DesktopTransferResult>> operation,
        IDesktopTransferInteraction interaction,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<DesktopTransferResult>>? busyOperation = null)
    {
        ArgumentNullException.ThrowIfNull(operation);

        if (!await _activeBatch.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            if (busyOperation is not null)
                return await Task.Run(() => busyOperation(cancellationToken), CancellationToken.None).ConfigureAwait(false);
            return DesktopTransferResult.Failed(
                "Glide is busy with another transfer. Wait for it to finish or cancel it before starting a new one.",
                TransferErrorCategory.Protocol);
        }

        using var linkedCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var stopFlag = new StrongBox<bool>(false);
        lock (_gate)
        {
            _activeCancellation = linkedCancellation;
            _activeStopForResume = stopFlag;
            Volatile.Write(ref _activeCancelRequestedTimestamp, 0);
            Volatile.Write(ref _activeCancelUiUpdatedTimestamp, 0);
        }

        Guid runId = Guid.NewGuid();
        var observer = new RuntimeInteraction(this, interaction, direction, peerName, runId);
        SetSnapshot(new DesktopTransferSnapshot(
            DesktopTransferPhase.Preparing,
            direction,
            peerName,
            "Connecting…", RunId: runId));

        try
        {
            Task<DesktopTransferResult> operationTask = Task.Run(
                async () =>
                {
                    using var _ = DesktopStopForResumeContext.Enter(stopFlag);
                    return await operation(observer, linkedCancellation.Token).ConfigureAwait(false);
                },
                CancellationToken.None);
            lock (_gate)
            {
                _activeTransferTask = operationTask;
            }
            DesktopTransferResult result = await operationTask.ConfigureAwait(false);
            observer.MarkCompleted();
            if (result.Success)
            {
                TimeSpan activeElapsed = observer.TotalActiveElapsed;
                if (activeElapsed > TimeSpan.Zero)
                {
                    long transferred = observer.SessionTransferredBytes > 0
                        ? observer.SessionTransferredBytes
                        : result.VerifiedBytes;
                    double avgBps = transferred > 0
                        ? transferred / activeElapsed.TotalSeconds
                        : 0;
                    result = result with
                    {
                        ElapsedDuration = activeElapsed,
                        AverageBytesPerSecond = avgBps
                    };
                }
            }
            DesktopTransferPhase phase = result switch
            {
                { Success: true } => DesktopTransferPhase.Completed,
                { Paused: true } => DesktopTransferPhase.Paused,
                { Cancelled: true } => DesktopTransferPhase.Cancelled,
                { Rejected: true, ErrorCategory: TransferErrorCategory.UserRejected } => DesktopTransferPhase.Cancelled,
                _ => DesktopTransferPhase.Failed
            };
            SetSnapshot(new DesktopTransferSnapshot(
                phase,
                direction,
                observer.PeerName,
                result.Message,
                result,
                runId,
                IsResumable: observer.IsResumable || result.Paused,
                ResumableSessionId: result.ResumableSessionId ?? observer.ResumableSessionId));
            if (phase == DesktopTransferPhase.Cancelled && Volatile.Read(ref _activeCancelRequestedTimestamp) > 0)
            {
                Volatile.Write(ref _activeCancelUiUpdatedTimestamp, Stopwatch.GetTimestamp());
            }
            if (!result.Paused)
            {
                NotifyEvent(result.Success ? new TransferEvent.Completed(result) :
                    new TransferEvent.Failed(result.ErrorCategory, result.Message));
            }
            return result;
        }
        catch (OperationCanceledException) when (linkedCancellation.IsCancellationRequested)
        {
            observer.MarkCompleted();
            const string message = "Transfer cancelled.";
            DesktopTransferResult result = DesktopTransferResult.CancelledByUser(message);
            SetSnapshot(new DesktopTransferSnapshot(
                DesktopTransferPhase.Cancelled,
                direction,
                observer.PeerName,
                message, result, runId));
            if (Volatile.Read(ref _activeCancelRequestedTimestamp) > 0)
            {
                Volatile.Write(ref _activeCancelUiUpdatedTimestamp, Stopwatch.GetTimestamp());
            }
            NotifyEvent(new TransferEvent.Failed(result.ErrorCategory, message));
            return result;
        }
        catch (Exception error)
        {
            observer.MarkCompleted();
            DesktopTransferResult result = DesktopTransferResult.Failed(error.Message, DesktopTransferFailures.Classify(error));
            SetSnapshot(new DesktopTransferSnapshot(
                DesktopTransferPhase.Failed, direction, observer.PeerName, result.Message, result, runId));
            NotifyEvent(new TransferEvent.Failed(result.ErrorCategory, result.Message, error));
            return result;
        }
        finally
        {
            observer.MarkCompleted();
            lock (_gate)
            {
                _activeCancellation = null;
                _activeStopForResume = null;
                _activeTransferTask = null;
            }
            _activeBatch.Release();

            long cancelReqTs = Volatile.Read(ref _activeCancelRequestedTimestamp);
            R3DiagnosticReport? engineReport = (_executor as DesktopTransferEngine)?.LastR3DiagnosticReport;
            if (cancelReqTs > 0)
            {
                long releaseTs = Stopwatch.GetTimestamp();
                long uiTs = Volatile.Read(ref _activeCancelUiUpdatedTimestamp);
                if (uiTs <= 0) uiTs = releaseTs;
                double uiMs = Math.Round(Math.Max(0.0, Stopwatch.GetElapsedTime(cancelReqTs, uiTs).TotalMilliseconds), 2);
                double relMs = Math.Round(Math.Max(0.0, Stopwatch.GetElapsedTime(cancelReqTs, releaseTs).TotalMilliseconds), 2);
                LastCancellationTiming = new DesktopCancellationTiming(cancelReqTs, uiTs, releaseTs, uiMs, relMs);
                if (engineReport != null)
                {
                    engineReport = engineReport with
                    {
                        Cancellation = new R3CancellationInfo(
                            CancellationRequested: true,
                            UiCancelLatencyMs: MetricValue<double>.Available(uiMs),
                            ResourceReleaseLatencyMs: MetricValue<double>.Available(relMs))
                    };
                }
            }
            LastR3DiagnosticReport = engineReport;
        }
    }

    private void SetSnapshot(DesktopTransferSnapshot snapshot)
    {
        lock (_gate)
        {
            _snapshot = snapshot;
        }
        SnapshotChanged?.Invoke(this, snapshot);
        EventOccurred?.Invoke(this, new TransferEvent.PhaseChanged(
            snapshot.Phase,
            snapshot.Direction,
            snapshot.PeerName,
            snapshot.Message));
    }

    public void NotifyEvent(TransferEvent @event)
    {
        EventOccurred?.Invoke(this, @event);
    }

    private sealed class RuntimeInteraction : DesktopTransferInteractionBase
    {
        private readonly DesktopTransferRuntime _owner;
        private readonly IDesktopTransferInteraction _inner;
        private readonly DesktopTransferDirection _direction;
        private readonly Guid _runId;
        private readonly object _timingLock = new();
        private readonly DesktopTransferRateCalculator _rate = new();
        private long _lastProgressTimestamp;
        private string? _lastProgressItem;
        private DesktopTransferProgress? _lastProgress;
        private long _lastProgressBytes;
        private long _lastTotalBytes;
        private DesktopTransferPhase _lastPhase = DesktopTransferPhase.Preparing;
        private CancellationTokenSource? _heartbeatCts;
        private int _completed;
        private bool _rateSeeded;
        private const long ProgressIntervalMilliseconds = 200; // <= 5 Hz max
        private const long HeartbeatSilenceMilliseconds = 900;
        public string PeerName { get; private set; }
        public bool IsResumable { get; private set; }
        public string? ResumableSessionId { get; private set; }
        public TimeSpan TotalActiveElapsed
        {
            get
            {
                lock (_timingLock)
                {
                    return _rate.TotalActiveElapsed;
                }
            }
        }
        public long SessionTransferredBytes
        {
            get
            {
                lock (_timingLock)
                {
                    return _rate.SessionTransferredBytes;
                }
            }
        }

        public RuntimeInteraction(DesktopTransferRuntime owner, IDesktopTransferInteraction inner,
            DesktopTransferDirection direction, string peerName, Guid runId)
        {
            _owner = owner;
            _inner = inner;
            _direction = direction;
            PeerName = peerName;
            _runId = runId;
            _rate.Reset();
            _rate.PauseTiming();
        }

        public void MarkCompleted()
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0)
            {
                StopHeartbeat();
                lock (_timingLock)
                {
                    _rate.PauseTiming();
                }
            }
        }

        public override void OnResumableBatchReady(DesktopTransferDirection direction, string originalSessionId)
        {
            if (Volatile.Read(ref _completed) != 0) return;
            IsResumable = true;
            ResumableSessionId = originalSessionId;
            _inner.OnResumableBatchReady(direction, originalSessionId);
            DesktopTransferSnapshot current = _owner.Snapshot;
            if (current.RunId == _runId)
            {
                _owner.SetSnapshot(current with { IsResumable = true, ResumableSessionId = originalSessionId });
            }
        }

        public override async Task<bool> ConfirmRecipientAsync(string peerName, CancellationToken cancellationToken)
        {
            OnPhase(_direction, DesktopTransferPhase.AwaitingConsent);
            // Recipient confirmation only authenticates the peer. The transfer engine reports
            // Transferring after the offer has been accepted and it is ready to send data.
            return await _inner.ConfirmRecipientAsync(peerName, cancellationToken).ConfigureAwait(false);
        }

        public override async Task<bool> ConfirmOfferAsync(DesktopOffer offer, CancellationToken cancellationToken)
        {
            _owner.NotifyEvent(new TransferEvent.OfferReceived(offer));
            OnPhase(_direction, DesktopTransferPhase.AwaitingConsent);
            // The decision must be written to the peer before the engine can enter its data phase.
            return await _inner.ConfirmOfferAsync(offer, cancellationToken).ConfigureAwait(false);
        }

        public override Task<bool> ConfirmPeerEnrollmentAsync(VerifiedDesktopPeerIdentity peer,
            CancellationToken cancellationToken) => _inner.ConfirmPeerEnrollmentAsync(peer, cancellationToken);
        public override void OnInvitationConsumed(DesktopTransferDirection direction) => _inner.OnInvitationConsumed(direction);
        public override void OnPeerIdentified(DesktopTransferDirection direction, string peerName)
        {
            if (Volatile.Read(ref _completed) != 0) return;
            PeerName = peerName;
            _inner.OnPeerIdentified(direction, peerName);
            DesktopTransferSnapshot current = _owner.Snapshot;
            if (current.RunId == _runId) _owner.SetSnapshot(current with { PeerName = peerName });
        }
        public override void OnStatus(DesktopTransferDirection direction, string message)
        {
            if (Volatile.Read(ref _completed) != 0) return;
            _inner.OnStatus(direction, message);
        }
        public override void OnProgress(DesktopTransferProgress progress)
        {
            if (Volatile.Read(ref _completed) != 0) return;

            long now = Stopwatch.GetTimestamp();
            bool shouldEmit;
            lock (_timingLock)
            {
                if (!_rateSeeded)
                {
                    _rate.Reset(progress.TransferredBytes);
                    if (_lastPhase != DesktopTransferPhase.Transferring)
                    {
                        _rate.PauseTiming();
                    }
                    _rateSeeded = true;
                }
                _lastProgress = progress;
                _lastProgressBytes = progress.TransferredBytes;
                _lastTotalBytes = progress.TotalBytes;

                // File streaming must not wait for a UI dispatch on every 64 KiB record or small-file boundary.
                // Enforce 5 Hz cadence while always publishing the first update and the final byte.
                bool isFirst = _lastProgressTimestamp == 0;
                bool isFinal = progress.TransferredBytes >= progress.TotalBytes;
                shouldEmit = isFirst || isFinal ||
                    Stopwatch.GetElapsedTime(_lastProgressTimestamp, now).TotalMilliseconds >= ProgressIntervalMilliseconds;
                if (shouldEmit)
                {
                    _lastProgressTimestamp = now;
                    _lastProgressItem = progress.ItemName;
                }
            }

            if (!shouldEmit)
            {
                return;
            }

            _inner.OnProgress(progress);
            DesktopTransferRateSnapshot rate;
            lock (_timingLock)
            {
                rate = _rate.UpdateSnapshot(progress.TransferredBytes, progress.TotalBytes);
            }
            _owner.NotifyEvent(new TransferEvent.ProgressUpdated(
                progress,
                rate.BytesPerSecond,
                rate.RateText,
                rate.TransferredBytesText,
                rate.EstimatedRemaining,
                rate.RemainingTimeText,
                rate.Elapsed,
                rate.ElapsedTimeText,
                rate.IsStalled));
        }
        public override void OnItemStatus(DesktopTransferDirection direction, string itemName, string status)
        {
            if (Volatile.Read(ref _completed) != 0) return;
            _inner.OnItemStatus(direction, itemName, status);
            _owner.NotifyEvent(new TransferEvent.ItemStatusChanged(direction, itemName, status));
        }
        public override void OnItemStatusBatch(DesktopTransferDirection direction, IReadOnlyList<string> itemNames, string status)
        {
            if (Volatile.Read(ref _completed) != 0 || itemNames.Count == 0) return;
            _inner.OnItemStatusBatch(direction, itemNames, status);
            _owner.NotifyEvent(new TransferEvent.ItemStatusChanged(direction, itemNames[^1], status));
        }
        public override void OnHistory(DesktopHistoryEntry entry) => _inner.OnHistory(entry);
        public override void OnHistoryBatch(IReadOnlyList<DesktopHistoryEntry> entries) => _inner.OnHistoryBatch(entries);
        public override void OnPhase(DesktopTransferDirection direction, DesktopTransferPhase phase)
        {
            if (Volatile.Read(ref _completed) != 0) return;
            bool enteredTransferring = false;
            bool leftTransferring = false;
            lock (_timingLock)
            {
                // Verification and destination commit can take time after the last network byte.
                // Do not fold that pause into active transfer elapsed time or the next file's rate.
                if (phase == DesktopTransferPhase.Transferring && _lastPhase != phase)
                {
                    if (_rateSeeded)
                    {
                        _rate.ResetRateWindow(_lastProgressBytes);
                    }
                    _rate.ResumeTiming();
                    enteredTransferring = true;
                }
                else if (phase != DesktopTransferPhase.Transferring && _lastPhase == DesktopTransferPhase.Transferring)
                {
                    _rate.PauseTiming();
                    leftTransferring = true;
                }
                _lastPhase = phase;
            }
            if (enteredTransferring)
            {
                StartHeartbeat();
            }
            else if (leftTransferring)
            {
                StopHeartbeat();
            }
            _inner.OnPhase(direction, phase);
            string message = phase switch
            {
                DesktopTransferPhase.AwaitingConsent => "Waiting for approval…",
                DesktopTransferPhase.Transferring => "Transferring…",
                DesktopTransferPhase.Verifying => "Verifying files…",
                DesktopTransferPhase.Saving => "Saving files…",
                DesktopTransferPhase.WaitingForConfirmation => "Waiting for receiver confirmation…",
                _ => "Connecting…"
            };
            _owner.SetSnapshot(new DesktopTransferSnapshot(
                phase,
                direction,
                PeerName,
                message,
                RunId: _runId,
                IsResumable: IsResumable,
                ResumableSessionId: ResumableSessionId));
        }

        private void StartHeartbeat()
        {
            if (Volatile.Read(ref _completed) != 0) return;
            CancellationTokenSource nextCts = new();
            CancellationTokenSource? previous;
            lock (_timingLock)
            {
                if (Volatile.Read(ref _completed) != 0 || _lastPhase != DesktopTransferPhase.Transferring)
                {
                    nextCts.Dispose();
                    return;
                }
                previous = _heartbeatCts;
                _heartbeatCts = nextCts;
            }
            previous?.Cancel();
            previous?.Dispose();

            _ = Task.Run(async () =>
            {
                try
                {
                    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                    while (await timer.WaitForNextTickAsync(nextCts.Token).ConfigureAwait(false))
                    {
                        if (Volatile.Read(ref _completed) != 0) break;
                        DesktopTransferProgress? latest;
                        DesktopTransferRateSnapshot? snap = null;
                        lock (_timingLock)
                        {
                            if (_lastPhase != DesktopTransferPhase.Transferring || _lastProgress is null)
                                continue;
                            long now = Stopwatch.GetTimestamp();
                            if (Stopwatch.GetElapsedTime(_lastProgressTimestamp, now).TotalMilliseconds < HeartbeatSilenceMilliseconds)
                                continue;
                            latest = _lastProgress;
                            snap = _rate.EvaluateTick(_lastProgressBytes, _lastTotalBytes);
                            _lastProgressTimestamp = now;
                        }
                        if (latest != null && snap != null)
                        {
                            _owner.NotifyEvent(new TransferEvent.ProgressUpdated(
                                latest,
                                snap.BytesPerSecond,
                                snap.RateText,
                                snap.TransferredBytesText,
                                snap.EstimatedRemaining,
                                snap.RemainingTimeText,
                                snap.Elapsed,
                                snap.ElapsedTimeText,
                                snap.IsStalled));
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch
                {
                    // Never allow heartbeat diagnostics to fault a transfer runtime.
                }
            }, CancellationToken.None);
        }

        private void StopHeartbeat()
        {
            CancellationTokenSource? cts;
            lock (_timingLock)
            {
                cts = _heartbeatCts;
                _heartbeatCts = null;
            }
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
            }
        }
    }

    private sealed class SilentInteraction : DesktopTransferInteractionBase
    {
        public static SilentInteraction Instance { get; } = new();
    }

    public async ValueTask DisposeAsync()
    {
        CancelActiveTransfer();
        Task? runningTask;
        lock (_gate)
        {
            runningTask = _activeTransferTask;
        }

        if (runningTask != null)
        {
            try
            {
                await runningTask.ConfigureAwait(false);
            }
            catch
            {
                // Active transfer observed cancellation and completed cleanup.
            }
        }
    }
}

public enum DesktopTransferPhase
{
    Idle,
    Queued,
    Preparing,
    AwaitingConsent,
    Transferring,
    Paused,
    Interrupted,
    Verifying,
    Saving,
    WaitingForConfirmation,
    Completed,
    Cancelled,
    Failed
}

public sealed record DesktopTransferSnapshot(
    DesktopTransferPhase Phase,
    DesktopTransferDirection? Direction,
    string PeerName,
    string Message,
    DesktopTransferResult? Result = null,
    Guid RunId = default,
    bool IsResumable = false,
    string? ResumableSessionId = null)
{
    public static DesktopTransferSnapshot Idle { get; } =
        new(DesktopTransferPhase.Idle, null, string.Empty, "Ready");

    public bool IsActive => Phase is DesktopTransferPhase.Preparing or
        DesktopTransferPhase.AwaitingConsent or DesktopTransferPhase.Transferring or
        DesktopTransferPhase.Verifying or DesktopTransferPhase.Saving or
        DesktopTransferPhase.WaitingForConfirmation;
}
