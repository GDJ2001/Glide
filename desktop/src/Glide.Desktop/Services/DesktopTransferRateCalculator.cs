using System.Diagnostics;

namespace Glide.Desktop.Services;

public sealed record DesktopTransferRateSnapshot(
    double BytesPerSecond,
    string RateText,
    string TransferredBytesText,
    TimeSpan? EstimatedRemaining,
    string RemainingTimeText,
    TimeSpan Elapsed,
    string ElapsedTimeText,
    bool IsStalled);

public sealed class DesktopTransferRateCalculator
{
    private const double StallThresholdSeconds = 2.0;
    private const double EtaWarmupSeconds = 0.5;
    private const double MaxEtaSeconds = 356_400.0; // 99 hours

    private readonly TimeProvider _timeProvider;
    private long _baselineBytes;
    private long _lastBytes;
    private long _highestBytes;
    private long _lastTimestamp;
    private long _lastActivityTimestamp;
    private TimeSpan _accumulatedActiveElapsed;
    private long? _activeSegmentStart;
    private double _smoothedRate;
    private double? _smoothedEtaSeconds;
    private int _validSpeedSamples;
    private bool _isStalled;

    public DesktopTransferRateCalculator(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        long now = _timeProvider.GetTimestamp();
        _lastTimestamp = now;
        _lastActivityTimestamp = now;
        _activeSegmentStart = now;
    }

    public long SessionTransferredBytes => Math.Max(0L, _highestBytes - _baselineBytes);

    public TimeSpan TotalActiveElapsed => GetTotalActiveElapsed(_timeProvider.GetTimestamp());

    public void Reset(long initialBytes = 0)
    {
        long now = _timeProvider.GetTimestamp();
        _baselineBytes = Math.Max(0L, initialBytes);
        _lastBytes = _baselineBytes;
        _highestBytes = _baselineBytes;
        _lastTimestamp = now;
        _lastActivityTimestamp = now;
        _accumulatedActiveElapsed = TimeSpan.Zero;
        _activeSegmentStart = now;
        _smoothedRate = 0;
        _smoothedEtaSeconds = null;
        _validSpeedSamples = 0;
        _isStalled = false;
    }

    /// <summary>
    /// Resets the short-term speed window after a non-transferring pause (e.g. per-file verification)
    /// while preserving cumulative active transfer elapsed time and session byte baseline.
    /// </summary>
    public void ResetRateWindow(long currentBytes)
    {
        long now = _timeProvider.GetTimestamp();
        long clamped = Math.Max(_baselineBytes, currentBytes);
        _lastBytes = clamped;
        if (clamped > _highestBytes)
        {
            _highestBytes = clamped;
        }
        _lastTimestamp = now;
        _lastActivityTimestamp = now;
        _smoothedRate = 0;
        _smoothedEtaSeconds = null;
        _validSpeedSamples = 0;
        _isStalled = false;
    }

    public void PauseTiming()
    {
        if (_activeSegmentStart is { } start)
        {
            TimeSpan segment = _timeProvider.GetElapsedTime(start, _timeProvider.GetTimestamp());
            if (segment > TimeSpan.Zero)
            {
                _accumulatedActiveElapsed += segment;
            }
            _activeSegmentStart = null;
        }
    }

    public void ResumeTiming()
    {
        if (_activeSegmentStart is null)
        {
            long now = _timeProvider.GetTimestamp();
            _activeSegmentStart = now;
            _lastTimestamp = now;
            _lastActivityTimestamp = now;
        }
    }

    public (double BytesPerSecond, string RateText, string TransferredBytesText) Update(long currentBytes, long totalBytes)
    {
        DesktopTransferRateSnapshot snapshot = UpdateSnapshot(currentBytes, totalBytes);
        return (snapshot.BytesPerSecond, snapshot.RateText, snapshot.TransferredBytesText);
    }

    public DesktopTransferRateSnapshot UpdateSnapshot(long currentBytes, long totalBytes) =>
        Evaluate(currentBytes, totalBytes);

    /// <summary>
    /// Evaluates elapsed time and 2-second silent-stream stall detection when no new byte events have arrived.
    /// </summary>
    public DesktopTransferRateSnapshot EvaluateTick(long currentBytes, long totalBytes) =>
        Evaluate(currentBytes, totalBytes);

