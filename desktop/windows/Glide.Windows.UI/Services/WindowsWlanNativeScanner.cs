using System.Runtime.InteropServices;

namespace Glide.Windows.UI.Services;

/// <summary>
/// Triggers an active hardware Wi-Fi channel rescan via Windows Native Wifi API (<c>wlanapi.dll</c>)
/// before reading scan results, avoiding 30-60s stale cache results from <c>netsh wlan show networks</c>.
/// </summary>
internal static class WindowsWlanNativeScanner
{
    private const uint WlanApiClientVersion = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanInterfaceInfo
    {
        public Guid InterfaceGuid;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string InterfaceDescription;

        public int State;
    }

    [DllImport("wlanapi.dll", SetLastError = false)]
    private static extern uint WlanOpenHandle(
        uint dwClientVersion,
        IntPtr pReserved,
        out uint pdwNegotiatedVersion,
        out IntPtr phClientHandle);

    [DllImport("wlanapi.dll", SetLastError = false)]
    private static extern uint WlanEnumInterfaces(
        IntPtr hClientHandle,
        IntPtr pReserved,
        out IntPtr ppInterfaceList);

    [DllImport("wlanapi.dll", SetLastError = false)]
    private static extern uint WlanScan(
        IntPtr hClientHandle,
        ref Guid pInterfaceGuid,
        IntPtr pDot11Ssid,
        IntPtr pIeData,
        IntPtr pReserved);

    [DllImport("wlanapi.dll", SetLastError = false)]
    private static extern void WlanFreeMemory(IntPtr pMemory);

    [DllImport("wlanapi.dll", SetLastError = false)]
    private static extern uint WlanCloseHandle(
        IntPtr hClientHandle,
        IntPtr pReserved);

    public static async Task<bool> TriggerHardwareRescanAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows()) return false;

        bool triggeredAny = await Task.Run(() =>
        {
            IntPtr clientHandle = IntPtr.Zero;
            IntPtr interfaceListPtr = IntPtr.Zero;
            try
            {
                if (WlanOpenHandle(WlanApiClientVersion, IntPtr.Zero, out _, out clientHandle) != 0 ||
                    clientHandle == IntPtr.Zero)
                {
                    return false;
                }

                if (WlanEnumInterfaces(clientHandle, IntPtr.Zero, out interfaceListPtr) != 0 ||
                    interfaceListPtr == IntPtr.Zero)
                {
                    return false;
                }

                int count = Marshal.ReadInt32(interfaceListPtr, 0);
                if (count <= 0) return false;

                int entrySize = Marshal.SizeOf<WlanInterfaceInfo>();
                // WLAN_INTERFACE_INFO_LIST starts with two DWORDs (dwNumberOfItems + dwIndex) = 8 bytes.
                IntPtr currentPtr = IntPtr.Add(interfaceListPtr, 8);
                bool anyOk = false;

                for (int i = 0; i < count; i++)
                {
                    WlanInterfaceInfo info = Marshal.PtrToStructure<WlanInterfaceInfo>(currentPtr);
                    Guid ifaceGuid = info.InterfaceGuid;
                    uint scanResult = WlanScan(clientHandle, ref ifaceGuid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    if (scanResult == 0)
                    {
                        anyOk = true;
                    }
                    currentPtr = IntPtr.Add(currentPtr, entrySize);
                }

                return anyOk;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (interfaceListPtr != IntPtr.Zero)
                {
                    try { WlanFreeMemory(interfaceListPtr); } catch { }
                }
                if (clientHandle != IntPtr.Zero)
                {
                    try { _ = WlanCloseHandle(clientHandle, IntPtr.Zero); } catch { }
                }
            }
        }, cancellationToken).ConfigureAwait(false);

        if (triggeredAny)
        {
            // Give the hardware driver ~1.5s to complete the active 2.4/5 GHz sweep before netsh reads it.
            await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
        }

        return triggeredAny;
    }
}
