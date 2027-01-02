using System.Security.Cryptography;
using System.Text;

namespace Glide.Core.Pairing;

public enum HotspotBandPreference
{
    SmartAuto5GhzPriority,
    FiveGhzHighSpeed,
    TwoPointFourGhzLongRange,
    SixGhzUltra
}

public enum GlideBridgeHostPlatform
{
    Desktop,
    Phone
}

public sealed record GlideBridgeCredentials(
    string Ssid,
    string Passphrase,
    string HostDisplayName,
    string SessionNonce,
    string Security,
    GlideBridgeHostPlatform HostPlatform = GlideBridgeHostPlatform.Desktop);

public sealed record GlideBridgeBeaconInfo(
    string Ssid,
    string HostDisplayName,
    string SessionNonce,
    GlideBridgeHostPlatform HostPlatform = GlideBridgeHostPlatform.Desktop);

/// <summary>
/// Protocol codec for Glide Hotspot Share (<c>GLIDE-BR1-&lt;Nonce4&gt;-&lt;HostSlug&gt;</c> for PCs and
/// <c>DIRECT-GL-&lt;Nonce4&gt;-&lt;HostSlug&gt;</c> for Android Wi-Fi Direct Autonomous GO phones):
/// enables zero-password-typing Layer-2 Wi-Fi bridging between Glide devices using structured
/// session SSIDs and per-SSID HMAC-SHA256 derived WPA2-PSK passphrases.
///
/// Security boundary: the derived passphrase only establishes the Layer-2 wireless link
/// (equivalent to plugging in an Ethernet cable). All transport authentication, TLS 1.3 SPKI
/// certificate pinning, 6-digit pairing verification, transfer consent, and SHA-256 quarantine
/// verification remain strictly enforced at Layer 4/7.
/// </summary>
public static class GlideHotspotBridgeCodec
{
    public const string SsidPrefix = "GLIDE-BR1-";
    public const string PhoneDirectSsidPrefix = "DIRECT-GL-";
    public const int MaxSsidBytes = 32;
    public const int NonceLength = 4;
    public const int DerivedPassphraseLength = 16;
    public const int MaxSlugLength = 17; // MaxSsidBytes (32) - Prefix (10) - Nonce (4) - "-" (1)

    private const string NonceAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const string PassphraseAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    // Domain-separated key used solely for Layer-2 ephemeral Wi-Fi bridge association.
    private static readonly byte[] DomainKeyBytes =
        Encoding.UTF8.GetBytes("Glide.DirectBridge.V1.WPA2KeyDerivation");

    public static string SanitizeHostSlug(string? rawName) => SanitizeHostSlug(rawName, "PC");

    public static string SanitizeHostSlug(string? rawName, string fallback)
    {
        string safeFallback = string.IsNullOrWhiteSpace(fallback) ? "PC" : fallback.Trim();
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return safeFallback;
        }

        string decomposed = rawName.Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(Math.Min(MaxSlugLength, decomposed.Length));
        bool previousHyphen = false;

