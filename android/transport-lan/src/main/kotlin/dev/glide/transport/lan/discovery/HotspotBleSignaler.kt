package dev.glide.transport.lan.discovery

import android.Manifest
import android.annotation.SuppressLint
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothGatt
import android.bluetooth.BluetoothGattCallback
import android.bluetooth.BluetoothGattCharacteristic
import android.bluetooth.BluetoothGattServer
import android.bluetooth.BluetoothGattServerCallback
import android.bluetooth.BluetoothGattService
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothProfile
import android.bluetooth.le.AdvertiseCallback
import android.bluetooth.le.AdvertiseData
import android.bluetooth.le.AdvertiseSettings
import android.bluetooth.le.BluetoothLeAdvertiser
import android.bluetooth.le.BluetoothLeScanner
import android.bluetooth.le.ScanCallback
import android.bluetooth.le.ScanFilter
import android.bluetooth.le.ScanResult
import android.bluetooth.le.ScanSettings
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import android.os.ParcelUuid
import android.util.Log
import androidx.core.content.ContextCompat
import dev.glide.core.pairing.HotspotInvitationCodec
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withTimeoutOrNull
import java.io.ByteArrayOutputStream
import java.io.Closeable
import java.nio.charset.StandardCharsets
import java.security.SecureRandom
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.coroutines.resume

data class DiscoveredHotspotHost(
    val id: String,
    val deviceAddress: String,
    val senderName: String,
    val sessionTagHex: String,
    val hasHotspotCredentials: Boolean,
    val rssi: Int,
    val lastSeenEpochMs: Long
)

/**
 * Routerless BLE discovery & GATT invitation exchange for Glide's SHAREit-style
 * Hotspot-to-Wi-Fi workflow (Sender = Hotspot Host, Receiver = Wi-Fi Client).
 *
 * Uses chunked read-only GATT characteristics (<= 400 bytes per chunk) so full
 * Hotspot + SPKI + token invitations (~680+ bytes) transfer cleanly without hitting
 * Android's 512-byte ATT attribute limit. Zero manifest permissions added.
 */
