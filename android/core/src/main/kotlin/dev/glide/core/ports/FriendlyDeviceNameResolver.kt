package dev.glide.core.ports

/**
 * Resolves human-friendly device display names while leaving already-clear user/marketing
 * names untouched and clarifying cryptic OEM factory/regulatory model codes (e.g. `CPH2371`,
 * `2201116SG`, `RMX3851`, `SM-A546E`).
 *
 * Pure Kotlin JVM utility with zero Android dependencies.
 */
object FriendlyDeviceNameResolver {

    private const val GENERIC_DEFAULT = "glide device"
    private const val GENERIC_ANDROID = "android"

    private val EXACT_MODEL_NAMES = mapOf(
        "CPH2371" to "OPPO Reno7 5G"
    )

    private val PREFIX_MODEL_NAMES = listOf(
        "SM-S938" to "Samsung Galaxy S25 Ultra",
        "SM-S936" to "Samsung Galaxy S25+",
        "SM-S931" to "Samsung Galaxy S25",
        "SM-S928" to "Samsung Galaxy S24 Ultra",
        "SM-S926" to "Samsung Galaxy S24+",
        "SM-S921" to "Samsung Galaxy S24",
        "SM-S918" to "Samsung Galaxy S23 Ultra",
        "SM-S916" to "Samsung Galaxy S23+",
        "SM-S911" to "Samsung Galaxy S23",
        "SM-A556" to "Samsung Galaxy A55",
        "SM-A546" to "Samsung Galaxy A54",
        "SM-A356" to "Samsung Galaxy A35",
        "SM-A155" to "Samsung Galaxy A15",
        "SM-A156" to "Samsung Galaxy A15",
        "SM-A135" to "Samsung Galaxy A13",
        "SM-A136" to "Samsung Galaxy A13",
        "SM-J7" to "Samsung Galaxy J7"
    )

    private val CONFUSING_MODEL_PATTERNS = listOf(
        Regex("^CPH\\d{4}[A-Z0-9]*$", RegexOption.IGNORE_CASE),
        Regex("^RMX\\d{4}[A-Z0-9]*$", RegexOption.IGNORE_CASE),
        Regex("^SM-[A-Z]\\d{3}[A-Z0-9]*$", RegexOption.IGNORE_CASE),
        Regex("^\\d{6,8}[A-Z0-9]{1,3}$", RegexOption.IGNORE_CASE),
        Regex("^M\\d{4}[A-Z]\\d+[A-Z]*$", RegexOption.IGNORE_CASE),
        Regex("^V\\d{4}[A-Z]?$", RegexOption.IGNORE_CASE),
        Regex("^XT\\d{4}-\\d+$", RegexOption.IGNORE_CASE),
        Regex("^XQ-[A-Z]{2}\\d{2}$", RegexOption.IGNORE_CASE),
        Regex("^PG[A-Z]{2}\\d{2}$", RegexOption.IGNORE_CASE),
        Regex("^PJ[A-Z]{2}\\d{2}$", RegexOption.IGNORE_CASE),
        Regex("^2\\d{6}[A-Z]{1,3}$", RegexOption.IGNORE_CASE)
    )

    private val GENERIC_SINGLE_TOKEN_CODE = Regex("^[A-Z0-9_-]+$")

    private val FRIENDLY_WORDS = listOf(
        "pixel", "galaxy", "reno", "iphone", "ipad", "redmi", "poco",
        "oneplus", "note", "pro", "ultra", "plus", "max", "mini", "lite",
        "find", "phone", "tab", "pad", "edge", "razr", "xperia", "magic",
        "nord", "fold", "flip", "laptop", "desktop", "book", "surface"
    )

    fun isConfusingModelCode(name: String): Boolean {
        val trimmed = name.trim()
        if (trimmed.isEmpty()) return false
        val upper = trimmed.uppercase()

        if (EXACT_MODEL_NAMES.containsKey(upper)) return true
        if (PREFIX_MODEL_NAMES.any { (prefix, _) -> upper.startsWith(prefix) }) return true
        if (CONFUSING_MODEL_PATTERNS.any { it.matches(trimmed) }) return true

        if (!trimmed.contains(' ')) {
            val lower = trimmed.lowercase()
            if (FRIENDLY_WORDS.none { lower.contains(it) }) {
                val digitCount = trimmed.count { it in '0'..'9' }
                val letterCount = trimmed.count { it in 'A'..'Z' || it in 'a'..'z' }
                if (trimmed == upper &&
                    digitCount >= 3 &&
                    letterCount >= 1 &&
                    trimmed.length >= 5 &&
                    GENERIC_SINGLE_TOKEN_CODE.matches(trimmed)
                ) {
                    return true
                }
            }
        }
        return false
    }

