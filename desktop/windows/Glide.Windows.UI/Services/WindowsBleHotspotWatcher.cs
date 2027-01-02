using System.Text;
using Glide.Core.Pairing;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace Glide.Windows.UI.Services;

/// <summary>
/// Public BLE advertisement record representing a nearby Glide-created Hotspot Share host
/// (either an Android phone hosting a Hotspot Share session with GATT invitation exchange,
/// or a PC/phone broadcasting a compact <c>"G1"</c> SSID beacon).
/// Never contains passphrases, tokens, or private keys in advertisements.
/// </summary>
public sealed record DiscoveredBleGlideHotspot(
    string Id,
    ulong? BluetoothAddress,
    string DisplayName,
    string? BridgeSsid,
    bool HasGattInvitation,
    bool HasHotspotCredentials,
    short Rssi,
    DateTimeOffset LastSeenUtc,
    GlideBridgeHostPlatform HostPlatform = GlideBridgeHostPlatform.Phone,
    string HostRole = HotspotInvitationCodec.RoleSender,
    BluetoothAddressType AddressType = BluetoothAddressType.Unspecified);

/// <summary>
/// Lightweight WinRT BLE watcher and chunked GATT invitation reader matching Android's
/// <c>HotspotBleSignaler</c> and Windows's <c>WindowsBleBridgeAdvertiser</c>.
/// Enables camera-free, password-free Quick Connect from Windows laptops/desktops to
/// Glide-hosted phone hotspots (including OS-randomized <c>AndroidShare_XXXX</c> LOHS fallbacks).
/// Degrades cleanly to a no-op when Bluetooth hardware is absent or turned off.
/// </summary>
public sealed class WindowsBleHotspotWatcher : IDisposable
{
    public static readonly Guid GlideHotspotServiceUuid = new("7e576c69-6465-486f-7473-706f74563100");
    public const ushort GlideHotspotMetaUuid16 = 0xFD69;
    public const byte ServiceData16BitAdType = 0x16;
    public const ushort SuperGlideCompanyId = 0xFFFF;
    public const int MaxChunks = 8;

    private const byte MetaVersion = 0x01;
    private const byte FlagHotspotCredentials = 0x01;
    private const byte FlagRolePairOnly = 0x02;
    private const byte FlagRoleReceiver = 0x04;
    private static readonly TimeSpan StaleHostAge = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan DefaultGattTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan GattRetryDelay = TimeSpan.FromMilliseconds(350);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, DiscoveredBleGlideHotspot> _hostsById = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<ulong> _gattServiceAddresses = [];
    private BluetoothLEAdvertisementWatcher? _watcher;
    private Timer? _pruneTimer;
    private bool _wantWatching;
    private bool _disposed;

    public event Action? Changed;

    public bool IsWatching
    {
        get { lock (_gate) return _watcher != null; }
    }

