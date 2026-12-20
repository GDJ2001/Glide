using Glide.Desktop;
using Glide.Transport.Sockets;

namespace Glide.Tests;

public sealed class DesktopTransferRuntimeTests
{
    [Fact]
    public async Task Runtime_RejectsSecondBatchWhileFirstBatchOwnsTheSlot()
    {
        var executor = new BlockingExecutor();
        await using var runtime = new DesktopTransferRuntime(executor);

        Task<DesktopTransferResult> first = runtime.SendAsync(Request(), new TestInteraction());
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        DesktopTransferResult second = await runtime.SendAsync(Request(), new TestInteraction());

        Assert.False(second.Success);
        Assert.Contains("busy", second.Message, StringComparison.OrdinalIgnoreCase);

        executor.Complete(DesktopTransferResult.Completed("Done", 1, 1));
        Assert.True((await first).Success);
        Assert.Equal(DesktopTransferPhase.Completed, runtime.Snapshot.Phase);
    }

    [Fact]
    public async Task Runtime_CancellationProducesTruthfulTerminalState()
    {
        var executor = new BlockingExecutor();
        await using var runtime = new DesktopTransferRuntime(executor);

        Task<DesktopTransferResult> active = runtime.SendAsync(Request(), new TestInteraction());
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(runtime.CancelActiveTransfer());
        DesktopTransferResult result = await active.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(result.Cancelled);
        Assert.Equal(DesktopTransferPhase.Cancelled, runtime.Snapshot.Phase);
    }

    [Fact]
    public async Task Runtime_WaitsForActualTransferPhaseBeforeReportingDataMovement()
    {
        var executor = new BlockingExecutor();
        await using var runtime = new DesktopTransferRuntime(executor);
        Task<DesktopTransferResult> active = runtime.SendAsync(Request(), new TestInteraction());
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(DesktopTransferPhase.Preparing, runtime.Snapshot.Phase);
        Assert.NotEqual(Guid.Empty, runtime.Snapshot.RunId);
        executor.Interaction!.OnPhase(DesktopTransferDirection.Send, DesktopTransferPhase.AwaitingConsent);
        Assert.Equal(DesktopTransferPhase.AwaitingConsent, runtime.Snapshot.Phase);
        executor.Interaction.OnPhase(DesktopTransferDirection.Send, DesktopTransferPhase.Transferring);
        Assert.Equal(DesktopTransferPhase.Transferring, runtime.Snapshot.Phase);

        executor.Complete(DesktopTransferResult.Completed("Verified", 1, 0));
        Assert.True((await active).Success);
        Assert.Equal(1, runtime.Snapshot.Result!.VerifiedCount);
    }

    [Fact]
    public async Task Runtime_ConsentDoesNotPrematurelyReportTransferring()
    {
        var executor = new BlockingExecutor();
        await using var runtime = new DesktopTransferRuntime(executor);
        Task<DesktopTransferResult> active = runtime.SendAsync(Request(), new ApprovingInteraction());
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(await executor.Interaction!.ConfirmRecipientAsync("Test peer", CancellationToken.None));
        Assert.Equal(DesktopTransferPhase.AwaitingConsent, runtime.Snapshot.Phase);

        var offer = new DesktopOffer("batch", "Test peer", [], 0);
        Assert.True(await executor.Interaction.ConfirmOfferAsync(offer, CancellationToken.None));
        Assert.Equal(DesktopTransferPhase.AwaitingConsent, runtime.Snapshot.Phase);

        executor.Interaction.OnPhase(DesktopTransferDirection.Send, DesktopTransferPhase.Transferring);
        Assert.Equal(DesktopTransferPhase.Transferring, runtime.Snapshot.Phase);
        executor.Complete(DesktopTransferResult.Completed("Verified", 0, 0));
        Assert.True((await active).Success);
    }

