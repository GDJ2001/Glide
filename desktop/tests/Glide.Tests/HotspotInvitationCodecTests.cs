using System.Globalization;
using Glide.Core.Pairing;
using Xunit;

namespace Glide.Tests;

public sealed class HotspotInvitationCodecTests
{
    private static LanInvitation SampleLanInvitation(DateTimeOffset? expiresAt = null)
    {
        long exp = (expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(5)).ToUnixTimeSeconds();
        return new LanInvitation(
            invitationId: "11111111-1111-4111-8111-111111111111",
            presence: "0123456789abcdef0123456789abcdef",
            name: "Laptop-Host",
            platform: "windows",
            endpoints: [new LanEndpoint("192.168.137.1", 45847)],
            spkiSha256: new string('a', 64),
            token: new string('B', 43),
            expiresAt: exp.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void EncodeDecode_RoundTripsAndDecodeAnyRoutesAllSchemes()
    {
        LanInvitation lan = SampleLanInvitation();
        var original = new HotspotInvitation(
            ssid: "Glide-SoftAP",
            passphrase: "glide-pass-123",
            pairing: lan,
            hostRole: HotspotInvitationCodec.RoleSender,
            security: HotspotInvitationCodec.SecurityWpa2);

        string uri = HotspotInvitationCodec.Encode(original);
        Assert.StartsWith(HotspotInvitationCodec.Prefix, uri, StringComparison.Ordinal);

        HotspotInvitation decoded = HotspotInvitationCodec.Decode(uri);
        Assert.Equal(original.Ssid, decoded.Ssid);
        Assert.Equal(original.Passphrase, decoded.Passphrase);
        Assert.Equal(original.HostRole, decoded.HostRole);
        Assert.Equal(original.Security, decoded.Security);
        Assert.Equal(original.Pairing.InvitationId, decoded.Pairing.InvitationId);
        Assert.Equal(original.Pairing.Presence, decoded.Pairing.Presence);
        Assert.Equal(original.Pairing.Name, decoded.Pairing.Name);
        Assert.Equal(original.Pairing.Platform, decoded.Pairing.Platform);
        Assert.Equal(original.Pairing.SpkiSha256, decoded.Pairing.SpkiSha256);
        Assert.Equal(original.Pairing.Token, decoded.Pairing.Token);
        Assert.Equal(original.Pairing.Endpoints, decoded.Pairing.Endpoints);

        ParsedGlideInvitation parsedHotspot = InvitationCodec.DecodeAny(uri);
        var hotspotVariant = Assert.IsType<ParsedGlideInvitation.HotspotV1>(parsedHotspot);
        Assert.Equal(original.Ssid, hotspotVariant.Invitation.Ssid);
        Assert.Equal(original.Pairing.InvitationId, hotspotVariant.Invitation.Pairing.InvitationId);

        string v1Uri = InvitationCodec.Encode(lan);
        Assert.IsType<ParsedGlideInvitation.TransferV1>(InvitationCodec.DecodeAny(v1Uri));

        var v2 = LanPairV2Invitation.CreateFresh(
            presence: "0123456789abcdef0123456789abcdef",
            name: "Phone",
            platform: "android",
            endpoints: [new LanEndpoint("192.168.43.1", 45847)],
            spkiSha256: new string('b', 64));
        Assert.IsType<ParsedGlideInvitation.PairOnlyV2>(InvitationCodec.DecodeAny(InvitationCodec.EncodePairV2(v2)));

        HotspotInvitation pairOnlyHotspot = HotspotInvitation.ForPairOnly(
            ssid: "GLIDE-BR1-7K3M-LAPTOP",
            passphrase: "glide-bridge-psk-99",
            pairOnlyPairing: v2,
            security: HotspotInvitationCodec.SecurityWpa2);
        string pairOnlyHotspotUri = HotspotInvitationCodec.Encode(pairOnlyHotspot);
        Assert.StartsWith(HotspotInvitationCodec.Prefix, pairOnlyHotspotUri, StringComparison.Ordinal);

        HotspotInvitation decodedPairOnly = HotspotInvitationCodec.Decode(pairOnlyHotspotUri);
        Assert.True(decodedPairOnly.IsPairOnly);
        Assert.Equal(HotspotInvitationCodec.RolePairOnly, decodedPairOnly.HostRole);
        Assert.Equal("GLIDE-BR1-7K3M-LAPTOP", decodedPairOnly.Ssid);
        Assert.Equal("glide-bridge-psk-99", decodedPairOnly.Passphrase);
        Assert.NotNull(decodedPairOnly.PairOnlyPairing);
        Assert.Equal(v2.InvitationId, decodedPairOnly.InvitationId);
        Assert.Equal("Phone", decodedPairOnly.PeerDisplayName);
        Assert.Equal(v2.Endpoints, decodedPairOnly.TargetEndpoints);

        var anyPairOnly = Assert.IsType<ParsedGlideInvitation.HotspotV1>(InvitationCodec.DecodeAny(pairOnlyHotspotUri));
        Assert.True(anyPairOnly.Invitation.IsPairOnly);
    }

    [Fact]
    public void HotspotValidation_RejectsBadInputsAndExpiredInvites()
    {
        LanInvitation fresh = SampleLanInvitation();
        Assert.Throws<ArgumentException>(() =>
            new HotspotInvitation("TooLongSsidExceedingThirtyThreeBytes!", "valid-pass-123", fresh));
        Assert.Throws<ArgumentException>(() =>
            new HotspotInvitation("Glide-AP", "short", fresh, security: HotspotInvitationCodec.SecurityWpa2));
        Assert.Throws<ArgumentException>(() =>
            new HotspotInvitation("Glide-Open", "non-empty", fresh, security: HotspotInvitationCodec.SecurityOpen));

        var validOpen = new HotspotInvitation("Glide-Open", "", fresh, security: HotspotInvitationCodec.SecurityOpen);
        Assert.Equal(HotspotInvitationCodec.SecurityOpen, validOpen.Security);

        string expiredUri = HotspotInvitationCodec.Encode(new HotspotInvitation("Glide-AP", "glide-pass-123", fresh));
        Assert.Throws<InvitationException>(() =>
            HotspotInvitationCodec.Decode(expiredUri, now: DateTimeOffset.UtcNow.AddMinutes(10)));

        string duplicateJson = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes(
                $"{{\"v\":1,\"ssid\":\"A\",\"ssid\":\"B\",\"psk\":\"12345678\",\"pair\":\"{InvitationCodec.Encode(fresh)}\"}}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Throws<InvitationException>(() =>
            HotspotInvitationCodec.Decode(HotspotInvitationCodec.Prefix + duplicateJson));
    }
}
