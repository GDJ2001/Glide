using System.Collections.ObjectModel;
using System.IO;
using Glide.Core.Models;
using Glide.Core.Pairing;
using Glide.Core.Storage;
using Glide.Desktop;
using Glide.Desktop.Services;
using Glide.Transport.Discovery;
using Glide.Transport.Sockets;
using Glide.Windows.UI.Common;

namespace Glide.Windows.UI.ViewModels;

public partial class MainViewModel
{
    private readonly DesktopResumeStore _resumeStore = new();
    private bool _isStartingResume;
    private string? _startingResumeSessionId;
    private readonly string _backgroundResumePresenceId = LanDiscoveryConstants.GeneratePresenceId();
    public ObservableCollection<DesktopResumeEntry> ResumeEntries { get; } = new();
    public RelayCommand ResumeInterruptedTransferCommand { get; }
    public RelayCommand DiscardInterruptedTransferCommand { get; }
    public bool HasResumeEntries => ResumeEntries.Count != 0;

    private DesktopReceiveRequest ResumeLocalRequest() => new(
        new QuarantineStagingStore(destinationRoot: ReceiveDirectory), LocalDeviceName: Environment.MachineName,
        TrustManager: _trustManager, ResumeStore: _resumeStore);

    private void RemoveResumeEntryImmediate(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return;
        for (int i = ResumeEntries.Count - 1; i >= 0; i--)
        {
            if (string.Equals(ResumeEntries[i].Batch.Manifest.SessionId, sessionId, StringComparison.Ordinal))
            {
                ResumeEntries.RemoveAt(i);
            }
        }
        OnPropertyChanged(nameof(HasResumeEntries));
    }

    private async Task RefreshResumeEntriesAsync()
    {
        try
        {
            var entries = await Task.Run(() => DesktopResumeEntry.LoadAsync(_resumeStore, _trustManager));
            RunOnUi(() =>
            {
                string? activeOrPausedSession = Transfer.ActiveOrPausedSessionId;
                string? startingSession = _startingResumeSessionId;
                ResumeEntries.Clear();
                foreach (var entry in entries)
                {
                    string entrySessionId = entry.Batch.Manifest.SessionId;
                    if ((activeOrPausedSession != null &&
                         string.Equals(entrySessionId, activeOrPausedSession, StringComparison.Ordinal)) ||
                        (startingSession != null &&
                         string.Equals(entrySessionId, startingSession, StringComparison.Ordinal)))
                    {
                        continue;
                    }
                    ResumeEntries.Add(entry);
                }
                OnPropertyChanged(nameof(HasResumeEntries));
                EnsureTrustedResumeListener();
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private bool HasRetainedResumeWork => Transfer.IsPaused || ResumeEntries.Count > 0;

    private void EnsureTrustedResumeListener()
    {
        if (!HasRetainedResumeWork || _trustManager == null || TrustedDeviceCount <= 0)
        {
            return;
        }
        try
        {
            bool started = false;
            if (_listener == null)
            {
                try { _listener = new TlsSocketListener(ListenerPortPreference); }
                catch { _listener = new TlsSocketListener(0); }
                ListeningPort = _listener.BoundPort;
                started = true;
            }
            if (started)
            {
                _ = Task.Run(RunListenerLoopAsync);
            }
            if (!IsListening && ListeningPort > 0)
            {
                _mdnsService.StartAdvertising(
                    deviceName: Environment.MachineName,
                    port: ListeningPort,
                    presenceId: _pairing.ActiveWindowPresenceId ?? _backgroundResumePresenceId,
                    pairReady: _pairing.IsReadyWindowActive,
                    trustedReconnectSupported: true);
            }
        }
        catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
        {
            // Ignore transient socket bind/advertise errors when offline
        }
    }

    private async Task UseResumeEntryAsync(object? parameter, bool discard)
    {
        if (parameter is not DesktopResumeEntry entry || _transferRuntime.IsBusy) return;
        try
        {
            if (discard)
                await _resumeStore.PurgeOriginalSessionAsync(new SessionId(entry.Batch.Manifest.SessionId));
            else
                await ResumeAcceptedBatchAsync(entry.Batch);
            await RefreshResumeEntriesAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            StatusMessage = "Could not open the retained transfer.";
        }
    }

    private async Task ResumeBatchBySessionIdAsync(string sessionId)
    {
        if (_isStartingResume || _transferRuntime.IsBusy) return;
        try
        {
            var batches = await Task.Run(() => _resumeStore.ListAcceptedBatchesAsync());
            var match = batches.FirstOrDefault(batch =>
                string.Equals(batch.Manifest.SessionId, sessionId, StringComparison.Ordinal));
            if (match == null)
            {
                _transferRuntime.ClearPausedState("The paused transfer is no longer available.");
                await RefreshResumeEntriesAsync();
                return;
            }
            await ResumeAcceptedBatchAsync(match);
            await RefreshResumeEntriesAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            StatusMessage = "Could not resume the transfer.";
        }
    }

    private async Task ResumeAcceptedBatchAsync(DesktopAcceptedResumeBatch batch)
    {
        if (_isStartingResume || _transferRuntime.IsBusy) return;
        if (_trustManager?.GetTrustedPeer(batch.PeerFingerprintHex) is not { } peer)
        {
            StatusMessage = "The paired device is no longer trusted.";
            return;
        }
        _isStartingResume = true;
        _startingResumeSessionId = batch.Manifest.SessionId;
        try
        {
            RunOnUi(() => RemoveResumeEntryImmediate(batch.Manifest.SessionId));
            CurrentTab = "Activity";
            StatusMessage = $"Reconnecting to {peer.DisplayName}…";
            _mdnsService.Start(enableBrowsing: true);
            IReadOnlyList<TrustedEndpointCandidate> candidates =
                await TrustedEndpointResolver.ResolveCandidatesFastAsync(
                    _mdnsService,
                    peer,
                    maxWaitMs: 750);
            var result = await _transferRuntime.ResumeTrustedAsync(new DesktopResumeRequest(batch,
                ResumeLocalRequest(), candidates), this);
            StatusMessage = result.Message;
        }
        finally
        {
            _startingResumeSessionId = null;
            _isStartingResume = false;
        }
    }

    private async Task CancelPausedTransferAsync(string sessionId)
    {
        try
        {
            if (IdentifierValidation.IsValidUuidV4(sessionId))
                await _resumeStore.PurgeOriginalSessionAsync(new SessionId(sessionId));
            _transferRuntime.ClearPausedState();
            StatusMessage = "Transfer cancelled.";
            await RefreshResumeEntriesAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StatusMessage = "Could not cancel the paused transfer.";
        }
    }

    private async Task HandleResumeConnectionAsync(TlsSocketConnection connection, Profile2Message.SessionOpen open,
        CancellationToken cancellationToken)
    {
        _startingResumeSessionId = open.OriginalSessionId;
        RunOnUi(() => RemoveResumeEntryImmediate(open.OriginalSessionId));
        try
        {
            await using (connection.ConfigureAwait(false))
            {
                var result = await _transferRuntime.ReceiveTrustedResumeAsync(connection, open, ResumeLocalRequest(),
                    this, cancellationToken);
                RunOnUi(() => StatusMessage = result.Message);
            }
        }
        finally
        {
            _startingResumeSessionId = null;
            await RefreshResumeEntriesAsync();
        }
    }

    private async Task RemoveResumeAuthorityAsync(string fingerprint)
    {
        try
        {
            await _resumeStore.PurgePeerAsync(fingerprint);
            await RefreshResumeEntriesAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