class HotspotBleSignaler(
    context: Context,
    private val coroutineScope: CoroutineScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
) : Closeable {

    private val appContext = context.applicationContext
    private val lock = Any()
    private val random = SecureRandom()

    private val _discoveredHosts = MutableStateFlow<List<DiscoveredHotspotHost>>(emptyList())
    val discoveredHosts: StateFlow<List<DiscoveredHotspotHost>> = _discoveredHosts.asStateFlow()

    private val _discoveredSuperGlideSsids = MutableStateFlow<List<DiscoveredSuperGlideBleBeacon>>(emptyList())
    val discoveredSuperGlideSsids: StateFlow<List<DiscoveredSuperGlideBleBeacon>> = _discoveredSuperGlideSsids.asStateFlow()

    private val hostsByKey = LinkedHashMap<String, DiscoveredHotspotHost>()
    private val superGlideBySsid = LinkedHashMap<String, DiscoveredSuperGlideBleBeacon>()

    private var gattServer: BluetoothGattServer? = null
    private var advertiser: BluetoothLeAdvertiser? = null
    private var advertiseCallback: AdvertiseCallback? = null
    @Volatile private var hostedChunks: List<ByteArray> = emptyList()
    @Volatile private var hostedSessionTagHex: String? = null

    private var scanner: BluetoothLeScanner? = null
    private var scanCallback: ScanCallback? = null
    private var pruneJob: Job? = null
    @Volatile private var wantScanning = false
    @Volatile private var isClosed = false

    fun canAdvertise(): Boolean {
        val adapter = bluetoothManager()?.adapter ?: return false
        if (!adapter.isEnabled) return false
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            if (!hasPerm(Manifest.permission.BLUETOOTH_ADVERTISE) ||
                !hasPerm(Manifest.permission.BLUETOOTH_CONNECT)
            ) return false
        } else {
            if (!hasPerm(Manifest.permission.BLUETOOTH) ||
                !hasPerm(Manifest.permission.BLUETOOTH_ADMIN)
            ) return false
        }
        return runCatching { adapter.isMultipleAdvertisementSupported }.getOrDefault(false)
    }

    fun canScan(): Boolean {
        val adapter = bluetoothManager()?.adapter ?: return false
        if (!adapter.isEnabled) return false
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            hasPerm(Manifest.permission.BLUETOOTH_SCAN) &&
                hasPerm(Manifest.permission.BLUETOOTH_CONNECT)
        } else {
            hasPerm(Manifest.permission.BLUETOOTH) &&
                hasPerm(Manifest.permission.BLUETOOTH_ADMIN) &&
                (hasPerm(Manifest.permission.ACCESS_FINE_LOCATION) ||
                    hasPerm(Manifest.permission.ACCESS_COARSE_LOCATION))
        }
    }

    @SuppressLint("MissingPermission")
    fun startHosting(senderName: String, invitationUri: String): Boolean {
        if (isClosed) return false
        val bm = bluetoothManager() ?: return false
        val adapter = bm.adapter ?: return false
        if (!canAdvertise()) return false

        val payloadBytes = invitationUri.toByteArray(StandardCharsets.UTF_8)
        val chunks = encodeChunks(payloadBytes)
        if (chunks.isEmpty() || chunks.size > MAX_CHUNKS) {
            Log.w(TAG, "Invitation URI too large for BLE chunks: ${payloadBytes.size} bytes")
            return false
        }

        val tagBytes = ByteArray(4).apply { random.nextBytes(this) }
        val tagHex = tagBytes.joinToString("") { "%02x".format(it) }
        val hasHotspotCreds = invitationUri.startsWith(HotspotInvitationCodec.PREFIX)

        synchronized(lock) {
            stopHostingLocked()
            hostedChunks = chunks
            hostedSessionTagHex = tagHex

            val server = runCatching {
                bm.openGattServer(appContext, object : BluetoothGattServerCallback() {
                    override fun onCharacteristicReadRequest(
                        device: BluetoothDevice,
                        requestId: Int,
                        offset: Int,
                        characteristic: BluetoothGattCharacteristic
                    ) {
                        val chunkIndex = chunkIndexForUuid(characteristic.uuid)
                        val chunkList = hostedChunks
                        if (chunkIndex == null || chunkIndex !in chunkList.indices) {
                            runCatching {
                                gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_FAILURE, offset, null)
                            }
                            return
                        }
                        val bytes = chunkList[chunkIndex]
                        if (offset < 0 || offset > bytes.size) {
                            runCatching {
                                gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_INVALID_OFFSET, offset, null)
                            }
                            return
                        }
                        val slice = bytes.copyOfRange(offset, bytes.size)
                        runCatching {
                            gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, offset, slice)
                        }
                    }
                })
            }.getOrNull() ?: return false

            val service = BluetoothGattService(
                GLIDE_HOTSPOT_SERVICE_UUID,
                BluetoothGattService.SERVICE_TYPE_PRIMARY
            )
            for (i in 0 until MAX_CHUNKS) {
                val char = BluetoothGattCharacteristic(
                    chunkUuid(i),
                    BluetoothGattCharacteristic.PROPERTY_READ,
                    BluetoothGattCharacteristic.PERMISSION_READ
                )
                service.addCharacteristic(char)
            }
            val added = runCatching { server.addService(service) }.getOrDefault(false)
            if (!added) {
                runCatching { server.close() }
                return false
            }
            gattServer = server

            val bleAdvertiser = runCatching { adapter.bluetoothLeAdvertiser }.getOrNull()
            if (bleAdvertiser == null) {
                stopHostingLocked()
                return false
            }

            val settings = AdvertiseSettings.Builder()
                .setAdvertiseMode(AdvertiseSettings.ADVERTISE_MODE_LOW_LATENCY)
                .setTxPowerLevel(AdvertiseTxPowerLevelHighCompat)
                .setConnectable(true)
                .setTimeout(0)
                .build()

            val advertiseData = AdvertiseData.Builder()
                .setIncludeDeviceName(false)
                .setIncludeTxPowerLevel(false)
                .addServiceUuid(ParcelUuid(GLIDE_HOTSPOT_SERVICE_UUID))
                .build()

            val meta = encodeScanMeta(
                hasHotspotCredentials = hasHotspotCreds,
                sessionTag = tagBytes,
                senderName = senderName
            )
            val scanResponse = AdvertiseData.Builder()
                .setIncludeDeviceName(false)
                .setIncludeTxPowerLevel(false)
                .addServiceData(ParcelUuid(GLIDE_HOTSPOT_META_UUID), meta)
                .build()

            val cb = object : AdvertiseCallback() {
                override fun onStartSuccess(settingsInEffect: AdvertiseSettings?) {
                    Log.d(TAG, "BLE Hotspot advertising started (${payloadBytes.size} bytes in ${chunks.size} chunks)")
                }

                override fun onStartFailure(errorCode: Int) {
                    Log.w(TAG, "BLE Hotspot advertising failed: $errorCode")
                    synchronized(lock) {
                        if (advertiseCallback === this) {
                            stopHostingLocked()
                        }
                    }
                }
            }
            advertiser = bleAdvertiser
            advertiseCallback = cb
            val started = runCatching {
                bleAdvertiser.startAdvertising(settings, advertiseData, scanResponse, cb)
                true
            }.getOrDefault(false)
            if (!started) {
                stopHostingLocked()
                return false
            }
            return true
        }
    }

    fun stopHosting() {
        synchronized(lock) {
            stopHostingLocked()
        }
    }

    @SuppressLint("MissingPermission")
    private fun stopHostingLocked() {
        hostedChunks = emptyList()
        hostedSessionTagHex = null
        val adv = advertiser
        val cb = advertiseCallback
        advertiser = null
        advertiseCallback = null
        if (adv != null && cb != null) {
            runCatching { adv.stopAdvertising(cb) }
        }
        val srv = gattServer
        gattServer = null
        if (srv != null) {
            runCatching { srv.clearServices() }
            runCatching { srv.close() }
        }
    }

    @SuppressLint("MissingPermission")
    fun startScanning(): Boolean {
        if (isClosed) return false
        wantScanning = true
        if (!canScan()) return false
        val bm = bluetoothManager() ?: return false
        val leScanner = runCatching { bm.adapter?.bluetoothLeScanner }.getOrNull() ?: return false

        synchronized(lock) {
            if (scanCallback != null) return true
            val filters = listOf(
                ScanFilter.Builder()
                    .setServiceUuid(ParcelUuid(GLIDE_HOTSPOT_SERVICE_UUID))
                    .build(),
                ScanFilter.Builder()
                    .setManufacturerData(SUPER_GLIDE_COMPANY_ID, SUPER_GLIDE_BLE_MAGIC, SUPER_GLIDE_BLE_MAGIC_MASK)
                    .build()
            )
            val settings = ScanSettings.Builder()
                .setScanMode(ScanSettings.SCAN_MODE_LOW_LATENCY)
                .build()
            val cb = object : ScanCallback() {
                override fun onScanResult(callbackType: Int, result: ScanResult) {
                    recordScanResult(result)
                }

                override fun onBatchScanResults(results: MutableList<ScanResult>) {
                    results.forEach(::recordScanResult)
                }

                override fun onScanFailed(errorCode: Int) {
                    Log.w(TAG, "BLE Hotspot scan failed: $errorCode")
                    synchronized(lock) {
                        scanCallback = null
                        scanner = null
                    }
                }
            }
            scanner = leScanner
            scanCallback = cb
            val started = runCatching {
                leScanner.startScan(filters, settings, cb)
                true
            }.getOrDefault(false)
            if (!started) {
                scanner = null
                scanCallback = null
                return false
            }
            if (pruneJob == null || pruneJob?.isActive != true) {
                pruneJob = coroutineScope.launch {
                    while (isActive && wantScanning && !isClosed) {
                        delay(3_000L)
                        pruneStaleHosts()
                    }
                }
            }
            return true
        }
    }

    fun stopScanning() {
        wantScanning = false
        synchronized(lock) {
            pauseHardwareScanLocked()
            pruneJob?.cancel()
            pruneJob = null
            hostsByKey.clear()
            _discoveredHosts.value = emptyList()
        }
    }

    @SuppressLint("MissingPermission")
    private fun pauseHardwareScanLocked() {
        val sc = scanner
        val cb = scanCallback
        scanner = null
        scanCallback = null
        if (sc != null && cb != null) {
            runCatching { sc.stopScan(cb) }
        }
    }

    @SuppressLint("MissingPermission")
    suspend fun fetchInvitationUri(
        deviceAddress: String,
        timeoutMs: Long = DEFAULT_GATT_TIMEOUT_MS
    ): String? {
        if (isClosed) return null
        val bm = bluetoothManager() ?: return null
        val adapter = bm.adapter ?: return null
        if (!canScan()) return null
        val device = runCatching { adapter.getRemoteDevice(deviceAddress) }.getOrNull() ?: return null

        // Pausing BLE scan during GATT connection avoids timeouts on Android 8-10 radios.
        synchronized(lock) {
            pauseHardwareScanLocked()
        }
        try {
            return withTimeoutOrNull(timeoutMs) {
                suspendCancellableCoroutine { continuation ->
                    val completed = AtomicBoolean(false)
                    val discoverStarted = AtomicBoolean(false)
                    var gattRef: BluetoothGatt? = null
                    var expectedTotalChunks = -1
                    var nextChunkIndex = 0
                    val chunksByIndex = sortedMapOf<Int, ByteArray>()

                    fun finish(uri: String?) {
                        if (!completed.compareAndSet(false, true)) return
                        runCatching { gattRef?.disconnect() }
                        runCatching { gattRef?.close() }
                        if (continuation.isActive) continuation.resume(uri)
                    }

                    fun triggerDiscover(gatt: BluetoothGatt) {
                        if (discoverStarted.compareAndSet(false, true)) {
                            if (!runCatching { gatt.discoverServices() }.getOrDefault(false)) {
                                finish(null)
                            }
                        }
                    }

                    fun requestChunk(gatt: BluetoothGatt, index: Int) {
                        val service = gatt.getService(GLIDE_HOTSPOT_SERVICE_UUID)
                        val char = service?.getCharacteristic(chunkUuid(index))
                        if (char == null || !runCatching { gatt.readCharacteristic(char) }.getOrDefault(false)) {
                            finish(null)
                        }
                    }

                    fun handleChunkRead(gatt: BluetoothGatt, characteristic: BluetoothGattCharacteristic, rawValue: ByteArray?, status: Int) {
                        if (status != BluetoothGatt.GATT_SUCCESS || rawValue == null || rawValue.size < 2) {
                            finish(null)
                            return
                        }
                        val idx = rawValue[0].toInt() and 0xFF
                        val total = rawValue[1].toInt() and 0xFF
                        if (idx != nextChunkIndex || total <= 0 || total > MAX_CHUNKS) {
                            finish(null)
                            return
                        }
                        if (expectedTotalChunks == -1) expectedTotalChunks = total
                        else if (expectedTotalChunks != total) {
                            finish(null)
                            return
                        }
                        chunksByIndex[idx] = rawValue.copyOfRange(2, rawValue.size)
                        nextChunkIndex++
                        if (nextChunkIndex < expectedTotalChunks) {
                            requestChunk(gatt, nextChunkIndex)
                        } else {
                            val combined = ByteArrayOutputStream()
                            for (i in 0 until expectedTotalChunks) {
                                combined.write(chunksByIndex[i] ?: ByteArray(0))
                            }
                            val text = combined.toByteArray().toString(StandardCharsets.UTF_8).trim()
                                .takeIf { it.isNotEmpty() }
                            Log.d(TAG, "BLE GATT received ${text?.length ?: 0} chars across $expectedTotalChunks chunks")
                            finish(text)
                        }
                    }

                    val cb = object : BluetoothGattCallback() {
                        override fun onConnectionStateChange(gatt: BluetoothGatt, status: Int, newState: Int) {
                            if (status != BluetoothGatt.GATT_SUCCESS && newState != BluetoothProfile.STATE_CONNECTED) {
                                finish(null)
                                return
                            }
                            if (newState == BluetoothProfile.STATE_CONNECTED) {
                                val mtuRequested = runCatching { gatt.requestMtu(512) }.getOrDefault(false)
                                if (!mtuRequested) {
                                    triggerDiscover(gatt)
                                }
                            } else if (newState == BluetoothProfile.STATE_DISCONNECTED) {
                                finish(null)
                            }
                        }

                        override fun onMtuChanged(gatt: BluetoothGatt, mtu: Int, status: Int) {
                            triggerDiscover(gatt)
                        }

                        override fun onServicesDiscovered(gatt: BluetoothGatt, status: Int) {
                            if (status != BluetoothGatt.GATT_SUCCESS) {
                                finish(null)
                                return
                            }
                            requestChunk(gatt, 0)
                        }

                        @Deprecated("Deprecated in Android 13, needed for API 26-32")
                        @Suppress("DEPRECATION")
                        override fun onCharacteristicRead(
                            gatt: BluetoothGatt,
                            characteristic: BluetoothGattCharacteristic,
                            status: Int
                        ) {
                            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) return
                            handleChunkRead(gatt, characteristic, characteristic.value, status)
                        }

                        override fun onCharacteristicRead(
                            gatt: BluetoothGatt,
                            characteristic: BluetoothGattCharacteristic,
                            value: ByteArray,
                            status: Int
                        ) {
                            handleChunkRead(gatt, characteristic, value, status)
                        }
                    }

                    gattRef = runCatching {
                        device.connectGatt(appContext, false, cb, BluetoothDevice.TRANSPORT_LE)
                    }.getOrNull()
                    if (gattRef == null) {
                        finish(null)
                        return@suspendCancellableCoroutine
                    }
                    continuation.invokeOnCancellation {
                        if (completed.compareAndSet(false, true)) {
                            runCatching { gattRef?.disconnect() }
                            runCatching { gattRef?.close() }
                        }
                    }
                }
            }
        } finally {
            if (wantScanning && !isClosed) {
                startScanning()
            }
        }
    }

    private fun recordScanResult(result: ScanResult) {
        val mfg = result.scanRecord?.getManufacturerSpecificData(SUPER_GLIDE_COMPANY_ID)
        val parsedSuperGlideSsid = mfg?.let(::decodeSuperGlideSsidBeacon)
        if (parsedSuperGlideSsid != null) {
            val now = System.currentTimeMillis()
            synchronized(lock) {
                superGlideBySsid[parsedSuperGlideSsid] = DiscoveredSuperGlideBleBeacon(
                    ssid = parsedSuperGlideSsid,
                    rssi = result.rssi,
                    lastSeenEpochMs = now
                )
                _discoveredSuperGlideSsids.value = superGlideBySsid.values.sortedByDescending { it.rssi }
            }
            return
        }

        val address = result.device?.address?.takeIf { it.isNotBlank() } ?: return
        val serviceData = result.scanRecord?.getServiceData(ParcelUuid(GLIDE_HOTSPOT_META_UUID))
        val parsedMeta = serviceData?.let(::decodeScanMeta)
        val tagHex = parsedMeta?.sessionTagHex ?: address
        if (tagHex == hostedSessionTagHex) return

        val now = System.currentTimeMillis()
        synchronized(lock) {
            val existing = hostsByKey[tagHex]
            val resolvedName = parsedMeta?.senderName?.takeIf { it.isNotBlank() }
                ?: existing?.senderName?.takeIf { it.isNotBlank() }
                ?: DEFAULT_SENDER_LABEL
            hostsByKey[tagHex] = DiscoveredHotspotHost(
                id = tagHex,
                deviceAddress = address,
                senderName = resolvedName,
                sessionTagHex = tagHex,
                hasHotspotCredentials = parsedMeta?.hasHotspotCredentials ?: existing?.hasHotspotCredentials ?: true,
                rssi = result.rssi,
                lastSeenEpochMs = now
            )
            publishSortedHostsLocked()
        }
    }

    private fun pruneStaleHosts() {
        val cutoff = System.currentTimeMillis() - STALE_HOST_MS
        synchronized(lock) {
            val iterator = hostsByKey.entries.iterator()
            var removed = false
            while (iterator.hasNext()) {
                if (iterator.next().value.lastSeenEpochMs < cutoff) {
                    iterator.remove()
                    removed = true
                }
            }
            if (removed) publishSortedHostsLocked()
            val sgIter = superGlideBySsid.entries.iterator()
            var sgRemoved = false
            while (sgIter.hasNext()) {
                if (sgIter.next().value.lastSeenEpochMs < cutoff) {
                    sgIter.remove()
                    sgRemoved = true
                }
            }
            if (sgRemoved) {
                _discoveredSuperGlideSsids.value = superGlideBySsid.values.sortedByDescending { it.rssi }
            }
        }
    }

    private fun publishSortedHostsLocked() {
        _discoveredHosts.value = hostsByKey.values.sortedByDescending { it.rssi }
    }

    private fun bluetoothManager(): BluetoothManager? = runCatching {
        appContext.getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager
    }.getOrNull()

    private fun hasPerm(permission: String): Boolean =
        ContextCompat.checkSelfPermission(appContext, permission) == PackageManager.PERMISSION_GRANTED

    override fun close() {
        if (isClosed) return
        isClosed = true
        wantScanning = false
        synchronized(lock) {
            stopHostingLocked()
            pauseHardwareScanLocked()
            pruneJob?.cancel()
            pruneJob = null
            hostsByKey.clear()
            _discoveredHosts.value = emptyList()
        }
        coroutineScope.cancel()
    }

    internal data class ParsedMeta(
        val hasHotspotCredentials: Boolean,
        val sessionTagHex: String,
        val senderName: String
    )

    data class DiscoveredSuperGlideBleBeacon(
        val ssid: String,
        val rssi: Int,
        val lastSeenEpochMs: Long
    )

    companion object {
        private const val TAG = "HotspotBleSignaler"
        private const val AdvertiseTxPowerLevelHighCompat = AdvertiseSettings.ADVERTISE_TX_POWER_HIGH

        const val SUPER_GLIDE_COMPANY_ID: Int = 0xFFFF
        internal val SUPER_GLIDE_BLE_MAGIC: ByteArray = byteArrayOf('G'.code.toByte(), '1'.code.toByte())
        internal val SUPER_GLIDE_BLE_MAGIC_MASK: ByteArray = byteArrayOf(0xFF.toByte(), 0xFF.toByte())

        fun decodeSuperGlideSsidBeacon(bytes: ByteArray): String? {
            if (bytes.size !in 7..23) return null
            if (bytes[0] != 'G'.code.toByte() || bytes[1] != '1'.code.toByte()) return null
            val nonce = String(bytes, 2, 4, StandardCharsets.US_ASCII)
            val slug = String(bytes, 6, bytes.size - 6, StandardCharsets.US_ASCII).trim()
            if (slug.isEmpty()) return null
            val ssid = "${dev.glide.core.pairing.GlideHotspotBridgeCodec.SSID_PREFIX}$nonce-$slug"
            return ssid.takeIf { dev.glide.core.pairing.GlideHotspotBridgeCodec.tryParseBridgeSsid(it) != null }
        }

        val GLIDE_HOTSPOT_SERVICE_UUID: UUID = UUID.fromString("7e576c69-6465-486f-7473-706f74563100")
        val GLIDE_HOTSPOT_META_UUID: UUID = UUID.fromString("0000fd69-0000-1000-8000-00805f9b34fb")

        internal const val MAX_CHUNKS = 8
        internal const val MAX_CHUNK_DATA_BYTES = 240

        internal fun chunkUuid(index: Int): UUID {
            require(index in 0 until MAX_CHUNKS) { "Invalid chunk index: $index" }
            val suffix = (0x3200 + index).toString(16)
            return UUID.fromString("7e576c69-6465-486f-7473-706f7456$suffix")
        }

        internal fun chunkIndexForUuid(uuid: UUID?): Int? {
            if (uuid == null) return null
            for (i in 0 until MAX_CHUNKS) {
                if (chunkUuid(i) == uuid) return i
            }
            return null
        }

        internal fun encodeChunks(payload: ByteArray): List<ByteArray> {
            if (payload.isEmpty()) return emptyList()
            val total = (payload.size + MAX_CHUNK_DATA_BYTES - 1) / MAX_CHUNK_DATA_BYTES
            if (total > MAX_CHUNKS) return emptyList()
            return (0 until total).map { index ->
                val start = index * MAX_CHUNK_DATA_BYTES
                val end = minOf(start + MAX_CHUNK_DATA_BYTES, payload.size)
                val out = ByteArray(2 + (end - start))
                out[0] = index.toByte()
                out[1] = total.toByte()
                System.arraycopy(payload, start, out, 2, end - start)
                out
            }
        }

        private const val META_VERSION: Byte = 0x01
        private const val FLAG_HOTSPOT_CREDENTIALS: Int = 0x01
        private const val MAX_SENDER_NAME_BYTES = 18
        private const val STALE_HOST_MS = 12_000L
        private const val DEFAULT_GATT_TIMEOUT_MS = 10_000L
        private const val DEFAULT_SENDER_LABEL = "Glide Sender"

        internal fun encodeScanMeta(
            hasHotspotCredentials: Boolean,
            sessionTag: ByteArray,
            senderName: String
        ): ByteArray {
            require(sessionTag.size == 4) { "sessionTag must be 4 bytes" }
            val truncatedName = truncateUtf8(senderName.trim().ifEmpty { DEFAULT_SENDER_LABEL }, MAX_SENDER_NAME_BYTES)
            val flags = if (hasHotspotCredentials) FLAG_HOTSPOT_CREDENTIALS else 0
            return ByteArray(6 + truncatedName.size).also { out ->
                out[0] = META_VERSION
                out[1] = flags.toByte()
                System.arraycopy(sessionTag, 0, out, 2, 4)
                System.arraycopy(truncatedName, 0, out, 6, truncatedName.size)
            }
        }

        internal fun decodeScanMeta(bytes: ByteArray): ParsedMeta? {
            if (bytes.size < 6 || bytes[0] != META_VERSION) return null
            val hasCreds = (bytes[1].toInt() and FLAG_HOTSPOT_CREDENTIALS) != 0
            val tagHex = bytes.copyOfRange(2, 6).joinToString("") { "%02x".format(it) }
            val name = if (bytes.size > 6) {
                String(bytes, 6, bytes.size - 6, StandardCharsets.UTF_8).trim()
            } else ""
            return ParsedMeta(
                hasHotspotCredentials = hasCreds,
                sessionTagHex = tagHex,
                senderName = name
            )
        }

        private fun truncateUtf8(text: String, maxBytes: Int): ByteArray {
            val full = text.toByteArray(StandardCharsets.UTF_8)
            if (full.size <= maxBytes) return full
            var len = text.length
            while (len > 0) {
                val slice = text.substring(0, len).toByteArray(StandardCharsets.UTF_8)
                if (slice.size <= maxBytes) return slice
                len--
            }
            return ByteArray(0)
        }
    }
}
