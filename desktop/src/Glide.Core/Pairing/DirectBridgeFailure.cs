using System.Text.RegularExpressions;

namespace Glide.Core.Pairing;

public enum DirectBridgeFailureCode
{
    WifiRadioOff,
    NoWifiAdapter,
    HotspotDisabledByPolicy,
    HotspotUnsupportedByHardware,
    HotspotNoShareableConnection,
    BandUnsupported,
    LocationConsentRequired,
    BridgeNotFound,
    WrongCredential,
    AssociationTimeout,
    NoIpAddress,
    FirewallBlockedLocal,
    FirewallSuspectedRemote,
    PeerGlideNotRunning,
    LinkLost,
    HelperUnavailable,
    Unknown
}

public enum DirectBridgeFixAction
{
    OpenWifiSettings,
    OpenMobileHotspotSettings,
    OpenLocationPrivacy,
    RepairFirewall,
    Retry,
    SwitchTo24Ghz
}

public sealed record DirectBridgeFailure(
    DirectBridgeFailureCode Code,
    string Title,
    string Explanation,
    DirectBridgeFixAction? Fix,
    string TechnicalDetail);

public enum BridgeStepState
{
    Pending,
    Active,
    Completed,
    Warning,
    Failed
}

public sealed record BridgeStep(
    string Id,
    string Label,
    BridgeStepState State,
    string? Detail = null);

public sealed record BridgeDiagnosticsEntry(
    DateTimeOffset TimestampUtc,
    string Step,
    string Code,
    string Detail);

/// <summary>
/// Thread-safe 200-entry ring buffer capturing Direct Bridge state transitions and errors
/// with mandatory redaction of Wi-Fi passphrases / PSKs before export.
/// </summary>
public sealed class BridgeDiagnosticsBuffer
{
    public const int DefaultCapacity = 200;

    private static readonly Regex SecretKeyValueRegex = new(
        @"(?i)\b(passphrase|psk|password|pwd|keyMaterial)\s*([=:])\s*([^\s;,&""'<>]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly int _capacity;
    private readonly Lock _gate = new();
    private readonly Queue<BridgeDiagnosticsEntry> _entries;

    public BridgeDiagnosticsBuffer(int capacity = DefaultCapacity)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
        _entries = new Queue<BridgeDiagnosticsEntry>(capacity);
    }

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public void Record(DateTimeOffset timestampUtc, string step, string code, string? detail)
    {
        string safeDetail = SanitizeInlineSecrets(detail ?? string.Empty);
        lock (_gate)
        {
            while (_entries.Count >= _capacity)
            {
                _entries.Dequeue();
            }
            _entries.Enqueue(new BridgeDiagnosticsEntry(
                timestampUtc,
                string.IsNullOrWhiteSpace(step) ? "bridge" : step.Trim(),
                string.IsNullOrWhiteSpace(code) ? "info" : code.Trim(),
                safeDetail));
        }
    }

    public IReadOnlyList<BridgeDiagnosticsEntry> Snapshot()
    {
        lock (_gate)
        {
            return _entries.ToArray();
        }
    }

    public string ExportRedacted(IEnumerable<string?>? secretsToRedact = null)
    {
        var secrets = new List<string>();
        if (secretsToRedact != null)
        {
            foreach (string? s in secretsToRedact)
            {
                if (!string.IsNullOrEmpty(s) && s.Length >= 4)
                {
                    secrets.Add(s);
                }
            }
        }

        // Longest secrets first so substrings never leave partial tails unredacted.
        secrets.Sort(static (a, b) => b.Length.CompareTo(a.Length));

        BridgeDiagnosticsEntry[] items = Snapshot() as BridgeDiagnosticsEntry[] ?? Snapshot().ToArray();
        var sb = new System.Text.StringBuilder(Math.Max(256, items.Length * 96));
        sb.AppendLine("Glide Direct Bridge Diagnostics");
        sb.AppendLine($"Entries: {items.Length}");

        foreach (BridgeDiagnosticsEntry entry in items)
        {
            string line = $"{entry.TimestampUtc:O} [{entry.Step}] {entry.Code}: {entry.Detail}";
            line = Redact(line, secrets);
            sb.AppendLine(line);
        }

        return sb.ToString().TrimEnd();
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    private static string Redact(string text, IReadOnlyList<string> secrets)
    {
        string result = SanitizeInlineSecrets(text);
        foreach (string secret in secrets)
        {
            if (result.Contains(secret, StringComparison.Ordinal))
            {
                result = result.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
            }
        }
        return result;
    }

    private static string SanitizeInlineSecrets(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return SecretKeyValueRegex.Replace(text, "$1$2[REDACTED]");
    }
}