    public IReadOnlyList<DiscoveredBleGlideHotspot> GetCurrentHosts()
    {
        lock (_gate)
        {
            return _hostsById.Values
                .OrderByDescending(static h => h.Rssi)
                .ThenBy(static h => h.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public static Guid GetChunkUuid(int index)
    {
        if (index is < 0 or >= MaxChunks)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, $"Chunk index must be between 0 and {MaxChunks - 1}.");
        }
        return new Guid($"7e576c69-6465-486f-7473-706f7456{0x3200 + index:x4}");
    }

    /// <summary>
    /// Decodes Android <c>HotspotBleSignaler</c> scan-response service data:
    /// <c>[uuidLo(0x69), uuidHi(0xFD), version(0x01), flags, sessionTag(4B), utf8Name...]</c>
    /// (also accepts payload with the 2-byte 0xFD69 UUID header stripped).
    /// </summary>
    public static bool TryDecodeScanMeta(
        ReadOnlySpan<byte> rawPayload,
        out bool hasHotspotCredentials,
        out string sessionTagHex,
        out string senderName) =>
        TryDecodeScanMeta(rawPayload, out hasHotspotCredentials, out sessionTagHex, out senderName, out _);

    public static bool TryDecodeScanMeta(
        ReadOnlySpan<byte> rawPayload,
        out bool hasHotspotCredentials,
        out string sessionTagHex,
        out string senderName,
        out string hostRole)
    {
        hasHotspotCredentials = false;
        sessionTagHex = string.Empty;
        senderName = string.Empty;
        hostRole = HotspotInvitationCodec.RoleSender;

        ReadOnlySpan<byte> meta = rawPayload;
        if (meta.Length >= 8 && meta[0] == (byte)(GlideHotspotMetaUuid16 & 0xFF) && meta[1] == (byte)((GlideHotspotMetaUuid16 >> 8) & 0xFF))
        {
            meta = meta[2..];
        }

        if (meta.Length < 6 || meta[0] != MetaVersion)
        {
            return false;
        }

        byte flags = meta[1];
        hasHotspotCredentials = (flags & FlagHotspotCredentials) != 0;
        hostRole = (flags & FlagRolePairOnly) != 0
            ? HotspotInvitationCodec.RolePairOnly
            : (flags & FlagRoleReceiver) != 0
                ? HotspotInvitationCodec.RoleReceiver
                : HotspotInvitationCodec.RoleSender;
        sessionTagHex = Convert.ToHexString(meta.Slice(2, 4)).ToLowerInvariant();
        senderName = meta.Length > 6
            ? Encoding.UTF8.GetString(meta[6..]).Trim()
            : string.Empty;
        if (string.IsNullOrWhiteSpace(senderName))
        {
            senderName = "Glide Phone";
        }
        return true;
    }

    /// <summary>
    /// Decodes compact <c>"G1"</c> (<c>GLIDE-BR1-*</c>) and <c>"G2"</c> (<c>DIRECT-GL-*</c>)
    /// manufacturer beacons (&lt;= 23 bytes) into a validated canonical Glide Hotspot Share SSID.
    /// </summary>
    public static bool TryDecodeSuperGlideBeacon(
        ReadOnlySpan<byte> payload,
        out string ssid,
        out GlideBridgeBeaconInfo beaconInfo)
    {
        ssid = string.Empty;
        beaconInfo = new GlideBridgeBeaconInfo(string.Empty, string.Empty, string.Empty);

        if (payload.Length is < 7 or > WindowsBleBridgeAdvertiser.MaxPayloadBytes)
        {
            return false;
        }
        if (payload[0] != (byte)'G')
        {
            return false;
        }
        string prefix = payload[1] switch
        {
            (byte)'1' => GlideHotspotBridgeCodec.SsidPrefix,
            (byte)'2' => GlideHotspotBridgeCodec.PhoneDirectSsidPrefix,
            _ => string.Empty
        };
        if (prefix.Length == 0)
        {
            return false;
        }

        string nonce = Encoding.ASCII.GetString(payload.Slice(2, 4));
        string slug = Encoding.ASCII.GetString(payload[6..]).Trim();
        if (string.IsNullOrWhiteSpace(slug))
        {
            return false;
        }

        string candidate = $"{prefix}{nonce}-{slug}";
        if (!GlideHotspotBridgeCodec.TryParseBridgeSsid(candidate, out GlideBridgeBeaconInfo parsed))
        {
            return false;
        }

        ssid = parsed.Ssid;
        beaconInfo = parsed;
        return true;
    }

    /// <summary>
    /// Validates and reassembles chunked GATT invitation reads matching Android's
    /// <c>HotspotBleSignaler.encodeChunks</c> wire format: <c>[index, total, payloadBytes...]</c>.
    /// </summary>
    public static bool TryReassembleChunks(IReadOnlyList<byte[]> chunks, out string uri)
    {
        uri = string.Empty;
        if (chunks == null || chunks.Count == 0 || chunks.Count > MaxChunks)
        {
            return false;
        }

        var ordered = new SortedDictionary<int, byte[]>();
        int expectedTotal = -1;

        foreach (byte[] raw in chunks)
        {
            if (raw == null || raw.Length < 2)
            {
                return false;
            }
            int idx = raw[0];
            int total = raw[1];
            if (total is <= 0 or > MaxChunks || idx < 0 || idx >= total)
            {
                return false;
            }
            if (expectedTotal == -1)
            {
                expectedTotal = total;
            }
            else if (expectedTotal != total)
            {
                return false;
            }
            if (!ordered.TryAdd(idx, raw[2..]))
            {
                return false;
            }
        }

        if (expectedTotal <= 0 || ordered.Count != expectedTotal)
        {
            return false;
        }

        int totalBytes = 0;
        for (int i = 0; i < expectedTotal; i++)
        {
            if (!ordered.TryGetValue(i, out byte[]? part))
            {
                return false;
            }
            totalBytes += part.Length;
        }

        var buffer = new byte[totalBytes];
        int offset = 0;
        for (int i = 0; i < expectedTotal; i++)
        {
            byte[] part = ordered[i];
            System.Buffer.BlockCopy(part, 0, buffer, offset, part.Length);
            offset += part.Length;
        }

        string text = Encoding.UTF8.GetString(buffer).Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        uri = text;
        return true;
    }

    public bool Start()
    {
        if (!OperatingSystem.IsWindows()) return false;

        lock (_gate)
        {
            if (_disposed) return false;
            _wantWatching = true;
            if (_watcher != null) return true;

            return StartHardwareWatcherLocked();
        }
    }

    private bool StartHardwareWatcherLocked()
    {
        try
        {
            var watcher = new BluetoothLEAdvertisementWatcher
            {
                ScanningMode = BluetoothLEScanningMode.Active
            };
            watcher.Received += OnAdvertisementReceived;
            watcher.Stopped += OnWatcherStopped;
            watcher.Start();
            _watcher = watcher;
            _pruneTimer ??= new Timer(static state => ((WindowsBleHotspotWatcher)state!).PruneStale(), this, PruneInterval, PruneInterval);
            return true;
        }
        catch
        {
            _watcher = null;
            return false;
        }
    }

    private void PauseWatcherForGatt()
    {
        BluetoothLEAdvertisementWatcher? watcher;
        lock (_gate)
        {
            watcher = _watcher;
            _watcher = null;
        }
        if (watcher != null)
        {
            watcher.Received -= OnAdvertisementReceived;
            watcher.Stopped -= OnWatcherStopped;
            try { watcher.Stop(); } catch { }
        }
    }

    private void ResumeWatcherAfterGatt()
    {
        lock (_gate)
        {
            if (_disposed || !_wantWatching || _watcher != null) return;
            StartHardwareWatcherLocked();
        }
    }

    public void Stop()
    {
        BluetoothLEAdvertisementWatcher? watcher;
        Timer? timer;
        bool hadItems;
        lock (_gate)
        {
            _wantWatching = false;
            watcher = _watcher;
            _watcher = null;
            timer = _pruneTimer;
            _pruneTimer = null;
            hadItems = _hostsById.Count > 0;
            _hostsById.Clear();
            _gattServiceAddresses.Clear();
        }

        if (timer != null)
        {
            try { timer.Dispose(); } catch { }
        }
        if (watcher != null)
        {
            watcher.Received -= OnAdvertisementReceived;
            watcher.Stopped -= OnWatcherStopped;
            try { watcher.Stop(); } catch { }
        }
        if (hadItems)
        {
            Changed?.Invoke();
        }
    }

    public Task<string?> FetchInvitationUriAsync(ulong bluetoothAddress, CancellationToken cancellationToken = default) =>
        FetchInvitationUriAsync(bluetoothAddress, BluetoothAddressType.Unspecified, cancellationToken);

    public async Task<string?> FetchInvitationUriAsync(
        ulong bluetoothAddress,
        BluetoothAddressType addressType,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows() || bluetoothAddress == 0)
        {
            return null;
        }

        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        totalCts.CancelAfter(DefaultGattTimeout);
        CancellationToken ct = totalCts.Token;

        PauseWatcherForGatt();
        try
        {
            string? first = await FetchInvitationUriOnceAsync(bluetoothAddress, addressType, TimeSpan.FromSeconds(6), ct)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(first))
            {
                return first;
            }

            await Task.Delay(GattRetryDelay, ct).ConfigureAwait(false);
            return await FetchInvitationUriOnceAsync(bluetoothAddress, addressType, TimeSpan.FromSeconds(5.5), ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            ResumeWatcherAfterGatt();
        }
    }