        foreach (char ch in decomposed)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
                previousHyphen = false;
                if (sb.Length >= MaxSlugLength) break;
            }
            else if (ch is ' ' or '-' or '_')
            {
                if (sb.Length > 0 && !previousHyphen)
                {
                    sb.Append('-');
                    previousHyphen = true;
                    if (sb.Length >= MaxSlugLength) break;
                }
            }
        }

        string slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? safeFallback : slug;
    }

    public static GlideBridgeCredentials CreateSessionCredentials(
        string? hostDeviceName,
        string? nonceOverride = null)
    {
        string nonce = NormalizeOrGenerateNonce(nonceOverride);
        string slug = SanitizeHostSlug(hostDeviceName, "PC");
        string ssid = $"{SsidPrefix}{nonce}-{slug}";
        string passphrase = DeriveBridgePassphrase(ssid);

        return new GlideBridgeCredentials(
            Ssid: ssid,
            Passphrase: passphrase,
            HostDisplayName: slug,
            SessionNonce: nonce,
            Security: HotspotInvitationCodec.SecurityWpa2,
            HostPlatform: GlideBridgeHostPlatform.Desktop);
    }

    public static GlideBridgeCredentials CreatePhoneDirectSessionCredentials(
        string? hostDeviceName,
        string? nonceOverride = null)
    {
        string nonce = NormalizeOrGenerateNonce(nonceOverride);
        string slug = SanitizeHostSlug(hostDeviceName, "Phone");
        string ssid = $"{PhoneDirectSsidPrefix}{nonce}-{slug}";
        string passphrase = DeriveBridgePassphrase(ssid);

        return new GlideBridgeCredentials(
            Ssid: ssid,
            Passphrase: passphrase,
            HostDisplayName: slug,
            SessionNonce: nonce,
            Security: HotspotInvitationCodec.SecurityWpa2,
            HostPlatform: GlideBridgeHostPlatform.Phone);
    }

    public static bool TryParseBridgeSsid(string? ssid, out GlideBridgeBeaconInfo info)
    {
        info = new GlideBridgeBeaconInfo(string.Empty, string.Empty, string.Empty);

        if (string.IsNullOrEmpty(ssid)) return false;
        if (Encoding.UTF8.GetByteCount(ssid) > MaxSsidBytes) return false;
        if (ssid.Any(char.IsControl)) return false;

        int prefixLength;
        GlideBridgeHostPlatform platform;
        if (ssid.StartsWith(SsidPrefix, StringComparison.Ordinal))
        {
            prefixLength = SsidPrefix.Length;
            platform = GlideBridgeHostPlatform.Desktop;
        }
        else if (ssid.StartsWith(PhoneDirectSsidPrefix, StringComparison.Ordinal))
        {
            prefixLength = PhoneDirectSsidPrefix.Length;
            platform = GlideBridgeHostPlatform.Phone;
        }
        else
        {
            return false;
        }

        int minLength = prefixLength + NonceLength + 2; // + '-' + min 1-char slug
        if (ssid.Length < minLength) return false;

        int nonceStart = prefixLength;
        string nonce = ssid.Substring(nonceStart, NonceLength);
        foreach (char ch in nonce)
        {
            if (!char.IsAsciiLetterOrDigit(ch)) return false;
        }

        if (ssid[nonceStart + NonceLength] != '-') return false;

        string slug = ssid[(nonceStart + NonceLength + 1)..];
        if (slug.Length is < 1 or > MaxSlugLength) return false;
        foreach (char ch in slug)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '-') return false;
        }

        info = new GlideBridgeBeaconInfo(ssid, slug, nonce, platform);
        return true;
    }

    public static string? TryGetSessionTag(string? ssid) =>
        TryParseBridgeSsid(ssid, out GlideBridgeBeaconInfo info) ? info.SessionNonce : null;

    public static bool IsEphemeralHotspotSsid(string? ssid)
    {
        if (string.IsNullOrWhiteSpace(ssid)) return false;
        string trimmed = ssid.Trim();
        return TryParseBridgeSsid(trimmed, out _) ||
               trimmed.StartsWith("GLIDE-", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith(PhoneDirectSsidPrefix, StringComparison.OrdinalIgnoreCase) ||
               (trimmed.StartsWith("DIRECT-", StringComparison.OrdinalIgnoreCase) &&
                trimmed.Contains("GLIDE", StringComparison.OrdinalIgnoreCase)) ||
               trimmed.StartsWith("AndroidShare_", StringComparison.OrdinalIgnoreCase);
    }

    public static string DeriveBridgePassphrase(string bridgeSsid)
    {
        if (!TryParseBridgeSsid(bridgeSsid, out _))
        {
            throw new ArgumentException($"Invalid Glide Direct Bridge SSID '{bridgeSsid}'.", nameof(bridgeSsid));
        }

        byte[] hash = HMACSHA256.HashData(DomainKeyBytes, Encoding.UTF8.GetBytes(bridgeSsid));
        Span<char> chars = stackalloc char[DerivedPassphraseLength];
        for (int i = 0; i < chars.Length; i++)
        {
            chars[i] = PassphraseAlphabet[hash[i] % PassphraseAlphabet.Length];
        }

        return new string(chars);
    }

    private static string NormalizeOrGenerateNonce(string? nonceOverride)
    {
        if (nonceOverride is null)
        {
            Span<char> chars = stackalloc char[NonceLength];
            for (int i = 0; i < chars.Length; i++)
            {
                chars[i] = NonceAlphabet[RandomNumberGenerator.GetInt32(NonceAlphabet.Length)];
            }
            return new string(chars);
        }

        string trimmed = nonceOverride.Trim().ToUpperInvariant();
        if (trimmed.Length != NonceLength || trimmed.Any(static c => !char.IsAsciiLetterOrDigit(c)))
        {
            throw new ArgumentException("Bridge session nonce must be 4 ASCII letters or digits.", nameof(nonceOverride));
        }

        return trimmed;
    }
}
