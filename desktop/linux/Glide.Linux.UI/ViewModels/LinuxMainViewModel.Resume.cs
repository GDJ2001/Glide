using System.Collections.ObjectModel;
using Glide.Core.Models;
using Glide.Core.Pairing;
using Glide.Core.Storage;
using Glide.Desktop;
using Glide.Desktop.Services;
using Glide.Transport.Sockets;

namespace Glide.Linux.UI.ViewModels;

public sealed partial class LinuxMainViewModel
{
    private readonly DesktopResumeStore _resumeStore = new();
    private bool _isStartingResume;
    private string? _startingResumeSessionId;
    private readonly string _backgroundResumePresenceId = Glide.Transport.Discovery.LanDiscoveryConstants.GeneratePresenceId();
    public ObservableCollection<DesktopResumeEntry> ResumeEntries { get; } = new();
    public AsyncRelayCommand ResumeInterruptedTransferCommand { get; }
    public AsyncRelayCommand DiscardInterruptedTransferCommand { get; }
    public bool HasResumeEntries => ResumeEntries.Count != 0;

    private DesktopReceiveRequest ResumeLocalRequest() => new(
        new QuarantineStagingStore(destinationRoot: DownloadDirectory), LocalDeviceName: DeviceName,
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

    private bool HasRetainedResumeWork => Transfer.IsPaused || ResumeEntries.Count > 0;

    private async Task RefreshResumeEntriesAsync()
    {
        try
        {
            var entries = await Task.Run(() => DesktopResumeEntry.LoadAsync(_resumeStore, _trustManager));
            OnUi(() =>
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

    private void EnsureTrustedResumeListener()
    {
        if (!HasRetainedResumeWork || _trustManager == null || TrustedPeers.Count <= 0)
        {
            return;
        }
        try
        {
            if (_listenerSupervisor.Listener == null)
            {
                if (OperatingSystem.IsLinux()) _listenerOwner = DesktopListenerOwnership.AcquireLinux();
                _listenerSupervisor.Start(ListeningPort);
                OnPropertyChanged(nameof(BoundListeningPort));
                OnPropertyChanged(nameof(ReceivingStatusDetail));
                _listenerSupervisor.StartListenerLoop(
                    HandleIncomingConnectionAsync, _lifetimeCts.Token,
                    HandleProfile2ConnectionAsync);
            }
            if (!IsListening && BoundListeningPort > 0 && IsNetworkReady)
            {
                _mdnsDiscovery.StartAdvertising(
                    DeviceName,
                    BoundListeningPort,
                    _pairing.ActiveWindowPresenceId ?? _backgroundResumePresenceId,
                    pairReady: _pairing.IsReadyWindowActive,
                    trustedReconnectSupported: true);
            }
        }
        catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task UseResumeEntryAsync(object? parameter, bool discard)
    {
        if (parameter is not DesktopResumeEntry entry || _runtime.IsBusy) return;
        try
        {
            if (discard)
                await _resumeStore.PurgeOriginalSessionAsync(new SessionId(entry.Batch.Manifest.SessionId), _lifetimeCts.Token);
            else
                await ResumeAcceptedBatchAsync(entry.Batch);
            await RefreshResumeEntriesAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            StatusMessage = "Could not open the retained transfer.";
        }
    }

    private async Task ResumeBatchBySessionIdAsync(string sessionId)
    {
        if (_isStartingResume || _runtime.IsBusy) return;
        try
        {
            var batches = await Task.Run(() => _resumeStore.ListAcceptedBatchesAsync(_lifetimeCts.Token));
            var match = batches.FirstOrDefault(batch =>
                string.Equals(batch.Manifest.SessionId, sessionId, StringComparison.Ordinal));
            if (match == null)
            {
                _runtime.ClearPausedState("The paused transfer is no longer available.");
                await RefreshResumeEntriesAsync();
                return;
            }
            await ResumeAcceptedBatchAsync(match);
            await RefreshResumeEntriesAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            StatusMessage = "Could not resume the transfer.";
        }
    }

    private async Task ResumeAcceptedBatchAsync(DesktopAcceptedResumeBatch batch)
    {
        if (_isStartingResume || _runtime.IsBusy) return;
        if (_trustManager?.GetTrustedPeer(batch.PeerFingerprintHex) is not { } peer)
        {
            StatusMessage = "The paired device is no longer trusted.";
            return;
        }
        _isStartingResume = true;
        _startingResumeSessionId = batch.Manifest.SessionId;
        try
        {
            OnUi(() => RemoveResumeEntryImmediate(batch.Manifest.SessionId));
            ActivePage = LinuxPage.Activity;
            StatusMessage = $"Reconnecting to {peer.DisplayName}…";
            _mdnsDiscovery.Start(enableBrowsing: true);
            IReadOnlyList<TrustedEndpointCandidate> candidates =
                await TrustedEndpointResolver.ResolveCandidatesFastAsync(
                    _mdnsDiscovery,
                    peer,
                    maxWaitMs: 750,
                    cancellationToken: _lifetimeCts.Token);
            var result = await _runtime.ResumeTrustedAsync(new DesktopResumeRequest(batch,
                ResumeLocalRequest(), candidates), this, _lifetimeCts.Token);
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
                await _resumeStore.PurgeOriginalSessionAsync(new SessionId(sessionId), _lifetimeCts.Token);
            _runtime.ClearPausedState();
            StatusMessage = "Transfer cancelled.";
            await RefreshResumeEntriesAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StatusMessage = "Could not cancel the paused transfer.";
        }
    }

    private async Task HandleResumeConnectionAsync(TlsSocketConnection connection, Profile2Message.SessionOpen open,
        CancellationToken cancellationToken)
    {
        _startingResumeSessionId = open.OriginalSessionId;
        OnUi(() => RemoveResumeEntryImmediate(open.OriginalSessionId));
        try
        {
            await using (connection.ConfigureAwait(false))
            {
                var result = await _runtime.ReceiveTrustedResumeAsync(connection, open, ResumeLocalRequest(), this, cancellationToken);
                OnUi(() => StatusMessage = result.Message);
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
