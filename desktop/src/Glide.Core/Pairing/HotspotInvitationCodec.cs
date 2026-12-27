using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Glide.Core.Codec;

namespace Glide.Core.Pairing;

public sealed class HotspotInvitation : IEquatable<HotspotInvitation>
{
    public string Ssid { get; }
    public string Passphrase { get; }
    public LanInvitation? TransferPairing { get; }
    public LanPairV2Invitation? PairOnlyPairing { get; }
    public string HostRole { get; }
    public string Security { get; }

    public bool IsPairOnly => PairOnlyPairing is not null;

    /// <summary>
    /// Transfer invitation payload for <see cref="HotspotInvitationCodec.RoleSender"/> or
    /// <see cref="HotspotInvitationCodec.RoleReceiver"/> hotspot invitations.
    /// </summary>
    public LanInvitation Pairing =>
        TransferPairing ?? throw new InvalidOperationException(
            "This Hotspot Share invitation is pair-only (glide://pair/v2); use PairOnlyPairing instead.");

    public string InvitationId => PairOnlyPairing?.InvitationId ?? TransferPairing!.InvitationId;
    public string PeerDisplayName => PairOnlyPairing?.Name ?? TransferPairing!.Name;
    public string ExpiresAt => PairOnlyPairing?.ExpiresAt ?? TransferPairing!.ExpiresAt;
    public string SpkiSha256 => PairOnlyPairing?.SpkiSha256 ?? TransferPairing!.SpkiSha256;
    public IReadOnlyList<LanEndpoint> TargetEndpoints => PairOnlyPairing?.Endpoints ?? TransferPairing!.Endpoints;

    public HotspotInvitation(
        string ssid,
        string passphrase,
        LanInvitation pairing,
        string hostRole = HotspotInvitationCodec.RoleReceiver,
        string security = HotspotInvitationCodec.SecurityWpa2)
        : this(
            ssid,
            passphrase,
            transferPairing: pairing ?? throw new ArgumentNullException(nameof(pairing)),
            pairOnlyPairing: null,
            hostRole: hostRole,
            security: security)
    {
        if (hostRole is not (HotspotInvitationCodec.RoleSender or HotspotInvitationCodec.RoleReceiver))
        {
            throw new ArgumentException($"Unsupported transfer hotspot host role '{hostRole}'.", nameof(hostRole));
        }
    }

    public static HotspotInvitation ForPairOnly(
        string ssid,
        string passphrase,
        LanPairV2Invitation pairOnlyPairing,
        string security = HotspotInvitationCodec.SecurityWpa2)
    {
        ArgumentNullException.ThrowIfNull(pairOnlyPairing);
        return new HotspotInvitation(
            ssid,
            passphrase,
            transferPairing: null,
            pairOnlyPairing: pairOnlyPairing,
            hostRole: HotspotInvitationCodec.RolePairOnly,
            security: security);
    }

    private HotspotInvitation(
        string ssid,
        string passphrase,
        LanInvitation? transferPairing,
        LanPairV2Invitation? pairOnlyPairing,
        string hostRole,
        string security)
    {
        if ((transferPairing is null) == (pairOnlyPairing is null))
        {
            throw new ArgumentException("Exactly one of transferPairing or pairOnlyPairing must be specified.");
        }

        if (string.IsNullOrWhiteSpace(ssid) ||
            ssid.Any(char.IsControl) ||
            Encoding.UTF8.GetByteCount(ssid) > 32)
        {
            throw new ArgumentException("Hotspot SSID must be 1..32 UTF-8 bytes without control characters.", nameof(ssid));
        }

        if (hostRole is not (HotspotInvitationCodec.RoleSender or HotspotInvitationCodec.RoleReceiver or HotspotInvitationCodec.RolePairOnly))
        {
            throw new ArgumentException($"Unsupported hotspot host role '{hostRole}'.", nameof(hostRole));
        }

        if (security is not (HotspotInvitationCodec.SecurityWpa2 or HotspotInvitationCodec.SecurityWpa3 or HotspotInvitationCodec.SecurityOpen))
        {
            throw new ArgumentException($"Unsupported hotspot security '{security}'.", nameof(security));
        }

        if (security == HotspotInvitationCodec.SecurityOpen)
        {
            if (passphrase is null || passphrase.Length != 0)
            {
                throw new ArgumentException("Open hotspot passphrase must be empty.", nameof(passphrase));
            }
        }
        else
        {
            if (passphrase is null ||
                passphrase.Length is < 8 or > 63 ||
                passphrase.Any(static c => c is < ' ' or > '~'))
            {
                throw new ArgumentException("WPA2/WPA3 passphrase must be 8..63 printable ASCII characters.", nameof(passphrase));
            }
        }

        Ssid = ssid;
        Passphrase = passphrase;
        TransferPairing = transferPairing;
        PairOnlyPairing = pairOnlyPairing;
        HostRole = hostRole;
        Security = security;
    }

