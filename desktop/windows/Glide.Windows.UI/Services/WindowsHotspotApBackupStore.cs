using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Glide.Core.Pairing;

namespace Glide.Windows.UI.Services;

public sealed record WindowsHotspotApBackup(string Ssid, string Passphrase, string BandName);

/// <summary>
/// DPAPI-encrypted (CurrentUser scope) backup of the user's pre-Glide Windows Mobile Hotspot
/// configuration so Glide always restores the original hotspot name, passphrase, and band after
/// stop, cancellation, close, or crash recovery without ever storing passphrases in plaintext.
/// </summary>
public sealed class WindowsHotspotApBackupStore
{
    private const uint CryptProtectUiForbidden = 0x1;
    private static readonly byte[] EntropyBytes =
        Encoding.UTF8.GetBytes("Glide.HotspotApBackup.v1");

    private readonly string _backupFilePath;

    public WindowsHotspotApBackupStore(string? backupFilePath = null)
    {
        _backupFilePath = string.IsNullOrWhiteSpace(backupFilePath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Glide",
                "hotspot-ap-backup.bin")
            : backupFilePath;
    }

    public string BackupFilePath => _backupFilePath;

    public bool SaveIfNotPresent(string? ssid, string? passphrase, string? bandName)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (string.IsNullOrWhiteSpace(ssid) ||
            GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(ssid) ||
            string.IsNullOrEmpty(passphrase) ||
            passphrase.Length < 8)
        {
            return false;
        }

        // Never overwrite an existing valid backup (prevents double-start after a crash from
        // replacing the user's real original name).
        if (TryLoad() != null)
        {
            return false;
        }

        var payload = new WindowsHotspotApBackup(
            Ssid: ssid,
            Passphrase: passphrase,
            BandName: string.IsNullOrWhiteSpace(bandName) ? "Auto" : bandName.Trim());
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[]? protectedBytes = ProtectBytes(plaintext);
        if (protectedBytes == null || protectedBytes.Length == 0)
        {
            return false;
        }

        try
        {
            string? dir = Path.GetDirectoryName(_backupFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmpPath = $"{_backupFilePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(tmpPath, protectedBytes);
            File.Move(tmpPath, _backupFilePath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public WindowsHotspotApBackup? TryLoad()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(_backupFilePath))
        {
            return null;
        }

        try
        {
            byte[] protectedBytes = File.ReadAllBytes(_backupFilePath);
            if (protectedBytes.Length == 0) return null;

            byte[]? plaintext = UnprotectBytes(protectedBytes);
            if (plaintext == null || plaintext.Length == 0) return null;

            WindowsHotspotApBackup? parsed = JsonSerializer.Deserialize<WindowsHotspotApBackup>(plaintext);
            if (parsed == null ||
                string.IsNullOrWhiteSpace(parsed.Ssid) ||
                GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(parsed.Ssid) ||
                string.IsNullOrEmpty(parsed.Passphrase) ||
                parsed.Passphrase.Length < 8)
            {
                return null;
            }

            return parsed;
        }
        catch
        {
            return null;
        }
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(_backupFilePath))
            {
                File.Delete(_backupFilePath);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int CbData;
        public IntPtr PbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[]? ProtectBytes(byte[] plaintext)
    {
        DataBlob dataIn = AllocateBlob(plaintext);
        DataBlob entropy = AllocateBlob(EntropyBytes);
        DataBlob dataOut = default;
        try
        {
            if (!CryptProtectData(
                ref dataIn,
                "Glide Hotspot AP Backup",
                ref entropy,
                IntPtr.Zero,
                IntPtr.Zero,
                CryptProtectUiForbidden,
                out dataOut))
            {
                return null;
            }

            return ReadBlob(dataOut);
        }
        finally
        {
            FreeHGlobalBlob(ref dataIn);
            FreeHGlobalBlob(ref entropy);
            if (dataOut.PbData != IntPtr.Zero)
            {
                LocalFree(dataOut.PbData);
            }
        }
    }

    private static byte[]? UnprotectBytes(byte[] protectedBytes)
    {
        DataBlob dataIn = AllocateBlob(protectedBytes);
        DataBlob entropy = AllocateBlob(EntropyBytes);
        DataBlob dataOut = default;
        try
        {
            if (!CryptUnprotectData(
                ref dataIn,
                IntPtr.Zero,
                ref entropy,
                IntPtr.Zero,
                IntPtr.Zero,
                CryptProtectUiForbidden,
                out dataOut))
            {
                return null;
            }

            return ReadBlob(dataOut);
        }
        finally
        {
            FreeHGlobalBlob(ref dataIn);
            FreeHGlobalBlob(ref entropy);
            if (dataOut.PbData != IntPtr.Zero)
            {
                LocalFree(dataOut.PbData);
            }
        }
    }

    private static DataBlob AllocateBlob(byte[] bytes)
    {
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DataBlob { CbData = bytes.Length, PbData = ptr };
    }

    private static byte[] ReadBlob(DataBlob blob)
    {
        var result = new byte[blob.CbData];
        Marshal.Copy(blob.PbData, result, 0, blob.CbData);
        return result;
    }

    private static void FreeHGlobalBlob(ref DataBlob blob)
    {
        if (blob.PbData != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(blob.PbData);
            blob.PbData = IntPtr.Zero;
            blob.CbData = 0;
        }
    }
}
