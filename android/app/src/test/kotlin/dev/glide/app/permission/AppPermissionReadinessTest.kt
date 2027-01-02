package dev.glide.app.permission

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class AppPermissionReadinessTest {

    @Test
    fun api28_includesLocationAndOptionalCameraOnly() {
        val snapshot = evaluateAppPermissionReadiness(
            sdkInt = 28,
            hasCameraHardware = true,
            isGranted = { false },
            shouldShowRationale = { false },
            wasPreviouslyRequested = { false }
        )
        assertEquals(
            listOf(AppPermissionGroupId.NEARBY_WIRELESS, AppPermissionGroupId.CAMERA),
            snapshot.groups.map { it.id }
        )
        assertEquals(listOf(PermissionPolicy.PERMISSION_ACCESS_COARSE_LOCATION), snapshot.groups[0].permissions)
        assertTrue(snapshot.groups[0].isRequired)
        assertFalse(snapshot.groups[1].isRequired)
        assertEquals(1, snapshot.missingRequiredCount)
    }

    @Test
    fun api31_includesBluetoothAndLocation_noNotificationsOrLocalNetwork() {
        val snapshot = evaluateAppPermissionReadiness(
            sdkInt = 31,
            hasCameraHardware = true,
            isGranted = { false },
            shouldShowRationale = { false },
            wasPreviouslyRequested = { false }
        )
        assertEquals(
            listOf(AppPermissionGroupId.NEARBY_WIRELESS, AppPermissionGroupId.CAMERA),
            snapshot.groups.map { it.id }
        )
        val wireless = snapshot.groups.first()
        assertTrue(wireless.permissions.contains(PermissionPolicy.PERMISSION_BLUETOOTH_CONNECT))
        assertTrue(wireless.permissions.contains(PermissionPolicy.PERMISSION_ACCESS_FINE_LOCATION))
        assertFalse(wireless.permissions.contains(PermissionPolicy.PERMISSION_NEARBY_WIFI_DEVICES))
    }

    @Test
    fun api33_zeroLocation_includesNotificationsAndNearby() {
        val snapshot = evaluateAppPermissionReadiness(
            sdkInt = 33,
            hasCameraHardware = true,
            isGranted = { false },
            shouldShowRationale = { false },
            wasPreviouslyRequested = { false }
        )
        assertEquals(
            listOf(
                AppPermissionGroupId.NEARBY_WIRELESS,
                AppPermissionGroupId.NOTIFICATIONS,
                AppPermissionGroupId.CAMERA
            ),
            snapshot.groups.map { it.id }
        )
        assertFalse(snapshot.groups.flatMap { it.permissions }.any { it.contains("LOCATION") })
        assertEquals(2, snapshot.missingRequiredCount)
    }

    @Test
    fun api37_splitsLocalNetworkWithoutDuplicatingInNearbyWireless() {
        val snapshot = evaluateAppPermissionReadiness(
            sdkInt = 37,
            hasCameraHardware = true,
            isGranted = { false },
            shouldShowRationale = { false },
            wasPreviouslyRequested = { false }
        )
        assertEquals(
            listOf(
                AppPermissionGroupId.LOCAL_NETWORK,
                AppPermissionGroupId.NEARBY_WIRELESS,
                AppPermissionGroupId.NOTIFICATIONS,
                AppPermissionGroupId.CAMERA
            ),
            snapshot.groups.map { it.id }
        )
        val lan = snapshot.groups.first { it.id == AppPermissionGroupId.LOCAL_NETWORK }
        val nearby = snapshot.groups.first { it.id == AppPermissionGroupId.NEARBY_WIRELESS }
        assertEquals(listOf(PermissionPolicy.PERMISSION_ACCESS_LOCAL_NETWORK), lan.permissions)
        assertFalse(nearby.permissions.contains(PermissionPolicy.PERMISSION_ACCESS_LOCAL_NETWORK))
        assertEquals(3, snapshot.missingRequiredCount)
        assertEquals(
            listOf(
                PermissionPolicy.PERMISSION_ACCESS_LOCAL_NETWORK,
                PermissionPolicy.PERMISSION_BLUETOOTH_SCAN,
                PermissionPolicy.PERMISSION_BLUETOOTH_ADVERTISE,
                PermissionPolicy.PERMISSION_BLUETOOTH_CONNECT,
                PermissionPolicy.PERMISSION_NEARBY_WIFI_DEVICES,
                PermissionPolicy.PERMISSION_POST_NOTIFICATIONS,
                PermissionPolicy.PERMISSION_CAMERA
            ),
            snapshot.requestablePermissions
        )
    }

    @Test
    fun evaluatesNotAllowedPermanentlyDeniedAndGrantedStates() {
        val snapshot = evaluateAppPermissionReadiness(
            sdkInt = 37,
            hasCameraHardware = true,
            isGranted = { it == PermissionPolicy.PERMISSION_POST_NOTIFICATIONS },
            shouldShowRationale = { it == PermissionPolicy.PERMISSION_CAMERA },
            wasPreviouslyRequested = {
                it == PermissionPolicy.PERMISSION_ACCESS_LOCAL_NETWORK || it == PermissionPolicy.PERMISSION_CAMERA
            }
        )
        val lan = snapshot.groups.first { it.id == AppPermissionGroupId.LOCAL_NETWORK }
        val nearby = snapshot.groups.first { it.id == AppPermissionGroupId.NEARBY_WIRELESS }
        val notif = snapshot.groups.first { it.id == AppPermissionGroupId.NOTIFICATIONS }
        val camera = snapshot.groups.first { it.id == AppPermissionGroupId.CAMERA }

        assertEquals(AppPermissionGroupStatus.PermanentlyDenied, lan.status)
        assertEquals(AppPermissionGroupStatus.NotAllowed, nearby.status)
        assertEquals(AppPermissionGroupStatus.Granted, notif.status)
        assertEquals(AppPermissionGroupStatus.NotAllowed, camera.status)
        assertTrue(snapshot.hasPermanentlyDeniedRequired)
        assertFalse(snapshot.allMissingRequiredPermanentlyDenied)
        assertFalse(snapshot.requestablePermissions.contains(PermissionPolicy.PERMISSION_ACCESS_LOCAL_NETWORK))
        assertTrue(snapshot.requestablePermissions.contains(PermissionPolicy.PERMISSION_CAMERA))
    }

    @Test
    fun firstRunDialog_onlyAutoShowsWhenRequiredMissingAndNotDismissedAndNoShare() {
        val missingRequired = evaluateAppPermissionReadiness(
            sdkInt = 37,
            hasCameraHardware = true,
            isGranted = { it == PermissionPolicy.PERMISSION_CAMERA },
            shouldShowRationale = { false },
            wasPreviouslyRequested = { false }
        )
        assertTrue(missingRequired.shouldAutoShowFirstRunDialog(hasDismissedFirstRun = false, hasIncomingShare = false))
        assertFalse(missingRequired.shouldAutoShowFirstRunDialog(hasDismissedFirstRun = true, hasIncomingShare = false))
        assertFalse(missingRequired.shouldAutoShowFirstRunDialog(hasDismissedFirstRun = false, hasIncomingShare = true))

        val onlyOptionalCameraMissing = evaluateAppPermissionReadiness(
            sdkInt = 37,
            hasCameraHardware = true,
            isGranted = { it != PermissionPolicy.PERMISSION_CAMERA },
            shouldShowRationale = { false },
            wasPreviouslyRequested = { false }
        )
        assertTrue(onlyOptionalCameraMissing.isFullyReady)
        assertFalse(
            onlyOptionalCameraMissing.shouldAutoShowFirstRunDialog(hasDismissedFirstRun = false, hasIncomingShare = false)
        )
    }

    @Test
    fun noCameraHardware_omitsCameraGroup() {
        val snapshot = evaluateAppPermissionReadiness(
            sdkInt = 37,
            hasCameraHardware = false,
            isGranted = { true },
            shouldShowRationale = { false },
            wasPreviouslyRequested = { false }
        )
        assertFalse(snapshot.groups.any { it.id == AppPermissionGroupId.CAMERA })
        assertTrue(snapshot.isFullyReady)
    }
}