    public bool Equals(HotspotInvitation? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return string.Equals(Ssid, other.Ssid, StringComparison.Ordinal) &&
               string.Equals(Passphrase, other.Passphrase, StringComparison.Ordinal) &&
               Equals(TransferPairing, other.TransferPairing) &&
               Equals(PairOnlyPairing, other.PairOnlyPairing) &&
               string.Equals(HostRole, other.HostRole, StringComparison.Ordinal) &&
               string.Equals(Security, other.Security, StringComparison.Ordinal);
    }

    public override bool Equals(object? obj) => Equals(obj as HotspotInvitation);

    public override int GetHashCode() =>
        HashCode.Combine(Ssid, Passphrase, TransferPairing, PairOnlyPairing, HostRole, Security);

    public override string ToString() => "HotspotInvitation(credentials=redacted, pairing=redacted)";
}

public static class HotspotInvitationCodec
{
    public const string Prefix = "glide://hotspot/v1#";
    public const string RoleSender = "sender";
    public const string RoleReceiver = "receiver";
    public const string RolePairOnly = "pair";
    public const string SecurityWpa2 = "wpa2";
    public const string SecurityWpa3 = "wpa3";
    public const string SecurityOpen = "open";
    private const int MaxBytes = 2048;

    private static readonly Regex TokenPattern = new(@"^[A-Za-z0-9_-]+$", RegexOptions.Compiled);
    private static readonly HashSet<string> RequiredKeys = new(StringComparer.Ordinal)
    {
        "v", "ssid", "psk", "pair"
    };
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal)
    {
        "v", "ssid", "psk", "pair", "role", "sec"
    };

    public static string Encode(HotspotInvitation invitation)
    {
        ArgumentNullException.ThrowIfNull(invitation);

        string encodedPair = invitation.IsPairOnly
            ? InvitationCodec.EncodePairV2(invitation.PairOnlyPairing!)
            : InvitationCodec.Encode(invitation.TransferPairing!);

        var root = new JsonObject
        {
            ["v"] = 1,
            ["ssid"] = invitation.Ssid,
            ["psk"] = invitation.Passphrase,
            ["pair"] = encodedPair
        };

        if (!string.Equals(invitation.HostRole, RoleReceiver, StringComparison.Ordinal))
        {
            root["role"] = invitation.HostRole;
        }

        if (!string.Equals(invitation.Security, SecurityWpa2, StringComparison.Ordinal))
        {
            root["sec"] = invitation.Security;
        }

        byte[] jsonBytes = Encoding.UTF8.GetBytes(root.ToJsonString());
        if (jsonBytes.Length > MaxBytes)
        {
            throw new InvitationException($"Encoded hotspot JSON size {jsonBytes.Length} exceeds {MaxBytes} bytes.");
        }

        return Prefix + InvitationCodec.ToUnpaddedBase64Url(jsonBytes);
    }

    public static HotspotInvitation Decode(
        string value,
        DateTimeOffset? now = null,
        long clockSkewGraceSeconds = 0)
    {
        int maxUriLength = Prefix.Length + (MaxBytes * 4 + 2) / 3;
        if (string.IsNullOrEmpty(value) ||
            !value.StartsWith(Prefix, StringComparison.Ordinal) ||
            value.Length > maxUriLength)
        {
            throw new InvitationException("Invalid hotspot invitation URI.");
        }

        string token = value[Prefix.Length..];
        if (!TokenPattern.IsMatch(token))
        {
            throw new InvitationException("Hotspot invitation payload must be canonical unpadded base64url.");
        }

        byte[] bytes = InvitationCodec.FromUnpaddedBase64Url(token);
        if (bytes.Length > MaxBytes ||
            !string.Equals(InvitationCodec.ToUnpaddedBase64Url(bytes), token, StringComparison.Ordinal))
        {
            throw new InvitationException("Hotspot invitation payload is not canonically encoded.");
        }

        JsonObject json;
        try
        {
            json = StrictJsonParser.Parse(bytes, maxDepth: 2);
        }
        catch (Exception ex)
        {
            throw new InvitationException($"Invalid hotspot JSON: {ex.Message}", ex);
        }

        var keys = json.Select(static kvp => kvp.Key).ToHashSet(StringComparer.Ordinal);
        if (!RequiredKeys.IsSubsetOf(keys) || !keys.IsSubsetOf(AllowedKeys))
        {
            throw new InvitationException("Hotspot invitation keys are missing or contain unknown fields.");
        }

        if (json["v"] is not JsonValue vNode ||
            !((vNode.TryGetValue(out int vi) && vi == 1) ||
              (vNode.TryGetValue(out long vl) && vl == 1L)))
        {
            throw new InvitationException("Unsupported hotspot invitation version.");
        }

        static string ReadRequiredString(JsonObject obj, string key)
        {
            if (obj[key] is JsonValue val && val.TryGetValue(out string? str) && str is not null)
            {
                return str;
            }
            throw new InvitationException($"Missing or invalid string field '{key}'.");
        }

        static string? ReadOptionalString(JsonObject obj, string key)
        {
            if (!obj.ContainsKey(key)) return null;
            if (obj[key] is JsonValue val && val.TryGetValue(out string? str) && str is not null)
            {
                return str;
            }
            throw new InvitationException($"Invalid string field '{key}'.");
        }

        string pairRaw = ReadRequiredString(json, "pair");
        string ssid = ReadRequiredString(json, "ssid");
        string psk = ReadRequiredString(json, "psk");
        string? rawRole = ReadOptionalString(json, "role");
        string sec = ReadOptionalString(json, "sec") ??
                     (psk.Length == 0 ? SecurityOpen : SecurityWpa2);
        long nowUnix = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();

        if (pairRaw.StartsWith(InvitationCodec.UriPrefixV2, StringComparison.Ordinal))
        {
            if (rawRole is not null && !string.Equals(rawRole, RolePairOnly, StringComparison.Ordinal))
            {
                throw new InvitationException($"Pair-only hotspot payload cannot carry transfer role '{rawRole}'.");
            }

            LanPairV2Invitation pairV2 = InvitationCodec.DecodePairV2(pairRaw);
            if (!long.TryParse(pairV2.ExpiresAt, out long v2ExpiresAt) ||
                v2ExpiresAt + clockSkewGraceSeconds <= nowUnix)
            {
                throw new InvitationException("This hotspot invitation has expired.");
            }

            try
            {
                return HotspotInvitation.ForPairOnly(ssid, psk, pairV2, sec);
            }
            catch (ArgumentException ex)
            {
                throw new InvitationException(ex.Message, ex);
            }
        }

        LanInvitation pairing = InvitationCodec.Decode(pairRaw);
        if (!long.TryParse(pairing.ExpiresAt, out long expiresAt) ||
            expiresAt + clockSkewGraceSeconds <= nowUnix)
        {
            throw new InvitationException("This hotspot invitation has expired.");
        }

        string role = rawRole ?? RoleReceiver;
        try
        {
            return new HotspotInvitation(ssid, psk, pairing, role, sec);
        }
        catch (ArgumentException ex)
        {
            throw new InvitationException(ex.Message, ex);
        }
    }
}
