import XCTest
@testable import GlideCoreKit

final class FriendlyNameAndBridgeCodecTests: XCTestCase {

    func testMatchesCrossPlatformGoldenVectorsByteForByte() throws {
        let laptop = try GlideHotspotBridgeCodec.createSessionCredentials(
            hostDeviceName: "LAPTOP-0DL5ABDM",
            nonceOverride: "7K3M"
        )
        XCTAssertEqual(laptop.ssid, "GLIDE-BR1-7K3M-LAPTOP-0DL5ABDM")
        XCTAssertEqual(laptop.passphrase, "KVNiqgGhrigV2Yiq")
        XCTAssertEqual(laptop.hostDisplayName, "LAPTOP-0DL5ABDM")
        XCTAssertEqual(laptop.sessionNonce, "7K3M")
        XCTAssertEqual(laptop.security, GlideHotspotBridgeCodec.securityWpa2)

        let longName = try GlideHotspotBridgeCodec.createSessionCredentials(
            hostDeviceName: "My Ultra-Long Workstation Café_2026!! Name",
            nonceOverride: "7K3M"
        )
        XCTAssertEqual(longName.ssid, "GLIDE-BR1-7K3M-My-Ultra-Long-Wor")
        XCTAssertEqual(longName.passphrase, "gwTMxA4ASS2RCHH8")
        XCTAssertEqual(longName.hostDisplayName, "My-Ultra-Long-Wor")

        let blankName = try GlideHotspotBridgeCodec.createSessionCredentials(
            hostDeviceName: "   !!!   ",
            nonceOverride: "AB23"
        )
        XCTAssertEqual(blankName.ssid, "GLIDE-BR1-AB23-PC")
        XCTAssertEqual(blankName.passphrase, "FQEpx6uVYJ8ZwnvN")
        XCTAssertEqual(blankName.hostDisplayName, "PC")
    }

    func testTryParseBridgeSsidValidatesStrictWireFormat() {
        let valid = GlideHotspotBridgeCodec.tryParseBridgeSsid("GLIDE-BR1-7K3M-LAPTOP-0DL5ABDM")
        XCTAssertNotNil(valid)
        XCTAssertEqual(valid?.hostDisplayName, "LAPTOP-0DL5ABDM")
        XCTAssertEqual(valid?.sessionNonce, "7K3M")

        XCTAssertNotNil(GlideHotspotBridgeCodec.tryParseBridgeSsid("GLIDE-BR1-2345-A"))
        XCTAssertNil(GlideHotspotBridgeCodec.tryParseBridgeSsid("GLIDE-1234"))
        XCTAssertNil(GlideHotspotBridgeCodec.tryParseBridgeSsid("LAPTOP-0DL5ABDM 7510"))
        XCTAssertNil(GlideHotspotBridgeCodec.tryParseBridgeSsid("GLIDE-BR1-7K3-TOO-SHORT-NONCE"))
        XCTAssertNil(GlideHotspotBridgeCodec.tryParseBridgeSsid("GLIDE-BR1-7K3M-"))
        XCTAssertNil(GlideHotspotBridgeCodec.tryParseBridgeSsid("GLIDE-BR1-7K3M-THIS-SLUG-IS-WAY-TOO-LONG"))
        XCTAssertNil(GlideHotspotBridgeCodec.tryParseBridgeSsid("GLIDE-BR1-7K3M-Bad\nChar"))
        XCTAssertNil(GlideHotspotBridgeCodec.tryParseBridgeSsid(nil))
    }

    func testDeriveBridgePassphraseRejectsNonBridgeSsids() {
        XCTAssertThrowsError(try GlideHotspotBridgeCodec.deriveBridgePassphrase("LAPTOP-0DL5ABDM 7510"))
    }

    func testFriendlyDeviceNameResolverFormatsKnownAndOemModelCodes() {
        XCTAssertEqual(FriendlyDeviceNameResolver.formatDisplayName("CPH2371"), "OPPO Reno7 5G")
        XCTAssertEqual(FriendlyDeviceNameResolver.formatDisplayName("SM-S928B"), "Samsung Galaxy S24 Ultra")
        XCTAssertEqual(FriendlyDeviceNameResolver.formatDisplayName("2201116SG"), "Xiaomi (2201116SG)")
        XCTAssertEqual(FriendlyDeviceNameResolver.formatDisplayName("Pixel 9 Pro"), "Pixel 9 Pro")
        XCTAssertEqual(FriendlyDeviceNameResolver.formatDisplayName("   "), "Glide device")

        let peer = BonjourPeer(
            name: "CPH2371",
            endpoint: "192.168.1.5:42424",
            presenceToken: String(repeating: "a", count: 32)
        )
        XCTAssertEqual(peer.name, "CPH2371")
        XCTAssertEqual(peer.friendlyDisplayName, "OPPO Reno7 5G")
    }

    func testWifiTechnologyAdvisorParsesGenerationsAndPeerTierMismatch() {
        XCTAssertEqual(WifiTechnologyAdvisor.parseGeneration(radioType: "802.11be", band: "5 GHz"), .wifi7)
        XCTAssertEqual(WifiTechnologyAdvisor.parseGeneration(radioType: "802.11ax", band: "6 GHz"), .wifi6E)
        XCTAssertEqual(WifiTechnologyAdvisor.parseGeneration(radioType: "802.11ax", band: "5 GHz"), .wifi6)
        XCTAssertEqual(WifiTechnologyAdvisor.parseGeneration(radioType: "802.11ac", band: "5 GHz"), .wifi5)
        XCTAssertEqual(WifiTechnologyAdvisor.parseGeneration(radioType: "802.11n", band: "2.4 GHz"), .wifi4)
        XCTAssertEqual(WifiTechnologyAdvisor.parseGeneration(radioType: "802.11g", band: "2.4 GHz"), .legacy)

        let cap = WifiCapabilityProfile(
            maxGeneration: .wifi6,
            supports5Ghz: true,
            supports6Ghz: false,
            supportsDualBand: true
        )
        let assessment = WifiTechnologyAdvisor.assess(
            band: "5 GHz",
            radioType: "802.11ac",
            rssiDbm: -62,
            rxRateMbps: 866,
            txRateMbps: 866,
            adapterCapability: cap
        )
        XCTAssertEqual(assessment.activeGeneration, .wifi5)
        XCTAssertTrue(assessment.isPeerTierLimited)
        XCTAssertEqual(assessment.suitability, .recommendedMaxSpeed)
        XCTAssertEqual(assessment.suitabilityBadge, "Recommended · Short-range max speed")
        XCTAssertTrue(assessment.suitabilityGuidance.contains("Wi-Fi 6"))
        XCTAssertTrue(assessment.suitabilityGuidance.contains("Wi-Fi 5"))

        let downgrade24 = WifiTechnologyAdvisor.assessCandidate(
            band: "2.4 GHz",
            radioType: "802.11n",
            signalPercent: 84,
            hasStrong5GhzAlternative: true,
            adapterCapability: cap
        )
        XCTAssertEqual(downgrade24.suitability, .notRecommended)
        XCTAssertTrue(downgrade24.suitabilityBadge.contains("Use 5 GHz instead"))
    }
}
