package dev.glide.app.ui.permission

import android.app.Activity
import android.content.Context
import android.content.ContextWrapper
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.provider.Settings
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.filled.Notifications
import androidx.compose.material.icons.filled.QrCodeScanner
import androidx.compose.material.icons.filled.Security
import androidx.compose.material.icons.filled.Wifi
import androidx.compose.material.icons.filled.WifiTethering
import androidx.compose.material3.Button
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.core.app.ActivityCompat
import androidx.lifecycle.compose.LifecycleResumeEffect
import dev.glide.app.permission.AppPermissionGroupId
import dev.glide.app.permission.AppPermissionGroupState
import dev.glide.app.permission.AppPermissionGroupStatus
import dev.glide.app.permission.AppPermissionReadinessSnapshot
import dev.glide.app.permission.PermissionPolicy
import dev.glide.app.permission.evaluateAppPermissionReadiness
import dev.glide.designsystem.PrimaryButtonShape

internal object PermissionRequestHistoryStore {
    private const val PREFS_NAME = "glide_permission_setup_prefs"
    private const val KEY_REQUESTED = "requested_permissions"

    /**
     * Tracks whether the startup permission popup was dismissed during the current app process
     * session. Using session scope avoids placing any permanent banner on Home while still
     * reminding the user cleanly on the next cold launch if required permissions remain missing.
     */
    @Volatile
    var dismissedInCurrentSession: Boolean = false

    private fun prefs(context: Context) =
        context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    fun wasRequested(context: Context, permission: String): Boolean {
        val stored = prefs(context).getStringSet(KEY_REQUESTED, emptySet()) ?: emptySet()
        return permission in stored
    }

    fun markRequested(context: Context, permissions: Collection<String>) {
        if (permissions.isEmpty()) return
        val existing = prefs(context).getStringSet(KEY_REQUESTED, emptySet())?.toMutableSet()
            ?: mutableSetOf()
        if (existing.addAll(permissions)) {
            prefs(context).edit().putStringSet(KEY_REQUESTED, existing).apply()
        }
    }
}

private fun Context.findHostActivity(): Activity? {
    var current: Context? = this
    while (current is ContextWrapper) {
        if (current is Activity) return current
        current = current.baseContext
    }
    return null
}

private fun hasCameraHardware(context: Context): Boolean =
    runCatching {
        context.packageManager.hasSystemFeature(PackageManager.FEATURE_CAMERA_ANY)
    }.getOrDefault(false)

internal class AppPermissionController(
    private val context: Context,
    initialSnapshot: AppPermissionReadinessSnapshot,
    private val requestPermissions: (Array<String>) -> Unit,
    private val launchAppSettings: () -> Unit
) {
    var snapshot by mutableStateOf(initialSnapshot)
        private set

    var isDialogVisible by mutableStateOf(false)
        private set

    fun refresh() {
        val activity = context.findHostActivity()
        snapshot = evaluateAppPermissionReadiness(
            hasCameraHardware = hasCameraHardware(context),
            isGranted = { permission -> PermissionPolicy.isPermissionSatisfied(context, permission) },
            shouldShowRationale = { permission ->
                activity != null && ActivityCompat.shouldShowRequestPermissionRationale(activity, permission)
            },
            wasPreviouslyRequested = { permission ->
                PermissionRequestHistoryStore.wasRequested(context, permission)
            }
        )
        if (snapshot.isFullyReady && snapshot.missingOptionalGroups.isEmpty()) {
            isDialogVisible = false
        }
    }

    fun openDialog() {
        refresh()
        isDialogVisible = true
    }

    fun dismissDialog() {
        isDialogVisible = false
        PermissionRequestHistoryStore.dismissedInCurrentSession = true
    }

    fun allowAll() {
        val requestable = snapshot.requestablePermissions
        if (requestable.isNotEmpty()) {
            PermissionRequestHistoryStore.markRequested(context, requestable)
            requestPermissions(requestable.toTypedArray())
        } else if (snapshot.hasPermanentlyDeniedRequired || snapshot.missingOptionalGroups.any {
                it.status == AppPermissionGroupStatus.PermanentlyDenied
            }
        ) {
            launchAppSettings()
        } else {
            isDialogVisible = false
        }
    }

    fun allowGroup(group: AppPermissionGroupState) {
        if (group.isGranted) return
        if (group.status == AppPermissionGroupStatus.PermanentlyDenied) {
            launchAppSettings()
            return
        }
        val missing = group.missingPermissions
        if (missing.isNotEmpty()) {
            PermissionRequestHistoryStore.markRequested(context, missing)
            requestPermissions(missing.toTypedArray())
        }
    }
}