    [Fact]
    public async Task Runtime_UnhandledExecutorErrorStillProducesOneTerminalFailure()
    {
        await using var runtime = new DesktopTransferRuntime(new ThrowingExecutor());
        var terminal = new List<DesktopTransferSnapshot>();
        runtime.SnapshotChanged += (_, snapshot) =>
        {
            if (snapshot.Result is not null) terminal.Add(snapshot);
        };

        DesktopTransferResult result = await runtime.SendAsync(Request(), new TestInteraction());

        Assert.False(result.Success);
        Assert.Equal(TransferErrorCategory.Network, result.ErrorCategory);
        Assert.Single(terminal);
        Assert.Equal(result, runtime.Snapshot.Result);
    }

    [Fact]
    public async Task Runtime_CoalescesChunkProgressButKeepsFirstItemChangeAndCompletion()
    {
        var executor = new BlockingExecutor();
        await using var runtime = new DesktopTransferRuntime(executor);
        var updates = new List<TransferEvent.ProgressUpdated>();
        var interaction = new ProgressInteraction();
        runtime.EventOccurred += (_, ev) =>
        {
            if (ev is TransferEvent.ProgressUpdated update) updates.Add(update);
        };

        Task<DesktopTransferResult> active = runtime.SendAsync(Request(), interaction);
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        for (int i = 1; i <= 100; i++)
        {
            executor.Interaction!.OnProgress(new DesktopTransferProgress(
                DesktopTransferDirection.Send, "Peer", "first.bin", i * 64_000, 10_000_000));
        }
        executor.Interaction!.OnProgress(new DesktopTransferProgress(
            DesktopTransferDirection.Send, "Peer", "second.bin", 7_000_000, 10_000_000));
        executor.Interaction.OnProgress(new DesktopTransferProgress(
            DesktopTransferDirection.Send, "Peer", "second.bin", 10_000_000, 10_000_000));

        Assert.InRange(updates.Count, 2, 10);
        Assert.Equal(updates.Count, interaction.ProgressCount);
        Assert.Equal("first.bin", updates[0].Progress.ItemName);
        Assert.Contains(updates, update => update.Progress.ItemName == "second.bin");
        Assert.Equal(10_000_000, updates[^1].Progress.TransferredBytes);

        executor.Complete(DesktopTransferResult.Completed("Done", 2, 10_000_000));
        Assert.True((await active).Success);
    }

    [Fact]
    public async Task Runtime_ThrottlesRapidSmallFileItemChangesToFiveHzCadence()
    {
        var executor = new BlockingExecutor();
        await using var runtime = new DesktopTransferRuntime(executor);
        var updates = new List<TransferEvent.ProgressUpdated>();
        var interaction = new ProgressInteraction();
        runtime.EventOccurred += (_, ev) =>
        {
            if (ev is TransferEvent.ProgressUpdated update) updates.Add(update);
        };

        Task<DesktopTransferResult> active = runtime.SendAsync(Request(), interaction);
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        for (int i = 1; i <= 500; i++)
        {
            executor.Interaction!.OnProgress(new DesktopTransferProgress(
                DesktopTransferDirection.Send, "Peer", $"tiny_{i}.txt", i * 100, 50_000, i, 500));
        }

        Assert.InRange(updates.Count, 2, 5);
        Assert.Equal(updates.Count, interaction.ProgressCount);
        Assert.Equal("tiny_1.txt", updates[0].Progress.ItemName);
        Assert.Equal(50_000, updates[^1].Progress.TransferredBytes);

        executor.Complete(DesktopTransferResult.Completed("Done", 500, 50_000));
        Assert.True((await active).Success);
    }

