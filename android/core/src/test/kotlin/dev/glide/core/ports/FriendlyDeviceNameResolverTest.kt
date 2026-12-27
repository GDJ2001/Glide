package dev.glide.core.ports

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class FriendlyDeviceNameResolverTest {

    @Test
    fun leavesClearUserAndMarketingNamesUntouched() {
        assertEquals("Pixel 9 Pro", FriendlyDeviceNameResolver.resolve("Pixel 9 Pro", "Google", "Pixel 9 Pro"))
        assertEquals("OPPO Reno7 5G", FriendlyDeviceNameResolver.resolve("OPPO Reno7 5G", "OPPO", "CPH2371"))
        assertEquals("My Work Phone", FriendlyDeviceNameResolver.resolve("My Work Phone", "Samsung", "SM-S928B"))
        assertFalse(FriendlyDeviceNameResolver.isConfusingModelCode("Pixel 9 Pro"))
        assertFalse(FriendlyDeviceNameResolver.isConfusingModelCode("Galaxy S24"))
    }

    @Test
    fun resolvesConfusingOemModelCodesAndGenericDefaults() {
        assertTrue(FriendlyDeviceNameResolver.isConfusingModelCode("CPH2371"))
        assertTrue(FriendlyDeviceNameResolver.isConfusingModelCode("SM-A546E"))
        assertTrue(FriendlyDeviceNameResolver.isConfusingModelCode("2201116SG"))
        assertTrue(FriendlyDeviceNameResolver.isConfusingModelCode("RMX3851"))

        assertEquals("OPPO Reno7 5G", FriendlyDeviceNameResolver.resolve("CPH2371", "OPPO", "CPH2371"))
        assertEquals("OPPO Reno7 5G", FriendlyDeviceNameResolver.resolve("Glide device", "OPPO", "CPH2371"))
        assertEquals("Samsung Galaxy A54", FriendlyDeviceNameResolver.resolve("SM-A546E", "samsung", "SM-A546E"))
        assertEquals("Samsung Galaxy S24 Ultra", FriendlyDeviceNameResolver.resolve("SM-S928B", "samsung", "SM-S928B"))
        assertEquals("Samsung Galaxy A13", FriendlyDeviceNameResolver.resolve("Android", "samsung", "SM-A135F"))
        assertEquals("Xiaomi Phone (2201116SG)", FriendlyDeviceNameResolver.resolve("2201116SG", "Xiaomi", "2201116SG"))
        assertEquals("realme Phone (RMX3851)", FriendlyDeviceNameResolver.resolve("RMX3851", "realme", "RMX3851"))
        assertEquals("OPPO Phone (CPH2581)", FriendlyDeviceNameResolver.resolve(null, "OPPO", "CPH2581"))
    }

    @Test
    fun enforcesMaxLengthAndFallsBackWhenEmpty() {
        val longName = "Very Long Custom Android Phone Display Name 2026"
        val resolved = FriendlyDeviceNameResolver.resolve(longName, "Google", "Pixel 9")
        assertTrue(resolved.length <= GlideSettings.MAX_DEVICE_NAME_LENGTH)
        assertEquals(GlideSettings.DEFAULT_DEVICE_NAME, FriendlyDeviceNameResolver.resolve(null, null, null))
    }
}
