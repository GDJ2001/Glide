package dev.glide.data.settings

import android.content.Context
import android.os.Build
import android.provider.Settings
import dev.glide.core.ports.FriendlyDeviceNameResolver

/**
 * Resolves a human-friendly Android device name without requiring special permissions.
 */
object AndroidDeviceNameProvider {

    private val MARKET_NAME_PROPERTIES = listOf(
        "ro.vendor.oplus.market.name",
        "ro.oppo.market.name",
        "ro.product.marketname",
        "ro.config.marketing_name",
        "ro.vivo.market.name"
    )

    fun resolve(context: Context): String {
        val resolver = context.applicationContext.contentResolver
        val candidates = buildList {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N_MR1) {
                runCatching { Settings.Global.getString(resolver, Settings.Global.DEVICE_NAME) }
                    .getOrNull()?.let(::add)
            }
            runCatching { Settings.Secure.getString(resolver, "bluetooth_name") }
                .getOrNull()?.let(::add)
            MARKET_NAME_PROPERTIES.forEach { prop ->
                readSystemProperty(prop)?.let(::add)
            }
        }

        val manufacturer = runCatching { Build.MANUFACTURER }.getOrNull()
        val model = runCatching { Build.MODEL }.getOrNull()

        // Prefer the first candidate that is already a clear friendly name.
        for (raw in candidates) {
            val trimmed = raw.trim()
            if (trimmed.isEmpty()) continue
            if (!trimmed.equals("Glide device", ignoreCase = true) &&
                !trimmed.equals("Android", ignoreCase = true) &&
                !FriendlyDeviceNameResolver.isConfusingModelCode(trimmed)
            ) {
                return FriendlyDeviceNameResolver.resolve(trimmed, manufacturer, model)
            }
        }

        // Otherwise resolve the best available candidate (or Build.MODEL) with brand context.
        val firstNonBlank = candidates.firstOrNull { it.isNotBlank() }
        return FriendlyDeviceNameResolver.resolve(firstNonBlank, manufacturer, model)
    }

    private fun readSystemProperty(key: String): String? = runCatching {
        val cls = Class.forName("android.os.SystemProperties")
        val get = cls.getMethod("get", String::class.java, String::class.java)
        (get.invoke(null, key, "") as? String)?.trim()?.takeIf { it.isNotEmpty() }
    }.getOrNull()
}
