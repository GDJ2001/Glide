package dev.glide.app.navigation

import androidx.navigation3.runtime.NavBackStack
import androidx.navigation3.runtime.NavKey
import dev.glide.core.domain.BatchId

/** A saved-device send starts trusted reconnect immediately; only quick sharing opens discovery. */
internal fun nextRouteForPreparedSend(
    batchId: BatchId,
    pairedPeerFingerprintHex: String?,
    sourceHandles: List<String>,
    startTrustedSender: (BatchId, String) -> Unit
): GlideRoute {
    if (pairedPeerFingerprintHex != null) {
        startTrustedSender(batchId, pairedPeerFingerprintHex)
        return GlideRoute.Transfer(
            sessionId = "trusted-send-${java.util.UUID.randomUUID()}",
            batchId = batchId.value,
            pairedPeerFingerprintHex = pairedPeerFingerprintHex
        )
    }
    return GlideRoute.Discovery(batchId = batchId.value, sourceHandles = sourceHandles)
}

/** Ensures [GlideRoute.Home] is always anchored at index 0 of the navigation stack. */
internal fun ensureHomeRoot(backStack: NavBackStack<NavKey>) {
    if (backStack.isEmpty()) {
        backStack.add(GlideRoute.Home)
    } else if (backStack.first() !is GlideRoute.Home) {
        backStack.add(0, GlideRoute.Home)
    }
}

/** Pops one destination, or guarantees [GlideRoute.Home] is anchored if no prior entry existed. */
internal fun navigateBackOrHome(backStack: NavBackStack<NavKey>): Boolean {
    ensureHomeRoot(backStack)
    return if (backStack.size > 1) {
        backStack.removeAt(backStack.lastIndex)
        true
    } else {
        false
    }
}

/** Clears all workflow destinations above [GlideRoute.Home], guaranteeing Home is active. */
internal fun popToHome(backStack: NavBackStack<NavKey>) {
    ensureHomeRoot(backStack)
    while (backStack.size > 1) {
        backStack.removeAt(backStack.lastIndex)
    }
}

/**
 * Navigates to an incoming intent route while keeping [GlideRoute.Home] anchored at index 0.
 * Incoming [GlideRoute.Selection] routes (e.g. Android Share Sheet) replace prior workflow
 * entries above Home so repeated shares never stack duplicate Selection screens.
 */
internal fun pushIncomingShareRoute(
    backStack: NavBackStack<NavKey>,
    incomingRoute: GlideRoute
) {
    ensureHomeRoot(backStack)
    if (incomingRoute is GlideRoute.Selection) {
        popToHome(backStack)
        backStack.add(incomingRoute)
    } else if (backStack.lastOrNull() != incomingRoute) {
        backStack.add(incomingRoute)
    }
}

/** A completed send returns to its file list, never to the QR scanner underneath it. */
internal fun returnToFileSelectionAfterSend(
    backStack: NavBackStack<NavKey>,
    transferRoute: GlideRoute.Transfer,
    sourceUris: List<String> = emptyList()
): Boolean {
    if (backStack.lastOrNull() != transferRoute) return false

    ensureHomeRoot(backStack)
    val selectionIndex = backStack.indexOfLast { it is GlideRoute.Selection }
    if (selectionIndex >= 0) {
        while (backStack.lastIndex > selectionIndex) backStack.removeAt(backStack.lastIndex)
    } else {
        popToHome(backStack)
        backStack.add(GlideRoute.Selection(sourceUris))
    }
    return true
}
