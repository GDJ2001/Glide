using System.Text.RegularExpressions;

namespace Glide.Core.Discovery;

/// <summary>
/// Display-only formatter that translates confusing OEM factory/regulatory phone model codes
/// (e.g., <c>CPH2371</c>, <c>SM-A546E</c>, <c>2201116SG</c>, <c>RMX3851</c>) into human-readable
/// labels without altering protocol names, SPKI fingerprints, or trust matching keys.
/// </summary>
public static partial class FriendlyPeerNameFormatter
{
    private static readonly Dictionary<string, string> ExactModelNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CPH2371"] = "OPPO Reno7 5G"
    };

    private static readonly (string Prefix, string FriendlyName)[] PrefixModelNames =
    [
        ("SM-S938", "Samsung Galaxy S25 Ultra"),
        ("SM-S936", "Samsung Galaxy S25+"),
        ("SM-S931", "Samsung Galaxy S25"),
        ("SM-S928", "Samsung Galaxy S24 Ultra"),
        ("SM-S926", "Samsung Galaxy S24+"),
        ("SM-S921", "Samsung Galaxy S24"),
        ("SM-S918", "Samsung Galaxy S23 Ultra"),
        ("SM-S916", "Samsung Galaxy S23+"),
        ("SM-S911", "Samsung Galaxy S23"),
        ("SM-A556", "Samsung Galaxy A55"),
        ("SM-A546", "Samsung Galaxy A54"),
        ("SM-A356", "Samsung Galaxy A35"),
        ("SM-A155", "Samsung Galaxy A15"),
        ("SM-A156", "Samsung Galaxy A15"),
        ("SM-A135", "Samsung Galaxy A13"),
        ("SM-A136", "Samsung Galaxy A13"),
        ("SM-J7", "Samsung Galaxy J7")
    ];

    [GeneratedRegex(@"^CPH\d{4}[A-Z0-9]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OppoCodeRegex();

    [GeneratedRegex(@"^RMX\d{4}[A-Z0-9]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RealmeCodeRegex();

    [GeneratedRegex(@"^SM-[A-Z]\d{3}[A-Z0-9]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SamsungCodeRegex();

    [GeneratedRegex(@"^(\d{6,8}[A-Z0-9]{1,3}|M\d{4}[A-Z]\d+[A-Z]*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex XiaomiCodeRegex();

    [GeneratedRegex(@"^V\d{4}[A-Z]?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VivoCodeRegex();

    [GeneratedRegex(@"^XT\d{4}-\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MotorolaCodeRegex();

    [GeneratedRegex(@"^XQ-[A-Z]{2}\d{2}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SonyCodeRegex();

    public static string FormatDisplayName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return "Glide device";
        }

        string trimmed = rawName.Trim();
        string upper = trimmed.ToUpperInvariant();

        if (ExactModelNames.TryGetValue(upper, out string? exact))
        {
            return exact;
        }

        foreach ((string prefix, string friendly) in PrefixModelNames)
        {
            if (upper.StartsWith(prefix, StringComparison.Ordinal))
            {
                return friendly;
            }
        }

        if (OppoCodeRegex().IsMatch(trimmed))
        {
            return $"OPPO ({upper})";
        }

        if (RealmeCodeRegex().IsMatch(trimmed))
        {
            return $"realme ({upper})";
        }

        if (SamsungCodeRegex().IsMatch(trimmed))
        {
            return $"Samsung ({upper})";
        }

        if (XiaomiCodeRegex().IsMatch(trimmed))
        {
            return $"Xiaomi ({upper})";
        }

        if (VivoCodeRegex().IsMatch(trimmed))
        {
            return $"vivo ({upper})";
        }

        if (MotorolaCodeRegex().IsMatch(trimmed))
        {
            return $"Motorola ({upper})";
        }

        if (SonyCodeRegex().IsMatch(trimmed))
        {
            return $"Sony ({upper})";
        }

        return trimmed;
    }

    public static bool IsGenericPeerDisplayName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        string trimmed = name.Trim();
        return string.Equals(trimmed, "Glide Device", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "Android", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "Remote Peer", StringComparison.OrdinalIgnoreCase);
    }

    public static string ResolveOutboundPeerDisplayName(
        string? helloAckDisplayName,
        string? trustedFallbackName,
        string? invitationName)
    {
        if (!IsGenericPeerDisplayName(helloAckDisplayName))
        {
            return FormatDisplayName(helloAckDisplayName);
        }
        if (!IsGenericPeerDisplayName(trustedFallbackName))
        {
            return FormatDisplayName(trustedFallbackName);
        }
        if (!IsGenericPeerDisplayName(invitationName))
        {
            return FormatDisplayName(invitationName);
        }
        return !string.IsNullOrWhiteSpace(helloAckDisplayName)
            ? helloAckDisplayName.Trim()
            : "Remote Peer";
    }
}
