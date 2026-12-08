using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Glide.Desktop.Services;

namespace Glide.Desktop;

/// <summary>Framework-independent, session-only desktop feedback. Verified history stays in its existing store.</summary>
public sealed class DesktopTransferPresentation : INotifyPropertyChanged
{
    private DesktopTransferSnapshot _snapshot = DesktopTransferSnapshot.Idle;
    private Guid _runId;
    private bool _navigated;
    private string _currentFile = "";
    private double _progress;
    private string _bytes = "";
    private string _rate = "";
    private string _remainingTime = "";
    private string _elapsedTime = "";
    private bool _isStalled;
    private string? _receivedFolder;
    private int _itemIndex = 1;
    private int _itemCount = 1;
    private int _verifiedCount;
    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<DesktopTransferSessionResult> PreviousResults { get; } = [];
    public bool HasPreviousResults => PreviousResults.Count > 0;
    public bool IsActive => _snapshot.IsActive;
    public bool IsPaused => _snapshot.Phase == DesktopTransferPhase.Paused;
    public bool IsActiveOrPaused => IsActive || IsPaused;
    public bool HasResult => _snapshot.Result is not null && !IsPaused;
    public bool HasTransfer => IsActiveOrPaused || HasResult;
    public bool IsEmpty => !HasTransfer;
    public bool IsResumable => _snapshot.IsResumable || IsPaused;
    public string? PausedSessionId => _snapshot.ResumableSessionId;
    public string? ActiveOrPausedSessionId => IsActiveOrPaused ? _snapshot.ResumableSessionId : null;
    public bool CanStop => _snapshot.Phase == DesktopTransferPhase.Transferring && _snapshot.IsResumable;
    public bool CanResume => IsPaused && !string.IsNullOrEmpty(PausedSessionId);
    public bool ShowStopResumeButton => CanStop || CanResume;
    public string StopResumeTooltip => IsPaused ? "Resume transfer" : "Stop transfer";
    public int ItemIndex => _itemIndex;
    public int ItemCount => _itemCount;
    public string PeerName => _snapshot.PeerName;
    public string DirectionText => _snapshot.Direction == DesktopTransferDirection.Receive ? "Receiving" : "Sending";
    public string Title => HasResult ? ResultTitle(_snapshot.Result!) : $"{DirectionText} · {PeerName}";
    public string PhaseText => _snapshot.Phase switch
    {
        DesktopTransferPhase.Preparing => "Connecting…",
        DesktopTransferPhase.AwaitingConsent => "Waiting for approval…",
        DesktopTransferPhase.Transferring => "Transferring…",
        DesktopTransferPhase.Paused => _itemCount > 1 && _verifiedCount > 0
            ? $"Paused · {_verifiedCount} of {_itemCount} files verified"
            : "Paused",
        DesktopTransferPhase.Verifying => "Verifying files…",
        DesktopTransferPhase.Saving => "Saving files…",
        DesktopTransferPhase.WaitingForConfirmation => "Waiting for receiver confirmation…",
        _ => ""
    };
    public bool IsIndeterminate => IsActive && _snapshot.Phase is DesktopTransferPhase.Preparing or DesktopTransferPhase.AwaitingConsent or DesktopTransferPhase.Verifying or DesktopTransferPhase.Saving or DesktopTransferPhase.WaitingForConfirmation;
    public string CurrentFile => _itemCount > 1 && !string.IsNullOrWhiteSpace(_currentFile)
        ? $"File {_itemIndex} of {_itemCount} · {_currentFile}"
        : _currentFile;
    public double Progress => _progress;
    public string BytesText => _bytes;
    public string RateText => _rate;
    public string RemainingTimeText => _remainingTime;
    public string ElapsedTimeText => _elapsedTime;
    public bool IsStalled => _isStalled;
    public bool HasRemainingTime => !string.IsNullOrEmpty(_remainingTime);
    public bool HasElapsedTime => !string.IsNullOrEmpty(_elapsedTime);
    public string PhaseWithElapsedText =>
        !string.IsNullOrEmpty(_elapsedTime) && _snapshot.Phase == DesktopTransferPhase.Transferring
            ? $"{PhaseText} · Elapsed {_elapsedTime}"
            : PhaseText;
    public string RateAndEtaText =>
        _snapshot.Phase == DesktopTransferPhase.Transferring
            ? DesktopTransferRateCalculator.FormatRateAndEta(_rate, _remainingTime, _isStalled)
            : "";
    public bool HasRateAndEta => !string.IsNullOrEmpty(RateAndEtaText);
    public bool IsSuccess => _snapshot.Result?.Success == true;
    public bool IsFailure => HasResult && !IsSuccess && !_snapshot.Result!.Cancelled &&
        _snapshot.Result.ErrorCategory != TransferErrorCategory.UserRejected;
    public bool IsNeutralResult => HasResult && !IsSuccess && !IsFailure;
    public bool CanRetry => IsFailure && _snapshot.Direction == DesktopTransferDirection.Send &&
        _snapshot.Result!.ErrorCategory is TransferErrorCategory.Network or TransferErrorCategory.Storage or
            TransferErrorCategory.Protocol or TransferErrorCategory.Unknown;
    public bool CanStartReceiving => IsFailure && _snapshot.Direction == DesktopTransferDirection.Receive;
    public bool CanPairByAddress => IsFailure &&
        _snapshot.Result!.ErrorCategory is TransferErrorCategory.Network or TransferErrorCategory.Security;
    public bool CanOpenSettings => IsFailure &&
        _snapshot.Result!.ErrorCategory is TransferErrorCategory.Storage or TransferErrorCategory.Security;
    public bool CanOpenFolder => HasResult && _snapshot.Direction == DesktopTransferDirection.Receive &&
        _snapshot.Result!.VerifiedCount > 0 && !string.IsNullOrWhiteSpace(_receivedFolder);
    public string? ReceivedFolder => _receivedFolder;
    public string ResultSummary => !HasResult ? "" : _snapshot.Result!.Success
        ? FormatSuccessSummary(_snapshot.Result)
        : _snapshot.Result.Cancelled ? "The transfer was cancelled."
        : _snapshot.Result.ErrorCategory == TransferErrorCategory.UserRejected ? "The file offer was declined."
        : _snapshot.Result.ErrorCategory switch
        {
            TransferErrorCategory.Network => "Connection interrupted. Keep both devices open and on the same network, then try again.",
            TransferErrorCategory.Storage => "Check the source files, receiving folder, and available space, then try again.",
            TransferErrorCategory.Security => "Device or file verification failed. Check the device and pair again if its identity changed.",
            TransferErrorCategory.LimitExceeded => "The selection exceeds a transfer limit. Choose fewer or smaller files.",
            TransferErrorCategory.Protocol => "The devices could not complete this transfer. Check that both have the current Glide build.",
            _ => "The transfer could not finish. Review the details and try again."
        };
    public string VerifiedSummary => HasResult && !IsSuccess && _snapshot.Result!.VerifiedCount > 0
        ? $"{_snapshot.Result.VerifiedCount} file(s) verified · {FormatBytes(_snapshot.Result.VerifiedBytes)}" : "";
    public bool HasVerifiedSummary => VerifiedSummary.Length > 0;
    public string Details => Diagnostics.BoundedTransferDiagnosticSink.SanitizeDiagnosticText(_snapshot.Result?.Message ?? "");
    public bool HasDetails => HasResult && !IsSuccess && Details.Length > 0;