    [Fact]
    public async Task Runtime_StopActiveTransferForResume_EntersPausedWithoutFailureEvent_AndClearsCleanly()
    {
        var executor = new BlockingExecutor(pauseOnStop: true);
        await using var runtime = new DesktopTransferRuntime(executor);
        var events = new List<TransferEvent>();
        runtime.EventOccurred += (_, ev) => events.Add(ev);

        Task<DesktopTransferResult> active = runtime.SendAsync(Request(), new TestInteraction());
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        executor.Interaction!.OnPhase(DesktopTransferDirection.Send, DesktopTransferPhase.Transferring);
        executor.Interaction.OnResumableBatchReady(DesktopTransferDirection.Send, "sess-123");

        Assert.True(runtime.StopActiveTransferForResume());
        DesktopTransferResult result = await active.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(result.Paused);
        Assert.False(result.Cancelled);
        Assert.Equal("sess-123", result.ResumableSessionId);
        Assert.Equal(DesktopTransferPhase.Paused, runtime.Snapshot.Phase);
        Assert.True(runtime.Snapshot.IsResumable);
        Assert.DoesNotContain(events, ev => ev is TransferEvent.Failed);

        runtime.ClearPausedState("Transfer cancelled.");
        Assert.Equal(DesktopTransferPhase.Cancelled, runtime.Snapshot.Phase);
    }

    [Fact]
    public void RateCalculator_SeededWithResumedOffset_DoesNotSpikeInitialSpeed()
    {
        var calculator = new Glide.Desktop.Services.DesktopTransferRateCalculator();
        calculator.Reset(1_900_000_000L);
        var (bps, rateText, _) = calculator.Update(1_900_000_000L, 5_000_000_000L);
        Assert.Equal(0, bps);
        Assert.Equal("0 B/s", rateText);
    }

    [Fact]
    public void RateCalculator_ComputesWarmupEtaActiveElapsedAndSilentStall()
    {
        var fakeTime = new TestTimeProvider();
        var calculator = new Glide.Desktop.Services.DesktopTransferRateCalculator(fakeTime);
        const long totalBytes = 1_000_000_000L; // 1 GB
        calculator.Reset(0L);

        // Initial warmup (< 500 ms and < 2 samples): reports Estimating…
        fakeTime.Advance(TimeSpan.FromMilliseconds(200));
        var warmupSnap = calculator.UpdateSnapshot(20_000_000L, totalBytes);
        Assert.Equal("100.0 MB/s", warmupSnap.RateText);
        Assert.Equal("Estimating…", warmupSnap.RemainingTimeText);
        Assert.Null(warmupSnap.EstimatedRemaining);
        Assert.False(warmupSnap.IsStalled);

        // Second valid sample crosses warmup -> ETA reported (~9s..10s left)
        fakeTime.Advance(TimeSpan.FromMilliseconds(800));
        var activeSnap = calculator.UpdateSnapshot(100_000_000L, totalBytes);
        Assert.Equal("1s", activeSnap.ElapsedTimeText);
        Assert.NotNull(activeSnap.EstimatedRemaining);
        Assert.EndsWith("s left", activeSnap.RemainingTimeText);

        // Pause timing for 20s consent/verify pause: active elapsed must NOT grow
        calculator.PauseTiming();
        fakeTime.Advance(TimeSpan.FromSeconds(20));
        calculator.ResumeTiming();
        Assert.True(calculator.TotalActiveElapsed < TimeSpan.FromSeconds(2));

        // Silent-stream 2.1s stall detected on heartbeat tick
        fakeTime.Advance(TimeSpan.FromMilliseconds(2100));
        var stalledSnap = calculator.EvaluateTick(100_000_000L, totalBytes);
        Assert.True(stalledSnap.IsStalled);
        Assert.Equal("Stalled", stalledSnap.RateText);
        Assert.Equal("—", stalledSnap.RemainingTimeText);
        Assert.Equal("3s", stalledSnap.ElapsedTimeText);
    }

