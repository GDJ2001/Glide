package dev.glide.transport.lan.tls

import dev.glide.transport.lan.LanConnectionException
import dev.glide.transport.lan.LanConnectionFailure
import dev.glide.transport.lan.network.LanNetworkScope
import dev.glide.transport.lan.network.LanNetworkState
import dev.glide.transport.lan.network.SubnetPrefix
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.InetAddress

class PinnedTlsConnectorSoftApRefreshTest {

    @Test
    fun connect_refreshesExtraLocalInterfacesBeforeRejectingOffLink() {
        val softApLocal = InetAddress.getByName("10.124.192.213")
        val target = InetAddress.getByName("10.124.192.136")
        var refreshCalls = 0

        val scope = object : LanNetworkScope(null, null) {
            override fun refreshExtraLocalInterfaces(): LanNetworkState {
                refreshCalls++
                val refreshed = LanNetworkState.Available(
                    network = null,
                    localAddresses = listOf(softApLocal),
                    subnets = listOf(SubnetPrefix(softApLocal, 24)),
                    generation = 2L
                )
                updateNetworkStateForTesting(refreshed)
                return refreshed
            }
        }
        scope.updateNetworkStateForTesting(
            LanNetworkState.Available(
                network = null,
                localAddresses = listOf(InetAddress.getByName("192.168.1.5")),
                subnets = listOf(SubnetPrefix(InetAddress.getByName("192.168.1.5"), 24)),
                generation = 1L
            )
        )

        try {
            val connector = PinnedTlsConnector(networkScope = scope, connectTimeoutMs = 150, handshakeTimeoutMs = 150)
            var threwOffLink = false
            try {
                connector.connect(
                    address = target,
                    port = 1,
                    expectedSpkiSha256Hex = null,
                    explicitSubnets = null,
                    connectTimeoutOverrideMs = 150
                )
            } catch (e: LanConnectionException) {
                if (e.failure is LanConnectionFailure.OffLinkDestination) {
                    threwOffLink = true
                }
            } catch (_: Exception) {
                // Expected: non-OffLink connection/bind failure after passing on-link validation.
            }

            assertTrue("Expected PinnedTlsConnector to call refreshExtraLocalInterfaces()", refreshCalls >= 1)
            assertFalse("Expected SoftAP subnet refresh to prevent OffLinkDestination rejection", threwOffLink)
        } finally {
            scope.close()
        }
    }
}