    /// <returns>True once when this operation should open Activity.</returns>
    public bool ApplySnapshot(DesktopTransferSnapshot snapshot, bool navigateOnPreparation = false)
    {
        if (snapshot.RunId != _runId)
        {
            if (_snapshot.Result is { Success: false, Paused: false } oldResult)
            {
                PreviousResults.Insert(0, new(ResultTitle(oldResult), _snapshot.PeerName, ResultSummary));
                // Bounded session memory; this is not persistent verified history.
                if (PreviousResults.Count > 100) PreviousResults.RemoveAt(100);
            }
            _runId = snapshot.RunId;
            _navigated = false;
            _currentFile = _bytes = _rate = _remainingTime = _elapsedTime = "";
            _isStalled = false;
            _progress = 0;
            _itemIndex = 1;
            _itemCount = 1;
            _verifiedCount = 0;
            _receivedFolder = null;
        }
        _snapshot = snapshot;
        if (snapshot.Phase == DesktopTransferPhase.Paused && snapshot.Result is { } pausedResult)
        {
            _verifiedCount = pausedResult.VerifiedCount;
        }
        if (snapshot.Phase is DesktopTransferPhase.Paused or DesktopTransferPhase.Verifying or DesktopTransferPhase.Saving or DesktopTransferPhase.WaitingForConfirmation)
        {
            _rate = "";
            _remainingTime = "";
            _isStalled = false;
        }
        if (IsSuccess) _progress = 100;
        bool navigate = !_navigated && (snapshot.Phase == DesktopTransferPhase.Transferring ||
            (navigateOnPreparation && snapshot.Phase == DesktopTransferPhase.Preparing));
        if (navigate) _navigated = true;
        Changed();
        return navigate;
    }