    [Fact]
    public async Task Runtime_AttachesElapsedDurationAndAverageSpeed_OnSuccess()
    {
        var executor = new TimedCompletionExecutor();
        await using var runtime = new DesktopTransferRuntime(executor);
        var events = new List<TransferEvent>();
        runtime.EventOccurred += (_, ev) => { lock (events) events.Add(ev); };

        DesktopTransferResult result = await runtime.SendAsync(Request(), new TestInteraction());

        Assert.True(result.Success);
        Assert.NotNull(result.ElapsedDuration);
        Assert.True(result.ElapsedDuration!.Value > TimeSpan.Zero);
        Assert.True(result.AverageBytesPerSecond > 0);
        Assert.Contains(events, ev => ev is TransferEvent.ProgressUpdated p && !string.IsNullOrEmpty(p.RemainingTimeText));
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        private long _ticks = TimeSpan.FromSeconds(100).Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }

    private sealed class TimedCompletionExecutor : IDesktopTransferExecutor
    {
        public async Task<DesktopTransferResult> SendAsync(
            DesktopSendRequest request,
            IDesktopTransferInteraction interaction,
            CancellationToken cancellationToken = default)
        {
            interaction.OnPhase(DesktopTransferDirection.Send, DesktopTransferPhase.Transferring);
            interaction.OnProgress(new DesktopTransferProgress(DesktopTransferDirection.Send, "Peer", "test.bin", 0, 2_000_000));
            await Task.Delay(200, cancellationToken);
            interaction.OnProgress(new DesktopTransferProgress(DesktopTransferDirection.Send, "Peer", "test.bin", 500_000, 2_000_000));
            await Task.Delay(350, cancellationToken);
            interaction.OnProgress(new DesktopTransferProgress(DesktopTransferDirection.Send, "Peer", "test.bin", 2_000_000, 2_000_000));
            return DesktopTransferResult.Completed("Transfer complete.", 1, 2_000_000);
        }

        public Task<DesktopTransferResult> ReceiveAsync(
            TlsSocketConnection connection,
            DesktopReceiveRequest request,
            IDesktopTransferInteraction interaction,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static DesktopSendRequest Request() =>
        new("unused", 1, []);

    private sealed class BlockingExecutor(bool pauseOnStop = false) : IDesktopTransferExecutor
    {
        private readonly TaskCompletionSource<DesktopTransferResult> _completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Started { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        public IDesktopTransferInteraction? Interaction { get; private set; }

        public async Task<DesktopTransferResult> SendAsync(
            DesktopSendRequest request,
            IDesktopTransferInteraction interaction,
            CancellationToken cancellationToken = default)
        {
            Interaction = interaction;
            Started.TrySetResult(true);
            try
            {
                return await _completion.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (pauseOnStop)
            {
                return DesktopTransferResult.PausedForResume("Transfer paused.", "sess-123", 1, 256);
            }
        }

        public Task<DesktopTransferResult> ReceiveAsync(
            TlsSocketConnection connection,
            DesktopReceiveRequest request,
            IDesktopTransferInteraction interaction,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DesktopTransferResult> ReceiveFromInvitationAsync(
            DesktopReceiveRequest request,
            IDesktopTransferInteraction interaction,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void Complete(DesktopTransferResult result) =>
            _completion.TrySetResult(result);
    }

    private sealed class ThrowingExecutor : IDesktopTransferExecutor
    {
        public Task<DesktopTransferResult> SendAsync(DesktopSendRequest request,
            IDesktopTransferInteraction interaction, CancellationToken cancellationToken = default) =>
            throw new System.Net.Sockets.SocketException();
        public Task<DesktopTransferResult> ReceiveAsync(TlsSocketConnection connection,
            DesktopReceiveRequest request, IDesktopTransferInteraction interaction,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class TestInteraction : DesktopTransferInteractionBase
    {
    }

    private sealed class ApprovingInteraction : DesktopTransferInteractionBase
    {
        public override Task<bool> ConfirmRecipientAsync(string peerName, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public override Task<bool> ConfirmOfferAsync(DesktopOffer offer, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class ProgressInteraction : DesktopTransferInteractionBase
    {
        public int ProgressCount { get; private set; }
        public override void OnProgress(DesktopTransferProgress progress) => ProgressCount++;
    }
}