@Composable
internal fun rememberAppPermissionController(
    autoShowOnFirstRun: Boolean = false,
    autoShowOnScreenEntryWhenMissing: Boolean = false,
    hasIncomingShare: Boolean = false
): AppPermissionController {
    val context = LocalContext.current
    val activity = remember(context) { context.findHostActivity() }
    val initialSnapshot = remember(context) {
        evaluateAppPermissionReadiness(
            hasCameraHardware = hasCameraHardware(context),
            isGranted = { permission -> PermissionPolicy.isPermissionSatisfied(context, permission) },
            shouldShowRationale = { permission ->
                activity != null && ActivityCompat.shouldShowRequestPermissionRationale(activity, permission)
            },
            wasPreviouslyRequested = { permission ->
                PermissionRequestHistoryStore.wasRequested(context, permission)
            }
        )
    }

    var promptedOnThisEntry by remember { mutableStateOf(false) }
    lateinit var controller: AppPermissionController
    val permissionsLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) {
        controller.refresh()
        if (controller.snapshot.isFullyReady) {
            controller.dismissDialog()
        }
    }
    val settingsLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) {
        controller.refresh()
        if (controller.snapshot.isFullyReady) {
            controller.dismissDialog()
        }
    }

    controller = remember(context) {
        AppPermissionController(
            context = context,
            initialSnapshot = initialSnapshot,
            requestPermissions = { perms ->
                runCatching { permissionsLauncher.launch(perms) }
                    .onFailure { controller.refresh() }
            },
            launchAppSettings = {
                val intent = Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS).apply {
                    data = Uri.fromParts("package", context.packageName, null)
                }
                runCatching { settingsLauncher.launch(intent) }
            }
        )
    }

    LifecycleResumeEffect(controller) {
        controller.refresh()
        onPauseOrDispose {}
    }

    LaunchedEffect(controller, autoShowOnFirstRun, autoShowOnScreenEntryWhenMissing, hasIncomingShare) {
        controller.refresh()
        if (autoShowOnFirstRun &&
            controller.snapshot.shouldAutoShowFirstRunDialog(
                hasDismissedFirstRun = PermissionRequestHistoryStore.dismissedInCurrentSession,
                hasIncomingShare = hasIncomingShare
            )
        ) {
            controller.openDialog()
        } else if (autoShowOnScreenEntryWhenMissing &&
            !promptedOnThisEntry &&
            !controller.snapshot.isFullyReady
        ) {
            promptedOnThisEntry = true
            controller.openDialog()
        }
    }

    return controller
}

@Composable
internal fun GlidePermissionSetupDialog(controller: AppPermissionController) {
    if (!controller.isDialogVisible) return
    val snapshot = controller.snapshot
    val scheme = MaterialTheme.colorScheme

    val title = if (snapshot.isFullyReady) "Permissions" else "Permissions needed"
    val subtitle = if (snapshot.isFullyReady) {
        "Local sharing permissions are active."
    } else {
        "Allow access for local Wi-Fi and Hotspot Share."
    }
    val confirmLabel = when {
        snapshot.requestablePermissions.isNotEmpty() -> "Allow access"
        snapshot.hasPermanentlyDeniedRequired -> "Open Settings"
        snapshot.isFullyReady -> "Done"
        else -> "Open Settings"
    }

    Dialog(
        onDismissRequest = controller::dismissDialog,
        properties = DialogProperties(usePlatformDefaultWidth = false)
    ) {
        Surface(
            shape = MaterialTheme.shapes.large,
            color = scheme.surface,
            tonalElevation = 0.dp,
            shadowElevation = 12.dp,
            border = BorderStroke(1.dp, scheme.outlineVariant.copy(alpha = 0.45f)),
            modifier = Modifier
                .padding(horizontal = 20.dp, vertical = 16.dp)
                .widthIn(max = 400.dp)
                .fillMaxWidth()
        ) {
            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(20.dp),
                verticalArrangement = Arrangement.spacedBy(14.dp)
            ) {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(12.dp)
                ) {
                    Surface(
                        shape = CircleShape,
                        color = scheme.primaryContainer,
                        modifier = Modifier.size(36.dp)
                    ) {
                        Box(contentAlignment = Alignment.Center) {
                            Icon(
                                imageVector = Icons.Default.Security,
                                contentDescription = null,
                                tint = scheme.onPrimaryContainer,
                                modifier = Modifier.size(18.dp)
                            )
                        }
                    }
                    Column(
                        modifier = Modifier.weight(1f),
                        verticalArrangement = Arrangement.spacedBy(2.dp)
                    ) {
                        Text(
                            text = title,
                            style = MaterialTheme.typography.titleMedium,
                            fontWeight = FontWeight.SemiBold,
                            color = scheme.onSurface,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis
                        )
                        Text(
                            text = subtitle,
                            style = MaterialTheme.typography.bodySmall,
                            color = scheme.onSurfaceVariant,
                            maxLines = 2,
                            overflow = TextOverflow.Ellipsis
                        )
                    }
                }

                Surface(
                    shape = MaterialTheme.shapes.medium,
                    color = scheme.surfaceVariant,
                    tonalElevation = 0.dp,
                    modifier = Modifier
                        .fillMaxWidth()
                        .heightIn(max = 320.dp)
                ) {
                    Column(
                        modifier = Modifier
                            .fillMaxWidth()
                            .verticalScroll(rememberScrollState())
                    ) {
                        snapshot.groups.forEachIndexed { index, group ->
                            CompactPermissionRow(
                                group = group,
                                onAction = { controller.allowGroup(group) }
                            )
                            if (index < snapshot.groups.lastIndex) {
                                HorizontalDivider(
                                    modifier = Modifier.padding(horizontal = 14.dp),
                                    thickness = 0.5.dp,
                                    color = scheme.outlineVariant.copy(alpha = 0.35f)
                                )
                            }
                        }
                    }
                }

                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp, Alignment.End),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    if (!snapshot.isFullyReady) {
                        TextButton(
                            onClick = controller::dismissDialog,
                            shape = PrimaryButtonShape,
                            modifier = Modifier.heightIn(min = 44.dp)
                        ) {
                            Text("Later")
                        }
                    }
                    Button(
                        onClick = {
                            if (snapshot.isFullyReady && snapshot.requestablePermissions.isEmpty()) {
                                controller.dismissDialog()
                            } else {
                                controller.allowAll()
                            }
                        },
                        shape = PrimaryButtonShape,
                        modifier = Modifier.heightIn(min = 44.dp)
                    ) {
                        Text(confirmLabel)
                    }
                }
            }
        }
    }
}

