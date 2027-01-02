package dev.glide.app.permission

import android.os.Build

enum class AppPermissionGroupId {
    LOCAL_NETWORK,
    NEARBY_WIRELESS,
    NOTIFICATIONS,
    CAMERA
}

enum class AppPermissionGroupStatus {
    Granted,
    NotAllowed,
    PermanentlyDenied
}

data class AppPermissionGroupState(
    val id: AppPermissionGroupId,
    val title: String,
    val description: String,
    val permissions: List<String>,
    val missingPermissions: List<String>,
    val isRequired: Boolean,
    val status: AppPermissionGroupStatus
) {
    val isGranted: Boolean get() = status == AppPermissionGroupStatus.Granted
}

data class AppPermissionReadinessSnapshot(
    val groups: List<AppPermissionGroupState>
) {
    val requiredGroups: List<AppPermissionGroupState>
        get() = groups.filter { it.isRequired }

    val missingRequiredGroups: List<AppPermissionGroupState>
        get() = groups.filter { it.isRequired && !it.isGranted }

    val missingOptionalGroups: List<AppPermissionGroupState>
        get() = groups.filter { !it.isRequired && !it.isGranted }

    val missingRequiredCount: Int
        get() = missingRequiredGroups.size

    val isFullyReady: Boolean
        get() = missingRequiredGroups.isEmpty()

    /**
     * Distinct missing permissions that can still be requested through the Android OS dialog.
     * Required groups are ordered ahead of optional groups (Camera last).
     */
    val requestablePermissions: List<String>
        get() = (missingRequiredGroups + missingOptionalGroups)
            .filter { it.status == AppPermissionGroupStatus.NotAllowed }
            .flatMap { it.missingPermissions }
            .distinct()

    val hasPermanentlyDeniedRequired: Boolean
        get() = missingRequiredGroups.any { it.status == AppPermissionGroupStatus.PermanentlyDenied }

    val allMissingRequiredPermanentlyDenied: Boolean
        get() = missingRequiredGroups.isNotEmpty() &&
            missingRequiredGroups.all { it.status == AppPermissionGroupStatus.PermanentlyDenied }

    val missingRequiredSummary: String
        get() = missingRequiredGroups.joinToString(", ") { it.title }

    fun shouldAutoShowFirstRunDialog(
        hasDismissedFirstRun: Boolean,
        hasIncomingShare: Boolean
    ): Boolean = !isFullyReady && !hasDismissedFirstRun && !hasIncomingShare
}

/**
 * Pure SDK-aware evaluator summarizing all Android runtime permission groups Glide uses
 * without modifying or loosening existing [PermissionPolicy] contracts.
 *
 * Media preview permissions stay strictly point-of-use and are intentionally excluded here.
 */
fun evaluateAppPermissionReadiness(
    sdkInt: Int = Build.VERSION.SDK_INT,
    hasCameraHardware: Boolean = true,
    isGranted: (String) -> Boolean,
    shouldShowRationale: (String) -> Boolean,
    wasPreviouslyRequested: (String) -> Boolean
): AppPermissionReadinessSnapshot {
    fun buildGroup(
        id: AppPermissionGroupId,
        title: String,
        description: String,
        permissions: List<String>,
        isRequired: Boolean
    ): AppPermissionGroupState {
        val missing = permissions.filterNot(isGranted)
        val status = when {
            missing.isEmpty() -> AppPermissionGroupStatus.Granted
            missing.any { wasPreviouslyRequested(it) && !shouldShowRationale(it) } ->
                AppPermissionGroupStatus.PermanentlyDenied
            else -> AppPermissionGroupStatus.NotAllowed
        }
        return AppPermissionGroupState(
            id = id,
            title = title,
            description = description,
            permissions = permissions,
            missingPermissions = missing,
            isRequired = isRequired,
            status = status
        )
    }

    val groups = buildList {
        val lanPermissions = PermissionPolicy.lanTransferPermissions(sdkInt)
        if (lanPermissions.isNotEmpty()) {
            add(
                buildGroup(
                    id = AppPermissionGroupId.LOCAL_NETWORK,
                    title = "Local network",
                    description = "Wi-Fi & router sharing",
                    permissions = lanPermissions,
                    isRequired = true
                )
            )
        }

        val nearbyPermissions = PermissionPolicy.nearbyTransferPermissions(sdkInt)
            .filterNot { it == PermissionPolicy.PERMISSION_ACCESS_LOCAL_NETWORK }
        if (nearbyPermissions.isNotEmpty()) {
            val title = when {
                sdkInt >= 33 -> "Nearby devices"
                sdkInt >= 31 -> "Bluetooth & location"
                else -> "Location"
            }
            val description = when {
                sdkInt >= 33 -> "Hotspot Share & Bluetooth"
                else -> "Nearby device discovery"
            }
            add(
                buildGroup(
                    id = AppPermissionGroupId.NEARBY_WIRELESS,
                    title = title,
                    description = description,
                    permissions = nearbyPermissions,
                    isRequired = true
                )
            )
        }

        val notificationPermissions = PermissionPolicy.notificationPermissions(sdkInt)
        if (notificationPermissions.isNotEmpty()) {
            add(
                buildGroup(
                    id = AppPermissionGroupId.NOTIFICATIONS,
                    title = "Notifications",
                    description = "Live transfer status",
                    permissions = notificationPermissions,
                    isRequired = true
                )
            )
        }

        if (hasCameraHardware) {
            add(
                buildGroup(
                    id = AppPermissionGroupId.CAMERA,
                    title = "Camera",
                    description = "Optional · QR code scan",
                    permissions = PermissionPolicy.scanQrPermissions(),
                    isRequired = false
                )
            )
        }
    }

    return AppPermissionReadinessSnapshot(groups = groups)
}
