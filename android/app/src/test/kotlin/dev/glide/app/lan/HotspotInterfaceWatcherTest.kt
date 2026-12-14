package dev.glide.app.lan

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class HotspotInterfaceWatcherTest {

    @Test
    fun `wifi direct p2p interfaces are never reported as external system softap`() {
        assertFalse(
            HotspotInterfaceWatcher.isExternalSoftApInterfaceName(
                rawName = "p2p-wlan0-0",
                isWifiStaEnabled = true,
                wifiApEnabled = false
            )
        )
        assertFalse(
            HotspotInterfaceWatcher.isExternalSoftApInterfaceName(
                rawName = "p2p-wlan0-0",
                isWifiStaEnabled = false,
                wifiApEnabled = true
            )
        )
        assertFalse(
            HotspotInterfaceWatcher.isExternalSoftApInterfaceName(
                rawName = "p2p0",
                isWifiStaEnabled = true,
                wifiApEnabled = false
            )
        )
        assertFalse(
            HotspotInterfaceWatcher.isExternalSoftApInterfaceName(
                rawName = "p2p0",
                isWifiStaEnabled = false,
                wifiApEnabled = true
            )
        )
    }

    @Test
    fun `explicit softap interfaces are detected regardless of sta or ap flag`() {
        assertTrue(
            HotspotInterfaceWatcher.isExternalSoftApInterfaceName(
                rawName = "swlan0",
                isWifiStaEnabled = false,
                wifiApEnabled = false
            )
        )
        assertTrue(
            HotspotInterfaceWatcher.isExternalSoftApInterfaceName(
                rawName = "ap0",
                isWifiStaEnabled = true,
                wifiApEnabled = false
            )
        )
        assertTrue(
            HotspotInterfaceWatcher.isExternalSoftApInterfaceName(
                rawName = "softap0",
                isWifiStaEnabled = true,
                wifiApEnabled = true
            )
        )
        assertTrue(
            HotspotInterfaceWatcher.isExternalSoftApInterfaceName(
                rawName = "wlan2",
                isWifiStaEnabled = true,
                wifiApEnabled = false
            )
        )
    }

    @Test
    fun `wlan0 requires wifi sta off or ap enabled to qualify as external softap`() {
        assertFalse(
            HotspotInterfaceWatcher.isExternalSoftApInterfaceName(
                rawName = "wlan0",
                isWifiStaEnabled = true,
                wifiApEnabled = false
            )
        )
        assertTrue(
            HotspotInterfaceWatcher.isExternalSoftApInterfaceName(
                rawName = "wlan0",
                isWifiStaEnabled = false,
                wifiApEnabled = false
            )
        )
        assertTrue(
            HotspotInterfaceWatcher.isExternalSoftApInterfaceName(
                rawName = "wlan0",
                isWifiStaEnabled = true,
                wifiApEnabled = true
            )
        )
    }

    @Test
    fun `cellular loopback and tunnel interfaces are excluded`() {
        assertFalse(
            HotspotInterfaceWatcher.isExternalSoftApInterfaceName(
                rawName = "rmnet_data0",
                isWifiStaEnabled = false,
                wifiApEnabled = true
            )
        )
        assertFalse(
            HotspotInterfaceWatcher.isExternalSoftApInterfaceName(
                rawName = "tun0",
                isWifiStaEnabled = false,
                wifiApEnabled = true
            )
        )
        assertFalse(
            HotspotInterfaceWatcher.isExternalSoftApInterfaceName(
                rawName = "lo",
                isWifiStaEnabled = false,
                wifiApEnabled = true
            )
        )
    }
}
