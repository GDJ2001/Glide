using Glide.Desktop;

namespace Glide.Tests;

public sealed class DesktopTransferPresentationTests
{
    [Fact]
    public void QRTransfer_OpensActivityAfterApprovalOnlyOnce_AndKeepsFastResult()
    {
        var state = new DesktopTransferPresentation();
        Guid run = Guid.NewGuid();
        Assert.False(state.ApplySnapshot(new(DesktopTransferPhase.Preparing,
            DesktopTransferDirection.Send, "Phone", "Connecting", RunId: run)));
        Assert.False(state.ApplySnapshot(new(DesktopTransferPhase.AwaitingConsent,
            DesktopTransferDirection.Send, "Phone", "Approval", RunId: run)));
        Assert.True(state.ApplySnapshot(new(DesktopTransferPhase.Transferring,
            DesktopTransferDirection.Send, "Phone", "Sending", RunId: run)));
        Assert.False(state.ApplySnapshot(new(DesktopTransferPhase.Verifying,
            DesktopTransferDirection.Send, "Phone", "Checking", RunId: run)));
        Assert.False(state.ApplySnapshot(new(DesktopTransferPhase.Completed,
            DesktopTransferDirection.Send, "Phone", "Done",
            DesktopTransferResult.Completed("Done", 1, 0), run)));
        Assert.True(state.HasResult);
        Assert.Equal("Transfer complete", state.Title);
        Assert.Equal(100, state.Progress);
    }

    [Fact]
    public void FailedSend_RemainsInSession_WhenASecondAuthenticatedAttemptStarts()
    {
        var state = new DesktopTransferPresentation();
        Guid first = Guid.NewGuid();
        state.ApplySnapshot(new(DesktopTransferPhase.Failed, DesktopTransferDirection.Send,
            "Desktop", "Peer lost", DesktopTransferResult.Failed("Peer lost", TransferErrorCategory.Network), first));
        Assert.True(state.CanRetry);
        Assert.True(state.ApplySnapshot(new(DesktopTransferPhase.Preparing,
            DesktopTransferDirection.Send, "Desktop", "Connecting", RunId: Guid.NewGuid()),
            navigateOnPreparation: true));
        Assert.True(state.HasPreviousResults);
        Assert.Equal("Transfer failed", state.PreviousResults[0].Title);
    }

    [Fact]
    public void AuthenticationRejection_IsShownAsFailure_NotUserDecline()
    {
        var state = new DesktopTransferPresentation();
        state.ApplySnapshot(new(DesktopTransferPhase.Failed, DesktopTransferDirection.Send,
            "Laptop", "Identity changed",
            DesktopTransferResult.RejectedByPeer("Identity changed", TransferErrorCategory.Security),
            Guid.NewGuid()));
        Assert.True(state.IsFailure);
        Assert.Equal("Transfer failed", state.Title);
        Assert.False(state.CanRetry);
    }

    [Fact]
    public void VerifiedReceive_ExposesItsDestinationFolder()
    {
        var state = new DesktopTransferPresentation();
        string path = Path.Combine(Path.GetTempPath(), "glide-test", "received.txt");
        Guid run = Guid.NewGuid();
        state.ApplySnapshot(new(DesktopTransferPhase.Transferring,
            DesktopTransferDirection.Receive, "Laptop", "Receiving", RunId: run));
        state.RecordVerifiedFile(new DesktopHistoryEntry(DesktopTransferDirection.Receive,
            "received.txt", 4, path, "Laptop", DateTimeOffset.UtcNow));
        state.ApplySnapshot(new(DesktopTransferPhase.Completed,
            DesktopTransferDirection.Receive, "Laptop", "Done",
            DesktopTransferResult.Completed("Done", 1, 4), run));
        Assert.True(state.CanOpenFolder);
        Assert.Equal(Path.GetDirectoryName(path), state.ReceivedFolder);
    }

    [Fact]
    public void Verification_HidesTheLastNetworkRate()
    {
        var state = new DesktopTransferPresentation();
        Guid run = Guid.NewGuid();
        state.ApplySnapshot(new(DesktopTransferPhase.Transferring,
            DesktopTransferDirection.Send, "Desktop", "Sending", RunId: run));
        state.ApplyEvent(new TransferEvent.ProgressUpdated(
            new DesktopTransferProgress(DesktopTransferDirection.Send, "Desktop", "large.bin", 100, 200),
            100, "100 B/s", "100 B / 200 B"));
        Assert.Equal("100 B/s", state.RateText);

        state.ApplySnapshot(new(DesktopTransferPhase.Verifying,
            DesktopTransferDirection.Send, "Desktop", "Checking", RunId: run));

        Assert.Equal("Verifying files…", state.PhaseText);
        Assert.Equal("", state.RateText);
    }