    public void ApplyEvent(TransferEvent ev)
    {
        switch (ev)
        {
            case TransferEvent.ProgressUpdated p:
                if (!IsActive) return;
                _currentFile = p.Progress.ItemName;
                _itemIndex = Math.Max(1, p.Progress.ItemIndex);
                _itemCount = Math.Max(1, p.Progress.ItemCount);
                _progress = p.Progress.Fraction * 100;
                _bytes = p.TransferredBytesText;
                _elapsedTime = p.ElapsedTimeText;
                if (_snapshot.Phase == DesktopTransferPhase.Transferring)
                {
                    _isStalled = p.IsStalled;
                    _rate = p.IsStalled ? "Stalled" : p.RateText;
                    _remainingTime = p.IsStalled ? "—" : p.RemainingTimeText;
                }
                else
                {
                    _isStalled = false;
                    _rate = "";
                    _remainingTime = "";
                }
                break;
            case TransferEvent.ItemStatusChanged item: _currentFile = item.ItemName; break;
        }
        Changed();
    }
    public void RecordVerifiedFile(DesktopHistoryEntry entry)
    {
        if (entry.Direction == DesktopTransferDirection.Receive) _receivedFolder = Path.GetDirectoryName(entry.Path);
        Changed();
    }
    private void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    private static string FormatSuccessSummary(DesktopTransferResult result)
    {
        string baseText = $"{result.VerifiedCount} file(s) verified · {FormatBytes(result.VerifiedBytes)}";
        if (result.ElapsedDuration is { TotalSeconds: > 0 } duration)
        {
            string durText = DesktopTransferRateCalculator.FormatDuration(duration);
            string avgText = result.AverageBytesPerSecond > 0
                ? $" ({DesktopTransferRateCalculator.FormatRate(result.AverageBytesPerSecond)} avg)"
                : "";
            return $"{baseText} · {durText}{avgText}";
        }
        return baseText;
    }
    private static string ResultTitle(DesktopTransferResult result) => result.Success ? "Transfer complete" :
        result.Cancelled ? "Transfer cancelled" : result.ErrorCategory == TransferErrorCategory.UserRejected
            ? "Transfer declined" : "Transfer failed";
    public static string FormatBytes(long bytes) => bytes >= 1_000_000_000L ? $"{bytes / 1_000_000_000.0:0.##} GB" :
        bytes >= 1_000_000L ? $"{bytes / 1_000_000.0:0.##} MB" : bytes >= 1_000L ? $"{bytes / 1_000.0:0.##} KB" : $"{bytes} B";
}
public sealed record DesktopTransferSessionResult(string Title, string PeerName, string Summary);