    private async Task<string?> FetchInvitationUriOnceAsync(
        ulong bluetoothAddress,
        BluetoothAddressType addressType,
        TimeSpan attemptTimeout,
        CancellationToken cancellationToken)
    {
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attemptCts.CancelAfter(attemptTimeout);
        CancellationToken ct = attemptCts.Token;

        BluetoothLEDevice? device = null;
        GattDeviceService? service = null;
        try
        {
            device = addressType != BluetoothAddressType.Unspecified
                ? await BluetoothLEDevice.FromBluetoothAddressAsync(bluetoothAddress, addressType).AsTask(ct).ConfigureAwait(false)
                : await BluetoothLEDevice.FromBluetoothAddressAsync(bluetoothAddress).AsTask(ct).ConfigureAwait(false);
            device ??= await BluetoothLEDevice.FromBluetoothAddressAsync(bluetoothAddress).AsTask(ct).ConfigureAwait(false);
            if (device == null) return null;

            // Enumerate all services rather than GetGattServicesForUuidAsync(Uncached), which fails
            // with COMException 0x80070016 on Windows 11 against unpaired Android GATT servers.
            GattDeviceServicesResult servicesResult = await device
                .GetGattServicesAsync(BluetoothCacheMode.Uncached)
                .AsTask(ct)
                .ConfigureAwait(false);
            service = ExtractMatchingServiceAndDisposeOthers(servicesResult);
            if (service == null)
            {
                GattDeviceServicesResult cachedResult = await device
                    .GetGattServicesAsync(BluetoothCacheMode.Cached)
                    .AsTask(ct)
                    .ConfigureAwait(false);
                service = ExtractMatchingServiceAndDisposeOthers(cachedResult);
            }
            if (service == null)
            {
                return null;
            }

            GattCharacteristicsResult charsResult = await service
                .GetCharacteristicsAsync(BluetoothCacheMode.Uncached)
                .AsTask(ct)
                .ConfigureAwait(false);
            if (charsResult.Status != GattCommunicationStatus.Success || charsResult.Characteristics.Count == 0)
            {
                return null;
            }

            var charsByUuid = charsResult.Characteristics.ToDictionary(static c => c.Uuid);
            var readChunks = new List<byte[]>();
            int expectedTotal = -1;

            for (int index = 0; index < MaxChunks; index++)
            {
                ct.ThrowIfCancellationRequested();
                Guid targetUuid = GetChunkUuid(index);
                if (!charsByUuid.TryGetValue(targetUuid, out GattCharacteristic? characteristic))
                {
                    break;
                }

                GattReadResult read = await characteristic
                    .ReadValueAsync(BluetoothCacheMode.Uncached)
                    .AsTask(ct)
                    .ConfigureAwait(false);
                if (read.Status != GattCommunicationStatus.Success || read.Value == null || read.Value.Length < 2)
                {
                    return null;
                }

                byte[] chunkBytes = ReadBufferBytes(read.Value);
                if (chunkBytes[0] != index)
                {
                    return null;
                }
                int total = chunkBytes[1];
                if (total is <= 0 or > MaxChunks)
                {
                    return null;
                }
                if (expectedTotal == -1)
                {
                    expectedTotal = total;
                }
                else if (expectedTotal != total)
                {
                    return null;
                }

                readChunks.Add(chunkBytes);
                if (readChunks.Count >= expectedTotal)
                {
                    break;
                }
            }

            return TryReassembleChunks(readChunks, out string uri) ? uri : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { service?.Dispose(); } catch { }
            try { device?.Dispose(); } catch { }
        }
    }