    [Fact]
    public void PausedState_StaysVisibleInTransferCardAndFormatsMultiFileItem()
    {
        var state = new DesktopTransferPresentation();
        Guid run = Guid.NewGuid();
        state.ApplySnapshot(new(DesktopTransferPhase.Transferring,
            DesktopTransferDirection.Send, "Ubuntu VM", "Sending", RunId: run, IsResumable: true, ResumableSessionId: "sess-1"));
        state.ApplyEvent(new TransferEvent.ProgressUpdated(
            new DesktopTransferProgress(DesktopTransferDirection.Send, "Ubuntu VM", "clip2.bin", 512, 1024, ItemIndex: 2, ItemCount: 3),
            512, "4.0 MB/s", "512 B / 1.0 KB"));

        Assert.True(state.IsActive);
        Assert.True(state.IsActiveOrPaused);
        Assert.Equal("sess-1", state.ActiveOrPausedSessionId);
        Assert.True(state.CanStop);
        Assert.True(state.ShowStopResumeButton);
        Assert.Equal("Stop transfer", state.StopResumeTooltip);
        Assert.Equal("File 2 of 3 · clip2.bin", state.CurrentFile);

        state.ApplySnapshot(new(DesktopTransferPhase.WaitingForConfirmation,
            DesktopTransferDirection.Send, "Ubuntu VM", "Confirming", RunId: run, IsResumable: true, ResumableSessionId: "sess-1"));
        Assert.Equal("sess-1", state.ActiveOrPausedSessionId);
        Assert.False(state.CanStop);

        state.ApplySnapshot(new(DesktopTransferPhase.Paused,
            DesktopTransferDirection.Send, "Ubuntu VM", "Transfer paused.",
            DesktopTransferResult.PausedForResume("Transfer paused.", "sess-1", verifiedCount: 1, verifiedBytes: 256),
            RunId: run, IsResumable: true, ResumableSessionId: "sess-1"));

        Assert.False(state.IsActive);
        Assert.True(state.IsPaused);
        Assert.True(state.IsActiveOrPaused);
        Assert.Equal("sess-1", state.ActiveOrPausedSessionId);
        Assert.True(state.HasTransfer);
        Assert.False(state.HasResult);
        Assert.True(state.CanResume);
        Assert.True(state.ShowStopResumeButton);
        Assert.Equal("Resume transfer", state.StopResumeTooltip);
        Assert.Equal("Paused · 1 of 3 files verified", state.PhaseText);
        Assert.Equal("", state.RateText);

        state.ApplySnapshot(new(DesktopTransferPhase.Completed,
            DesktopTransferDirection.Send, "Ubuntu VM", "Complete.",
            DesktopTransferResult.Completed("Complete.", 3, 1024),
            RunId: run, ResumableSessionId: "sess-1"));
        Assert.Null(state.ActiveOrPausedSessionId);
    }

    [Fact]
    public void TimingProperties_TrackEtaElapsedStallAndCompletionSummary()
    {
        var state = new DesktopTransferPresentation();
        Guid run = Guid.NewGuid();
        state.ApplySnapshot(new(DesktopTransferPhase.Transferring,
            DesktopTransferDirection.Send, "Workstation", "Sending", RunId: run));

        state.ApplyEvent(new TransferEvent.ProgressUpdated(
            new DesktopTransferProgress(DesktopTransferDirection.Send, "Workstation", "archive.tar", 2_500_000_000L, 5_000_000_000L),
            100_000_000.0,
            "100.0 MB/s",
            "2.5 GB / 5.0 GB",
            TimeSpan.FromSeconds(25),
            "~25s left",
            TimeSpan.FromSeconds(25),
            "25s",
            IsStalled: false));

        Assert.Equal("~25s left", state.RemainingTimeText);
        Assert.Equal("25s", state.ElapsedTimeText);
        Assert.Equal("Transferring… · Elapsed 25s", state.PhaseWithElapsedText);
        Assert.Equal("100.0 MB/s · ~25s left", state.RateAndEtaText);
        Assert.True(state.HasRemainingTime);
        Assert.True(state.HasRateAndEta);
        Assert.False(state.IsStalled);

        // Stalled tick transitions both rate and ETA indicator cleanly.
        state.ApplyEvent(new TransferEvent.ProgressUpdated(
            new DesktopTransferProgress(DesktopTransferDirection.Send, "Workstation", "archive.tar", 2_500_000_000L, 5_000_000_000L),
            0.0,
            "Stalled",
            "2.5 GB / 5.0 GB",
            null,
            "—",
            TimeSpan.FromSeconds(27),
            "27s",
            IsStalled: true));

        Assert.True(state.IsStalled);
        Assert.Equal("Stalled", state.RateText);
        Assert.Equal("—", state.RemainingTimeText);
        Assert.Equal("Stalled", state.RateAndEtaText);

        // Verifying hides live transfer rate/ETA while preserving completion timing summary.
        state.ApplySnapshot(new(DesktopTransferPhase.Verifying,
            DesktopTransferDirection.Send, "Workstation", "Verifying", RunId: run));
        Assert.Equal("", state.RateText);
        Assert.Equal("", state.RemainingTimeText);
        Assert.False(state.HasRateAndEta);

        state.ApplySnapshot(new(DesktopTransferPhase.Completed,
            DesktopTransferDirection.Send,
            "Workstation",
            "Transfer complete.",
            new DesktopTransferResult(
                Success: true,
                Rejected: false,
                Cancelled: false,
                Message: "Transfer complete.",
                VerifiedCount: 1,
                VerifiedBytes: 5_000_000_000L,
                ElapsedDuration: TimeSpan.FromSeconds(46),
                AverageBytesPerSecond: 108_700_000.0),
            RunId: run));

        Assert.Equal("1 file(s) verified · 5 GB · 46s (108.7 MB/s avg)", state.ResultSummary);
    }
}
