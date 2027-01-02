package dev.glide.transport.lan.network

import android.net.wifi.p2p.WifiP2pConfig
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class LanHotspotInterfaceTest {
    @Test
    fun acceptsHotspotTetheringAndLanInterfaces() {
        assertTrue(isLocalHotspotInterfaceName("wlan0"))
        assertTrue(isLocalHotspotInterfaceName("ap0"))
        assertTrue(isLocalHotspotInterfaceName("softap0"))
        assertTrue(isLocalHotspotInterfaceName("sap0"))
        assertTrue(isLocalHotspotInterfaceName("swlan0"))
        assertTrue(isLocalHotspotInterfaceName("p2p-wlan0-0"))
        assertTrue(isLocalHotspotInterfaceName("eth0"))
        assertTrue(isLocalHotspotInterfaceName("rndis0"))
        assertTrue(isLocalHotspotInterfaceName("usb0"))
    }

    @Test
    fun rejectsCellularTunnelAndLoopbackInterfaces() {
        assertFalse(isLocalHotspotInterfaceName(""))
        assertFalse(isLocalHotspotInterfaceName("rmnet_data0"))
        assertFalse(isLocalHotspotInterfaceName("ccmni0"))
        assertFalse(isLocalHotspotInterfaceName("tun0"))
        assertFalse(isLocalHotspotInterfaceName("ppp0"))
        assertFalse(isLocalHotspotInterfaceName("clat4"))
        assertFalse(isLocalHotspotInterfaceName("dummy0"))
        assertFalse(isLocalHotspotInterfaceName("lo"))
    }

    @Test
    fun softApCandidateRecognizesWlan0OnlyWhenWifiStaDisabled() {
        assertTrue(isSoftApInterfaceCandidate("wlan0", isWifiStaEnabled = false))
        assertTrue(isSoftApInterfaceCandidate("wifi0", isWifiStaEnabled = false))
        assertFalse(isSoftApInterfaceCandidate("wlan0", isWifiStaEnabled = true))

        assertTrue(isSoftApInterfaceCandidate("ap0", isWifiStaEnabled = true))
        assertTrue(isSoftApInterfaceCandidate("softap0", isWifiStaEnabled = true))
        assertTrue(isSoftApInterfaceCandidate("swlan0", isWifiStaEnabled = true))
        assertTrue(isSoftApInterfaceCandidate("p2p-wlan0-0", isWifiStaEnabled = true))
        assertTrue(isSoftApInterfaceCandidate("wlan2", isWifiStaEnabled = true))
        assertTrue(isSoftApInterfaceCandidate("wlan_ap0", isWifiStaEnabled = true))
        assertFalse(isSoftApInterfaceCandidate("wlan1", isWifiStaEnabled = true))

        assertFalse(isSoftApInterfaceCandidate("rmnet_data0", isWifiStaEnabled = false))
        assertFalse(isSoftApInterfaceCandidate("tun0", isWifiStaEnabled = false))
        assertFalse(isSoftApInterfaceCandidate("lo", isWifiStaEnabled = false))
    }

    @Test
    fun joinTimeoutGivesUserHeadroomAndClampsToBounds() {
        assertEquals(90_000L, AndroidHotspotConnections.computeJoinTimeoutMs(1_000L, 1_120L))
        assertEquals(35_000L, AndroidHotspotConnections.computeJoinTimeoutMs(1_000L, 1_035L))
        assertEquals(15_000L, AndroidHotspotConnections.computeJoinTimeoutMs(1_000L, 1_005L))
        assertEquals(15_000L, AndroidHotspotConnections.computeJoinTimeoutMs(1_000L, 990L))
    }

    @Test
    fun p2pBandOrderPrioritizesAutoThen2GhzThen5GhzForCompatibility() {
        val bands = AndroidHotspotConnections.p2pBandOrder()
        assertEquals(
            listOf(
                WifiP2pConfig.GROUP_OWNER_BAND_AUTO,
                WifiP2pConfig.GROUP_OWNER_BAND_2GHZ,
                WifiP2pConfig.GROUP_OWNER_BAND_5GHZ
            ),
            bands
        )
    }

    @Test
    fun subnetPresenceBeacon_computesGatewayBroadcastAndRespondsOverLoopback() {
        val sampleIp = java.net.InetAddress.getByName("192.168.43.18") as java.net.Inet4Address
        assertEquals("192.168.43.1", dev.glide.transport.lan.discovery.LanSubnetPresenceBeacon.subnetGatewayDotOne(sampleIp, 24)?.hostAddress)
        assertEquals("192.168.43.255", dev.glide.transport.lan.discovery.LanSubnetPresenceBeacon.subnetDirectedBroadcast(sampleIp, 24)?.hostAddress)

        val scope = LanNetworkScope(null).also {
            val loopback = java.net.InetAddress.getByName("127.0.0.1")
            it.updateNetworkStateForTesting(
                LanNetworkState.Available(
                    network = null,
                    localAddresses = listOf(loopback),
                    subnets = listOf(SubnetPrefix(loopback, 8)),
                    generation = 3L
                )
            )
        }
        val responder = dev.glide.transport.lan.discovery.LanSubnetPresenceBeacon(
            networkScope = scope,
            allowLoopbackForTesting = true,
            beaconPort = 0
        )
        val probe = dev.glide.transport.lan.discovery.LanSubnetPresenceBeacon(
            networkScope = scope,
            allowLoopbackForTesting = true,
            beaconPort = 0
        )
        try {
            val pid = "00112233445566778899aabbccddeeff"
            responder.startAdvertising(
                deviceName = "Samsung J7",
                localPort = 49152,
                presenceId = pid,
                supportsTrustedReconnect = true
            )
            assertTrue(responder.activeResponderPort > 0)
            val found = kotlinx.coroutines.runBlocking {
                probe.probeOnce(timeoutMs = 1_500L, targetPortOverride = responder.activeResponderPort)
            }
            assertEquals(1, found.size)
            assertEquals("Samsung J7", found.single().displayName)
            assertEquals(49152, found.single().port)
            assertEquals(pid, found.single().presenceId)
        } finally {
            probe.close()
            responder.close()
            scope.close()
        }
    }

    @Test
    fun refreshExtraLocalInterfaces_preservesActiveGenerationAndPromotesWhenAvailable() {
        val scope = LanNetworkScope(null)
        try {
            val loopback = java.net.InetAddress.getByName("127.0.0.1")
            scope.updateNetworkStateForTesting(
                LanNetworkState.Available(
                    network = null,
                    localAddresses = listOf(loopback),
                    subnets = listOf(SubnetPrefix(loopback, 8)),
                    generation = 7L
                )
            )
            val refreshed = scope.refreshExtraLocalInterfaces() as LanNetworkState.Available
            assertEquals(7L, refreshed.generation)
            assertTrue(refreshed.localAddresses.contains(loopback))
        } finally {
            scope.close()
        }
    }

    @Test
    fun hotspotBleSignaler_encodesCompactMetadataSafely() {
        val tag = byteArrayOf(0x11, 0x22, 0x33, 0x44)
        val encoded = dev.glide.transport.lan.discovery.HotspotBleSignaler.encodeScanMeta(
            hasHotspotCredentials = true,
            sessionTag = tag,
            senderName = "Galaxy A54 Ultra Long Name Beyond Limit"
        )
        assertTrue(encoded.size <= 24)
        val decoded = dev.glide.transport.lan.discovery.HotspotBleSignaler.decodeScanMeta(encoded)
        assertEquals(true, decoded?.hasHotspotCredentials)
        assertEquals("11223344", decoded?.sessionTagHex)
        assertTrue((decoded?.senderName?.length ?: 0) > 0)

        // Verify >512B invitation payloads split cleanly into <= 242B single-MTU-friendly chunks.
        val largeUri = "glide://hotspot/v1#" + "A".repeat(740)
        val chunks = dev.glide.transport.lan.discovery.HotspotBleSignaler.encodeChunks(largeUri.toByteArray())
        assertEquals(4, chunks.size)
        assertTrue(chunks.all { it.size <= 242 })
        val reassembled = ByteArray(chunks.sumOf { it.size - 2 })
        var cursor = 0
        for ((idx, chunk) in chunks.withIndex()) {
            assertEquals(idx, chunk[0].toInt() and 0xFF)
            assertEquals(chunks.size, chunk[1].toInt() and 0xFF)
            System.arraycopy(chunk, 2, reassembled, cursor, chunk.size - 2)
            cursor += chunk.size - 2
        }
        assertEquals(largeUri, String(reassembled))
    }

    @Test
    fun directP2pSsidDetectsWifiDirectNetworksOnly() {
        assertTrue(AndroidHotspotConnections.isDirectP2pSsid("DIRECT-GL-123456"))
        assertFalse(AndroidHotspotConnections.isDirectP2pSsid("AndroidShare_1637"))
        assertFalse(AndroidHotspotConnections.isDirectP2pSsid(""))
    }

    @Test
    fun hotspotHostStrategyPrefersLocalOnlySoftApWithConcurrencyAndP2pFallbackOtherwise() {
        assertEquals(
            AndroidHotspotConnections.HotspotHostStrategy.LOCAL_ONLY_THEN_P2P,
            AndroidHotspotConnections.selectHotspotHostStrategy(
                sdkInt = 37,
                wifiEnabled = true,
                staApConcurrencySupported = true
            )
        )
        assertEquals(
            AndroidHotspotConnections.HotspotHostStrategy.LOCAL_ONLY_THEN_P2P,
            AndroidHotspotConnections.selectHotspotHostStrategy(
                sdkInt = 30,
                wifiEnabled = true,
                staApConcurrencySupported = true
            )
        )
        assertEquals(
            AndroidHotspotConnections.HotspotHostStrategy.P2P_THEN_LOCAL_ONLY,
            AndroidHotspotConnections.selectHotspotHostStrategy(
                sdkInt = 30,
                wifiEnabled = true,
                staApConcurrencySupported = false
            )
        )
        assertEquals(
            AndroidHotspotConnections.HotspotHostStrategy.P2P_THEN_LOCAL_ONLY,
            AndroidHotspotConnections.selectHotspotHostStrategy(
                sdkInt = 29,
                wifiEnabled = true,
                staApConcurrencySupported = true
            )
        )
        assertEquals(
            AndroidHotspotConnections.HotspotHostStrategy.LOCAL_ONLY_ONLY,
            AndroidHotspotConnections.selectHotspotHostStrategy(
                sdkInt = 37,
                wifiEnabled = false,
                staApConcurrencySupported = true
            )
        )
    }

    @Test
    fun persistentBridgeClientSurvivesTransferTeardownUntilCancelJoin() {
        var releaseCount = 0
        val ssid = "GLIDE-BR1-HC89-LAPTOP-H99OPQFQ"
        AndroidHotspotConnections.setPersistentBridgeClientForTesting(ssid, release = { releaseCount++ })
        try {
            assertTrue(AndroidHotspotConnections.hasPersistentBridgeClient())
            assertEquals(ssid, AndroidHotspotConnections.activePersistentBridgeSsid.value)

            // Transfer start/end and screen dismiss must not drop a persistent Hotspot Share bridge.
            val leaseRelease = AndroidHotspotConnections.claimClientLease()
            leaseRelease()
            AndroidHotspotConnections.releaseClaimedClient()
            AndroidHotspotConnections.closeUnclaimed()

            assertEquals(0, releaseCount)
            assertTrue(AndroidHotspotConnections.hasPersistentBridgeClient())
            assertEquals(ssid, AndroidHotspotConnections.activePersistentBridgeSsid.value)

            // Only explicit Disconnect (cancelJoin) tears down the persistent bridge.
            AndroidHotspotConnections.cancelJoin()
            assertEquals(1, releaseCount)
            assertFalse(AndroidHotspotConnections.hasPersistentBridgeClient())
            assertEquals(null, AndroidHotspotConnections.activePersistentBridgeSsid.value)
        } finally {
            AndroidHotspotConnections.cancelJoin()
        }
    }

    @Test
    fun enrichEndpointsWithActiveGateway_prependsLiveHotspotGatewayAheadOfRouterEndpoints() {
        AndroidHotspotConnections.setPersistentBridgeClientForTesting(
            ssid = "GLIDE-BR1-HC89-LAPTOP",
            release = {},
            gatewayAddress = "192.168.137.1"
        )
        try {
            val routerOnly = listOf(dev.glide.core.pairing.LanEndpoint("192.168.0.105", 42424))
            val enriched = AndroidHotspotConnections.enrichEndpointsWithActiveGateway(routerOnly)
            assertEquals(
                listOf(
                    dev.glide.core.pairing.LanEndpoint("192.168.137.1", 42424),
                    dev.glide.core.pairing.LanEndpoint("192.168.0.105", 42424)
                ),
                enriched
            )
        } finally {
            AndroidHotspotConnections.cancelJoin()
        }
    }

    @Test
    fun hotspotBleSignaler_encodesRoleFlags_decodesG2PhoneBeacon_andDeduplicatesAddressPlaceholder() {
        val tag = byteArrayOf(0xAA.toByte(), 0xBB.toByte(), 0xCC.toByte(), 0xDD.toByte())
        for (role in listOf(
            dev.glide.core.pairing.HotspotInvitationCodec.ROLE_SENDER,
            dev.glide.core.pairing.HotspotInvitationCodec.ROLE_RECEIVER,
            dev.glide.core.pairing.HotspotInvitationCodec.ROLE_PAIR_ONLY
        )) {
            val encoded = dev.glide.transport.lan.discovery.HotspotBleSignaler.encodeScanMeta(
                hasHotspotCredentials = true,
                sessionTag = tag,
                senderName = "REDMI Note 17 5G",
                hostRole = role
            )
            val decoded = dev.glide.transport.lan.discovery.HotspotBleSignaler.decodeScanMeta(encoded)
            assertEquals(role, decoded?.hostRole)
            assertEquals(true, decoded?.hasHotspotCredentials)
            assertEquals("aabbccdd", decoded?.sessionTagHex)
        }

        val pcSsid = dev.glide.transport.lan.discovery.HotspotBleSignaler.decodeSuperGlideSsidBeacon(
            "G17K3MLAPTOP-HOST".encodeToByteArray()
        )
        assertEquals("GLIDE-BR1-7K3M-LAPTOP-HOST", pcSsid)
        val encodedPc = dev.glide.transport.lan.discovery.HotspotBleSignaler.encodeSuperGlideSsidBeacon(pcSsid)
        assertEquals("G17K3MLAPTOP-HOST", encodedPc?.decodeToString())
        assertEquals(pcSsid, encodedPc?.let { dev.glide.transport.lan.discovery.HotspotBleSignaler.decodeSuperGlideSsidBeacon(it) })

        val phoneSsid = dev.glide.transport.lan.discovery.HotspotBleSignaler.decodeSuperGlideSsidBeacon(
            "G28K4POPPO-Reno7".encodeToByteArray()
        )
        assertEquals("DIRECT-GL-8K4P-OPPO-Reno7", phoneSsid)
        val encodedPhone = dev.glide.transport.lan.discovery.HotspotBleSignaler.encodeSuperGlideSsidBeacon(phoneSsid)
        assertEquals("G28K4POPPO-Reno7", encodedPhone?.decodeToString())
        assertEquals(phoneSsid, encodedPhone?.let { dev.glide.transport.lan.discovery.HotspotBleSignaler.decodeSuperGlideSsidBeacon(it) })

        // Verify ADV_IND placeholder + SCAN_RSP meta collapse into 1 entry for the same BLE address.
        val hostsByKey = LinkedHashMap<String, dev.glide.transport.lan.discovery.DiscoveredHotspotHost>()
        dev.glide.transport.lan.discovery.HotspotBleSignaler.upsertDiscoveredHostIntoMap(
            hostsByKey = hostsByKey,
            hostedSessionTagHex = null,
            address = "11:22:33:44:55:66",
            parsedMeta = null,
            rssi = -65,
            nowMs = 1_000L
        )
        assertEquals(1, hostsByKey.size)

        val meta = dev.glide.transport.lan.discovery.HotspotBleSignaler.ParsedMeta(
            hasHotspotCredentials = true,
            sessionTagHex = "deadbeef",
            senderName = "REDMI Note 17 5G",
            hostRole = dev.glide.core.pairing.HotspotInvitationCodec.ROLE_PAIR_ONLY
        )
        dev.glide.transport.lan.discovery.HotspotBleSignaler.upsertDiscoveredHostIntoMap(
            hostsByKey = hostsByKey,
            hostedSessionTagHex = null,
            address = "11:22:33:44:55:66",
            parsedMeta = meta,
            rssi = -54,
            nowMs = 1_100L
        )
        assertEquals(1, hostsByKey.size)
        assertEquals("REDMI Note 17 5G", hostsByKey.values.single().senderName)
        assertEquals(
            dev.glide.core.pairing.HotspotInvitationCodec.ROLE_PAIR_ONLY,
            hostsByKey.values.single().hostRole
        )

        // Subsequent ADV_IND without meta refreshes RSSI in place instead of adding a duplicate.
        dev.glide.transport.lan.discovery.HotspotBleSignaler.upsertDiscoveredHostIntoMap(
            hostsByKey = hostsByKey,
            hostedSessionTagHex = null,
            address = "11:22:33:44:55:66",
            parsedMeta = null,
            rssi = -50,
            nowMs = 1_200L
        )
        assertEquals(1, hostsByKey.size)
        assertEquals(-50, hostsByKey.values.single().rssi)
    }

    @Test
    fun subnetPresenceBeacon_recordsValidRecentQueriersAndPrunesExpiredEntries() {
        val scope = LanNetworkScope(null)
        val beacon = dev.glide.transport.lan.discovery.LanSubnetPresenceBeacon(
            networkScope = scope,
            allowLoopbackForTesting = true,
            beaconPort = 0
        )
        try {
            beacon.recordRecentQuerier("10.124.192.136", nowMs = 10_000L)
            beacon.recordRecentQuerier("not-an-ip", nowMs = 10_000L)
            beacon.recordRecentQuerier("192.168.49.42", nowMs = 20_000L)
            assertEquals(
                listOf("10.124.192.136", "192.168.49.42"),
                beacon.getRecentQueriersSnapshot(nowMs = 30_000L)
            )
            assertEquals(
                listOf("192.168.49.42"),
                beacon.getRecentQueriersSnapshot(nowMs = 75_000L)
            )
        } finally {
            beacon.close()
            scope.close()
        }
    }

    @Test
    fun isEphemeralHotspotSsid_matchesOnlyGlideAndAndroidShare() {
        val ephemeral = listOf(
            "GLIDE-BR1-S7GG-LAPTOP-H99OPQFQ",
            "DIRECT-GL-KDDV-REDMI-Note-17-5G",
            "GLIDE-ABCD",
            "AndroidShare_9683",
            "DIRECT-12-GLIDE"
        )
        ephemeral.forEach { ssid ->
            assertTrue("Expected ephemeral: $ssid", dev.glide.core.pairing.GlideHotspotBridgeCodec.isEphemeralHotspotSsid(ssid))
        }

        val userOwned = listOf(
            "Windows",
            "GDJ Hotspot",
            "17",
            "OPPO Reno7 5G",
            "GDJ Network 5GHz",
            "LAPTOP-0DL5ABDM 7510",
            "",
            null
        )
        userOwned.forEach { ssid ->
            assertFalse("Expected non-ephemeral: $ssid", dev.glide.core.pairing.GlideHotspotBridgeCodec.isEphemeralHotspotSsid(ssid))
        }
    }
}
