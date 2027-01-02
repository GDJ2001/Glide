using System.Text;
using Glide.Core.Pairing;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;

namespace Glide.Windows.UI.Services;

/// <summary>
/// Non-connectable BLE beacon advertiser broadcasting ONLY the compact public Hotspot Share SSID
/// fields (<c>"G1" + Nonce4 + HostSlug</c>, &lt;= 23 bytes) while Windows hosts Hotspot Share.
/// Enables Android 13-17 phones to discover PC Hotspot Share links with zero Location permission.
/// Never transmits passphrases, tokens, SPKI pins, or identity secrets.
/// </summary>
public sealed class WindowsBleBridgeAdvertiser : IDisposable
{
    public const ushort ManufacturerCompanyId = 0xFFFF;
    public const int MaxPayloadBytes = 23;
    private static readonly byte[] MagicBytes = "G1"u8.ToArray();

    private readonly Lock _lock = new();
    private BluetoothLEAdvertisementPublisher? _publisher;
    private bool _disposed;

    public bool IsAdvertising
    {
        get { lock (_lock) return _publisher != null; }
    }

    /// <summary>Encodes the compact public manufacturer payload: <c>G1</c> (PC) or <c>G2</c> (Phone) + 4-byte nonce + ASCII host slug (&lt;= 23 bytes).</summary>
    public static byte[]? EncodePayload(string? bridgeSsid)
    {
        if (!GlideHotspotBridgeCodec.TryParseBridgeSsid(bridgeSsid?.Trim(), out GlideBridgeBeaconInfo parsed))
        {
            return null;
        }

        byte[] magicBytes = parsed.HostPlatform == GlideBridgeHostPlatform.Phone
            ? "G2"u8.ToArray()
            : MagicBytes;
        byte[] nonceBytes = Encoding.ASCII.GetBytes(parsed.SessionNonce);
        byte[] slugBytes = Encoding.ASCII.GetBytes(parsed.HostDisplayName);
        int totalLength = magicBytes.Length + nonceBytes.Length + slugBytes.Length;
        if (nonceBytes.Length != GlideHotspotBridgeCodec.NonceLength ||
            slugBytes.Length == 0 ||
            totalLength > MaxPayloadBytes)
        {
            return null;
        }

        var payload = new byte[totalLength];
        magicBytes.CopyTo(payload, 0);
        nonceBytes.CopyTo(payload, magicBytes.Length);
        slugBytes.CopyTo(payload, magicBytes.Length + nonceBytes.Length);
        return payload;
    }

    public bool TryStart(string bridgeSsid)
    {
        if (!OperatingSystem.IsWindows()) return false;
        byte[]? payload = EncodePayload(bridgeSsid);
        if (payload == null) return false;

        Stop();
        lock (_lock)
        {
            if (_disposed) return false;
            try
            {
                var manufacturerData = new BluetoothLEManufacturerData
                {
                    CompanyId = ManufacturerCompanyId
                };
                using (var writer = new DataWriter())
                {
                    writer.WriteBytes(payload);
                    manufacturerData.Data = writer.DetachBuffer();
                }

                var advertisement = new BluetoothLEAdvertisement();
                advertisement.ManufacturerData.Add(manufacturerData);

                var publisher = new BluetoothLEAdvertisementPublisher(advertisement);
                publisher.Start();
                _publisher = publisher;
                return true;
            }
            catch
            {
                // Bluetooth hardware may be absent or switched off; Hotspot Share still works without BLE.
                _publisher = null;
                return false;
            }
        }
    }

    public void Stop()
    {
        BluetoothLEAdvertisementPublisher? publisher;
        lock (_lock)
        {
            publisher = _publisher;
            _publisher = null;
        }
        if (publisher != null)
        {
            try { publisher.Stop(); } catch { }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
    }
}