@Composable
private fun CompactPermissionRow(
    group: AppPermissionGroupState,
    onAction: () -> Unit
) {
    val scheme = MaterialTheme.colorScheme
    val isBlocked = group.status == AppPermissionGroupStatus.PermanentlyDenied
    val icon: ImageVector = when (group.id) {
        AppPermissionGroupId.LOCAL_NETWORK -> Icons.Default.Wifi
        AppPermissionGroupId.NEARBY_WIRELESS -> Icons.Default.WifiTethering
        AppPermissionGroupId.NOTIFICATIONS -> Icons.Default.Notifications
        AppPermissionGroupId.CAMERA -> Icons.Default.QrCodeScanner
    }
    val iconTint = when {
        group.isGranted -> scheme.primary
        isBlocked -> scheme.error
        else -> scheme.onSurfaceVariant
    }
    val subtitleText = if (isBlocked) "Enable in Android Settings" else group.description
    val subtitleColor = if (isBlocked) scheme.error else scheme.onSurfaceVariant

    val rowModifier = if (!group.isGranted) {
        Modifier
            .fillMaxWidth()
            .clip(MaterialTheme.shapes.small)
            .clickable(
                role = Role.Button,
                onClickLabel = if (isBlocked) "Open settings for ${group.title}" else "Allow ${group.title}",
                onClick = onAction
            )
    } else {
        Modifier.fillMaxWidth()
    }

    Row(
        modifier = rowModifier
            .heightIn(min = 54.dp)
            .padding(horizontal = 14.dp, vertical = 10.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        Icon(
            imageVector = icon,
            contentDescription = null,
            tint = iconTint,
            modifier = Modifier.size(20.dp)
        )
        Column(
            modifier = Modifier.weight(1f),
            verticalArrangement = Arrangement.spacedBy(1.dp)
        ) {
            Text(
                text = group.title,
                style = MaterialTheme.typography.bodyMedium,
                fontWeight = FontWeight.Medium,
                color = scheme.onSurface,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
            Text(
                text = subtitleText,
                style = MaterialTheme.typography.bodySmall,
                color = subtitleColor,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
        }
        if (group.isGranted) {
            Icon(
                imageVector = Icons.Default.CheckCircle,
                contentDescription = "${group.title} allowed",
                tint = scheme.primary,
                modifier = Modifier.size(18.dp)
            )
        } else {
            Surface(
                shape = PrimaryButtonShape,
                color = if (isBlocked) scheme.errorContainer else scheme.primaryContainer,
                modifier = Modifier.semantics {
                    contentDescription = if (isBlocked) "Settings" else "Allow"
                }
            ) {
                Text(
                    text = if (isBlocked) "Settings" else "Allow",
                    style = MaterialTheme.typography.labelSmall,
                    fontWeight = FontWeight.SemiBold,
                    color = if (isBlocked) scheme.onErrorContainer else scheme.onPrimaryContainer,
                    modifier = Modifier.padding(horizontal = 10.dp, vertical = 5.dp)
                )
            }
        }
    }
}
