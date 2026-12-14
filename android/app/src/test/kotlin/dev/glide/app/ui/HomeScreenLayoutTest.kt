package dev.glide.app.ui

import androidx.compose.ui.unit.dp
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class HomeScreenLayoutTest {

    @Test
    fun shouldUseSideBySideHomeActions_consistentAcrossPhoneDensitiesAndFontScales() {
        // OPPO (360dp total -> 320dp content width, 1.0x font scale)
        assertTrue(shouldUseSideBySideHomeActions(maxWidth = 320.dp, fontScale = 1.0f))

        // Xiaomi (384dp total -> 344dp content width, 1.15x OEM default font scale)
        assertTrue(shouldUseSideBySideHomeActions(maxWidth = 344.dp, fontScale = 1.15f))

        // Compact phone with large font
        assertTrue(shouldUseSideBySideHomeActions(maxWidth = 280.dp, fontScale = 1.3f))

        // Standard phone with 1.5x font scale
        assertTrue(shouldUseSideBySideHomeActions(maxWidth = 320.dp, fontScale = 1.5f))
    }

    @Test
    fun shouldUseSideBySideHomeActions_stacksAtExtremeAccessibilityFontScalesAndNarrowSplitScreens() {
        assertFalse(shouldUseSideBySideHomeActions(maxWidth = 320.dp, fontScale = 1.6f))
        assertFalse(shouldUseSideBySideHomeActions(maxWidth = 320.dp, fontScale = 2.0f))
        assertFalse(shouldUseSideBySideHomeActions(maxWidth = 200.dp, fontScale = 1.0f))
    }
}