    private DesktopTransferRateSnapshot Evaluate(long currentBytes, long totalBytes)
    {
        long now = _timeProvider.GetTimestamp();
        long clampedBytes = Math.Max(_baselineBytes, currentBytes);
        if (clampedBytes > _highestBytes)
        {
            _highestBytes = clampedBytes;
        }

        if (clampedBytes > _lastBytes)
        {
            _lastActivityTimestamp = now;
            _isStalled = false;

            double elapsed = _timeProvider.GetElapsedTime(_lastTimestamp, now).TotalSeconds;
            if (elapsed >= 0.15 || (_smoothedRate <= 0 && elapsed >= 0.001))
            {
                long deltaBytes = clampedBytes - _lastBytes;
                double currentRate = deltaBytes / elapsed;

                _smoothedRate = _smoothedRate <= 0
                    ? currentRate
                    : (_smoothedRate * 0.7) + (currentRate * 0.3);
                _validSpeedSamples++;

                _lastBytes = clampedBytes;
                _lastTimestamp = now;
            }
        }
        else if (_timeProvider.GetElapsedTime(_lastActivityTimestamp, now).TotalSeconds >= StallThresholdSeconds)
        {
            _isStalled = true;
            _smoothedRate = 0;
            _smoothedEtaSeconds = null;
            _validSpeedSamples = 0;
        }

        TimeSpan activeElapsed = GetTotalActiveElapsed(now);
        long remainingBytes = Math.Max(0L, totalBytes - clampedBytes);
        bool warmupSatisfied = _validSpeedSamples >= 2 || activeElapsed.TotalSeconds >= EtaWarmupSeconds;

        TimeSpan? estimatedRemaining = null;
        if (!_isStalled && remainingBytes > 0 && _smoothedRate > 0 && warmupSatisfied)
        {
            double rawEtaSeconds = Math.Min(MaxEtaSeconds, remainingBytes / _smoothedRate);
            _smoothedEtaSeconds = _smoothedEtaSeconds is null
                ? rawEtaSeconds
                : (_smoothedEtaSeconds.Value * 0.75) + (rawEtaSeconds * 0.25);

            estimatedRemaining = TimeSpan.FromSeconds(Math.Max(1.0, Math.Ceiling(_smoothedEtaSeconds.Value)));
        }

        string rateText = _isStalled ? "Stalled" : FormatRate(_smoothedRate);
        string remainingTimeText = FormatRemainingTime(estimatedRemaining, _isStalled, remainingBytes > 0);
        string elapsedTimeText = activeElapsed.TotalSeconds >= 1.0 ? FormatDuration(activeElapsed) : "";
        string transferredBytesText = $"{FormatBytes(currentBytes)} / {FormatBytes(totalBytes)}";

        return new DesktopTransferRateSnapshot(
            _smoothedRate,
            rateText,
            transferredBytesText,
            estimatedRemaining,
            remainingTimeText,
            activeElapsed,
            elapsedTimeText,
            _isStalled);
    }

    private TimeSpan GetTotalActiveElapsed(long nowTimestamp)
    {
        TimeSpan total = _accumulatedActiveElapsed;
        if (_activeSegmentStart is { } start)
        {
            TimeSpan active = _timeProvider.GetElapsedTime(start, nowTimestamp);
            if (active > TimeSpan.Zero)
            {
                total += active;
            }
        }
        return total;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "0 B";
        string[] suffixes = ["B", "KB", "MB", "GB", "TB"];
        int order = 0;
        double len = bytes;
        while (len >= 1000.0 && order < suffixes.Length - 1)
        {
            order++;
            len /= 1000.0;
        }
        return order == 0 ? $"{len:0} {suffixes[order]}" : $"{len:0.0} {suffixes[order]}";
    }

    public static string FormatRate(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0) return "0 B/s";
        if (bytesPerSecond >= 100_000.0)
        {
            return $"{bytesPerSecond / 1_000_000.0:0.0} MB/s";
        }
        return $"{FormatBytes((long)bytesPerSecond)}/s";
    }

    public static string FormatRemainingTime(TimeSpan? remaining, bool isStalled, bool hasRemainingBytes)
    {
        if (isStalled) return "—";
        if (!hasRemainingBytes) return "";
        if (remaining is null) return "Estimating…";

        long totalSeconds = Math.Max(1L, (long)Math.Ceiling(remaining.Value.TotalSeconds));
        if (totalSeconds < 60L)
        {
            return $"~{totalSeconds}s left";
        }
        if (totalSeconds < 600L)
        {
            long minutes = totalSeconds / 60L;
            long seconds = totalSeconds % 60L;
            return seconds > 0L ? $"~{minutes}m {seconds}s left" : $"~{minutes}m left";
        }
        if (totalSeconds < 3600L)
        {
            long roundedMinutes = Math.Max(1L, (totalSeconds + 30L) / 60L);
            return $"~{roundedMinutes}m left";
        }

        long hours = totalSeconds / 3600L;
        long remMinutes = ((totalSeconds % 3600L) + 30L) / 60L;
        if (remMinutes >= 60L)
        {
            hours++;
            remMinutes = 0L;
        }
        return remMinutes > 0L ? $"~{hours}h {remMinutes}m left" : $"~{hours}h left";
    }

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalSeconds < 1.0) return "< 1s";

        long totalSeconds = Math.Max(1L, (long)Math.Round(duration.TotalSeconds));
        if (totalSeconds < 60L)
        {
            return $"{totalSeconds}s";
        }
        if (totalSeconds < 3600L)
        {
            long minutes = totalSeconds / 60L;
            long seconds = totalSeconds % 60L;
            return seconds > 0L ? $"{minutes}m {seconds}s" : $"{minutes}m";
        }

        long hours = totalSeconds / 3600L;
        long remMinutes = (totalSeconds % 3600L) / 60L;
        return remMinutes > 0L ? $"{hours}h {remMinutes}m" : $"{hours}h";
    }

    public static string FormatRateAndEta(string rateText, string remainingTimeText, bool isStalled)
    {
        if (isStalled) return "Stalled";
        bool hasRate = !string.IsNullOrWhiteSpace(rateText);
        bool hasEta = !string.IsNullOrWhiteSpace(remainingTimeText);
        if (hasRate && hasEta) return $"{rateText} · {remainingTimeText}";
        if (hasRate) return rateText;
        return hasEta ? remainingTimeText : "";
    }
}