    private static GattDeviceService? ExtractMatchingServiceAndDisposeOthers(GattDeviceServicesResult? result)
    {
        if (result == null || result.Status != GattCommunicationStatus.Success || result.Services.Count == 0)
        {
            return null;
        }

        GattDeviceService? matched = null;
        foreach (GattDeviceService candidate in result.Services)
        {
            if (matched == null && candidate.Uuid == GlideHotspotServiceUuid)
            {
                matched = candidate;
            }
            else
            {
                try { candidate.Dispose(); } catch { }
            }
        }
        return matched;
    }

    private void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        if (Volatile.Read(ref _disposed)) return;

        try
        {
            bool changed = false;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ulong btAddress = args.BluetoothAddress;
            BluetoothAddressType addressType = args.BluetoothAddressType;
            short rssi = args.RawSignalStrengthInDBm;
            bool advertisesGattService = args.Advertisement.ServiceUuids.Contains(GlideHotspotServiceUuid);

            if (advertisesGattService)
            {
                lock (_gate)
                {
                    _gattServiceAddresses.Add(btAddress);
                }
            }

            // 1. Check compact "G1"/"G2" manufacturer beacons (PC or phone Hotspot Share SSID).
            foreach (BluetoothLEManufacturerData mfg in args.Advertisement.ManufacturerData)
            {
                if (mfg.CompanyId != SuperGlideCompanyId || mfg.Data == null) continue;
                byte[] bytes = ReadBufferBytes(mfg.Data);
                if (TryDecodeSuperGlideBeacon(bytes, out string ssid, out GlideBridgeBeaconInfo beaconInfo))
                {
                    RecordSsidBeaconHost(btAddress, ssid, beaconInfo, rssi, now, addressType);
                    changed = true;
                }
            }

            // 2. Check Android HotspotBleSignaler 0xFD69 scan-response service data.
            foreach (BluetoothLEAdvertisementDataSection section in args.Advertisement.DataSections)
            {
                if (section.DataType != ServiceData16BitAdType || section.Data == null) continue;
                byte[] bytes = ReadBufferBytes(section.Data);
                if (bytes.Length < 8 ||
                    bytes[0] != (byte)(GlideHotspotMetaUuid16 & 0xFF) ||
                    bytes[1] != (byte)((GlideHotspotMetaUuid16 >> 8) & 0xFF))
                {
                    continue;
                }
                if (TryDecodeScanMeta(bytes, out bool hasCreds, out string tagHex, out string senderName, out string hostRole))
                {
                    RecordGattMetaHost(btAddress, hasCreds, tagHex, senderName, hostRole, rssi, now, addressType);
                    changed = true;
                }
            }

            // 3. Primary advertisement with GLIDE_HOTSPOT_SERVICE_UUID before scan response arrives.
            if (advertisesGattService && !changed)
            {
                string localName = args.Advertisement.LocalName?.Trim() ?? string.Empty;
                changed = RecordFallbackGattServiceHost(btAddress, localName, rssi, now, addressType);
            }

            if (changed)
            {
                Changed?.Invoke();
            }
        }
        catch
        {
            // Ignore malformed external BLE frames.
        }
    }

    public void RecordSsidBeaconHost(
        ulong btAddress,
        string ssid,
        GlideBridgeBeaconInfo beaconInfo,
        short rssi,
        DateTimeOffset now,
        BluetoothAddressType addressType = BluetoothAddressType.Unspecified)
    {
        string ssidKey = $"ble-ssid:{ssid}";
        lock (_gate)
        {
            if (btAddress != 0)
            {
                KeyValuePair<string, DiscoveredBleGlideHotspot>? existingGatt = _hostsById
                    .FirstOrDefault(kv => kv.Value.HasGattInvitation && kv.Value.BluetoothAddress == btAddress);
                if (existingGatt is { Key: { Length: > 0 } existingKey, Value: var existingVal })
                {
                    _hostsById.Remove(ssidKey);
                    _hostsById[existingKey] = existingVal with
                    {
                        BridgeSsid = ssid,
                        Rssi = rssi,
                        LastSeenUtc = now,
                        AddressType = existingVal.AddressType != BluetoothAddressType.Unspecified
                            ? existingVal.AddressType
                            : addressType
                    };
                    return;
                }
            }

            _hostsById[ssidKey] = new DiscoveredBleGlideHotspot(
                Id: ssidKey,
                BluetoothAddress: btAddress,
                DisplayName: beaconInfo.HostDisplayName,
                BridgeSsid: ssid,
                HasGattInvitation: false,
                HasHotspotCredentials: true,
                Rssi: rssi,
                LastSeenUtc: now,
                HostPlatform: beaconInfo.HostPlatform,
                AddressType: addressType);
        }
    }

    public void RecordGattMetaHost(
        ulong btAddress,
        bool hasCreds,
        string tagHex,
        string senderName,
        string hostRole,
        short rssi,
        DateTimeOffset now,
        BluetoothAddressType addressType = BluetoothAddressType.Unspecified)
    {
        string id = $"ble-gatt:{tagHex}";
        string fallbackId = $"ble-addr:{btAddress:x12}";
        string senderSlug = GlideHotspotBridgeCodec.SanitizeHostSlug(senderName, "Phone");
        lock (_gate)
        {
            _gattServiceAddresses.Add(btAddress);
            _hostsById.Remove(fallbackId);

            string? preservedBridgeSsid = _hostsById.TryGetValue(id, out DiscoveredBleGlideHotspot? cur)
                ? cur.BridgeSsid
                : null;
            BluetoothAddressType resolvedAddrType = addressType != BluetoothAddressType.Unspecified
                ? addressType
                : cur?.AddressType ?? BluetoothAddressType.Unspecified;
            List<string> staleSsidKeys = _hostsById
                .Where(kv => kv.Key.StartsWith("ble-ssid:", StringComparison.OrdinalIgnoreCase) &&
                             !string.IsNullOrWhiteSpace(kv.Value.BridgeSsid) &&
                             ((btAddress != 0 && kv.Value.BluetoothAddress == btAddress) ||
                              (kv.Value.HostPlatform == GlideBridgeHostPlatform.Phone &&
                               !string.IsNullOrWhiteSpace(senderSlug) &&
                               !string.Equals(senderSlug, "Phone", StringComparison.OrdinalIgnoreCase) &&
                               string.Equals(
                                   GlideHotspotBridgeCodec.SanitizeHostSlug(kv.Value.DisplayName, "Phone"),
                                   senderSlug,
                                   StringComparison.OrdinalIgnoreCase))))
                .Select(static kv => kv.Key)
                .ToList();
            foreach (string ssidKey in staleSsidKeys)
            {
                preservedBridgeSsid ??= _hostsById[ssidKey].BridgeSsid;
                _hostsById.Remove(ssidKey);
            }

            List<string> staleSameAddr = _hostsById
                .Where(kv => !string.Equals(kv.Key, id, StringComparison.OrdinalIgnoreCase) &&
                             kv.Value.HasGattInvitation &&
                             kv.Value.BluetoothAddress == btAddress)
                .Select(static kv => kv.Key)
                .ToList();
            foreach (string staleKey in staleSameAddr)
            {
                preservedBridgeSsid ??= _hostsById[staleKey].BridgeSsid;
                if (resolvedAddrType == BluetoothAddressType.Unspecified)
                {
                    resolvedAddrType = _hostsById[staleKey].AddressType;
                }
                _hostsById.Remove(staleKey);
            }
            _hostsById[id] = new DiscoveredBleGlideHotspot(
                Id: id,
                BluetoothAddress: btAddress,
                DisplayName: senderName,
                BridgeSsid: preservedBridgeSsid,
                HasGattInvitation: true,
                HasHotspotCredentials: hasCreds,
                Rssi: rssi,
                LastSeenUtc: now,
                HostPlatform: GlideBridgeHostPlatform.Phone,
                HostRole: hostRole,
                AddressType: resolvedAddrType);
        }
    }

    public bool RecordFallbackGattServiceHost(
        ulong btAddress,
        string localName,
        short rssi,
        DateTimeOffset now,
        BluetoothAddressType addressType = BluetoothAddressType.Unspecified)
    {
        string fallbackId = $"ble-addr:{btAddress:x12}";
        lock (_gate)
        {
            KeyValuePair<string, DiscoveredBleGlideHotspot>? existing = _hostsById
                .FirstOrDefault(kv => kv.Value.HasGattInvitation && kv.Value.BluetoothAddress == btAddress);
            if (existing is { Key: { Length: > 0 } existingKey, Value: var existingVal })
            {
                _hostsById[existingKey] = existingVal with
                {
                    Rssi = rssi,
                    LastSeenUtc = now,
                    AddressType = addressType != BluetoothAddressType.Unspecified ? addressType : existingVal.AddressType
                };
                return true;
            }
            string name = !string.IsNullOrWhiteSpace(localName) ? localName : "Glide Phone";
            _hostsById[fallbackId] = new DiscoveredBleGlideHotspot(
                Id: fallbackId,
                BluetoothAddress: btAddress,
                DisplayName: name,
                BridgeSsid: null,
                HasGattInvitation: true,
                HasHotspotCredentials: true,
                Rssi: rssi,
                LastSeenUtc: now,
                HostPlatform: GlideBridgeHostPlatform.Phone,
                HostRole: HotspotInvitationCodec.RoleSender,
                AddressType: addressType);
            return true;
        }
    }

    private void OnWatcherStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_watcher, sender))
            {
                _watcher = null;
            }
        }
    }

    private void PruneStale()
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow - StaleHostAge;
        bool removed = false;
        lock (_gate)
        {
            if (_disposed) return;
            List<string> expired = _hostsById
                .Where(kv => kv.Value.LastSeenUtc < cutoff)
                .Select(static kv => kv.Key)
                .ToList();
            foreach (string key in expired)
            {
                _hostsById.Remove(key);
                removed = true;
            }
        }
        if (removed)
        {
            Changed?.Invoke();
        }
    }

    private static byte[] ReadBufferBytes(IBuffer buffer)
    {
        using var reader = DataReader.FromBuffer(buffer);
        var bytes = new byte[buffer.Length];
        reader.ReadBytes(bytes);
        return bytes;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
    }
}