    fun resolve(
        rawName: String?,
        manufacturer: String? = null,
        model: String? = null
    ): String {
        val candidate = rawName?.trim()?.takeIf { it.isNotEmpty() }
        val cleanModel = model?.trim()?.takeIf { it.isNotEmpty() }
        val cleanBrand = normalizeBrand(manufacturer)

        if (candidate != null && !isGenericPlaceholder(candidate)) {
            if (!isConfusingModelCode(candidate)) {
                return sanitizeAndBound(candidate)
            }
            return sanitizeAndBound(formatConfusingCode(candidate, cleanBrand))
        }

        if (cleanModel != null && !isGenericPlaceholder(cleanModel)) {
            if (isConfusingModelCode(cleanModel)) {
                return sanitizeAndBound(formatConfusingCode(cleanModel, cleanBrand))
            }
            val prefixed = if (cleanBrand != null &&
                !cleanModel.lowercase().contains(cleanBrand.lowercase()) &&
                !(cleanBrand.equals("Google", ignoreCase = true) && cleanModel.lowercase().startsWith("pixel"))
            ) {
                "$cleanBrand $cleanModel"
            } else {
                cleanModel
            }
            return sanitizeAndBound(prefixed)
        }

        if (cleanBrand != null) {
            return sanitizeAndBound("$cleanBrand Phone")
        }

        return GlideSettings.DEFAULT_DEVICE_NAME
    }

    private fun isGenericPlaceholder(value: String): Boolean {
        val lower = value.trim().lowercase()
        return lower == GENERIC_DEFAULT || lower == GENERIC_ANDROID
    }

    private fun formatConfusingCode(code: String, brand: String?): String {
        val upper = code.trim().uppercase()
        EXACT_MODEL_NAMES[upper]?.let { return it }
        PREFIX_MODEL_NAMES.firstOrNull { (prefix, _) -> upper.startsWith(prefix) }?.let { return it.second }

        val inferredBrand = brand ?: inferBrandFromCode(upper)
        return if (inferredBrand != null) {
            "$inferredBrand Phone ($upper)"
        } else {
            upper
        }
    }

    private fun inferBrandFromCode(upperCode: String): String? = when {
        upperCode.startsWith("CPH") -> "OPPO"
        upperCode.startsWith("RMX") -> "realme"
        upperCode.startsWith("SM-") -> "Samsung"
        Regex("^\\d{6,8}[A-Z0-9]{1,3}$").matches(upperCode) ||
            Regex("^M\\d{4}[A-Z]\\d+[A-Z]*$").matches(upperCode) -> "Xiaomi"
        Regex("^V\\d{4}[A-Z]?$").matches(upperCode) -> "vivo"
        upperCode.startsWith("XT") -> "Motorola"
        upperCode.startsWith("XQ-") -> "Sony"
        else -> null
    }

    private fun normalizeBrand(rawBrand: String?): String? {
        val trimmed = rawBrand?.trim()?.takeIf { it.isNotEmpty() } ?: return null
        return when (trimmed.lowercase()) {
            "unknown" -> null
            "oppo" -> "OPPO"
            "realme" -> "realme"
            "xiaomi" -> "Xiaomi"
            "redmi" -> "Redmi"
            "poco" -> "POCO"
            "samsung" -> "Samsung"
            "google" -> "Google"
            "oneplus" -> "OnePlus"
            "vivo" -> "vivo"
            "iqoo" -> "iQOO"
            "huawei" -> "HUAWEI"
            "honor" -> "HONOR"
            "motorola" -> "Motorola"
            "nothing" -> "Nothing"
            "sony" -> "Sony"
            "nokia" -> "Nokia"
            "infinix" -> "Infinix"
            "tecno" -> "TECNO"
            else -> trimmed.replaceFirstChar { ch ->
                if (ch.isLowerCase()) ch.titlecase() else ch.toString()
            }
        }
    }

    private fun sanitizeAndBound(input: String): String {
        val validated = DeviceNameValidator.validate(input)
        if (validated.isSuccess) return validated.getOrThrow()

        val truncated = input.trim().take(GlideSettings.MAX_DEVICE_NAME_LENGTH).trim()
        return DeviceNameValidator.validate(truncated)
            .getOrDefault(GlideSettings.DEFAULT_DEVICE_NAME)
    }
}
