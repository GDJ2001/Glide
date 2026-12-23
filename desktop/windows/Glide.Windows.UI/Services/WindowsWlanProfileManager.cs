using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Glide.Desktop.Network;

namespace Glide.Windows.UI.Services;

/// <summary>
/// Native <c>wlanapi.dll</c> profile manager for capturing/restoring the user's previous Wi-Fi
/// connection, removing ephemeral <c>GLIDE-BR1-*</c> profiles without spawning <c>netsh</c>,
/// and resolving the IPv4 + gateway strictly for the adapter that joined the bridge.
/// </summary>
public static class WindowsWlanProfileManager
{
    private const uint WlanApiClientVersion = 2;
    private const uint WlanIntfOpcodeCurrentConnection = 7;
    private const int WlanInterfaceStateConnected = 1;
    private const int WlanConnectionModeProfile = 0;
    private const int Dot11BssTypeAny = 3;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanInterfaceInfo
    {
        public Guid InterfaceGuid;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string InterfaceDescription;

        public int State;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Dot11Ssid
    {
        public uint Length;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] Ssid;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanConnectionAttributesHeader
    {
        public int State;
        public int ConnectionMode;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string ProfileName;

        public Dot11Ssid Ssid;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanConnectionParameters
    {
        public int ConnectionMode;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string Profile;

        public IntPtr Dot11SsidPtr;
        public IntPtr DesiredBssidListPtr;
        public int Dot11BssType;
        public uint Flags;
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
    private static extern uint WlanQueryInterface(
        IntPtr hClientHandle,
        ref Guid pInterfaceGuid,
        uint opCode,
        IntPtr pReserved,
        out uint pdwDataSize,
        out IntPtr ppData,
        out int pWlanOpcodeValueType);

    [DllImport("wlanapi.dll", SetLastError = false)]
    private static extern uint WlanConnect(
        IntPtr hClientHandle,
        ref Guid pInterfaceGuid,
        ref WlanConnectionParameters pConnectionParameters,
        IntPtr pReserved);

    [DllImport("wlanapi.dll", SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern uint WlanDeleteProfile(
        IntPtr hClientHandle,
        ref Guid pInterfaceGuid,
        string strProfileName,
        IntPtr pReserved);

    [DllImport("wlanapi.dll", SetLastError = false)]
    private static extern void WlanFreeMemory(IntPtr pMemory);

    [DllImport("wlanapi.dll", SetLastError = false)]
    private static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

    public static PreviousNetworkSnapshot? CaptureConnectedProfile(Guid? preferredAdapterId = null)
    {
        if (!OperatingSystem.IsWindows()) return null;

        IntPtr clientHandle = IntPtr.Zero;
        IntPtr interfaceListPtr = IntPtr.Zero;
        try
        {
            if (WlanOpenHandle(WlanApiClientVersion, IntPtr.Zero, out _, out clientHandle) != 0 ||
                clientHandle == IntPtr.Zero)
            {
                return null;
            }

            if (WlanEnumInterfaces(clientHandle, IntPtr.Zero, out interfaceListPtr) != 0 ||
                interfaceListPtr == IntPtr.Zero)
            {
                return null;
            }

            int count = Marshal.ReadInt32(interfaceListPtr, 0);
            int entrySize = Marshal.SizeOf<WlanInterfaceInfo>();
            IntPtr currentPtr = IntPtr.Add(interfaceListPtr, 8);

            for (int i = 0; i < count; i++)
            {
                WlanInterfaceInfo info = Marshal.PtrToStructure<WlanInterfaceInfo>(currentPtr);
                currentPtr = IntPtr.Add(currentPtr, entrySize);

                if (preferredAdapterId.HasValue && info.InterfaceGuid != preferredAdapterId.Value)
                {
                    continue;
                }
                if (info.State != WlanInterfaceStateConnected)
                {
                    continue;
                }

                Guid ifaceGuid = info.InterfaceGuid;
                IntPtr dataPtr = IntPtr.Zero;
                try
                {
                    uint rc = WlanQueryInterface(
                        clientHandle,
                        ref ifaceGuid,
                        WlanIntfOpcodeCurrentConnection,
                        IntPtr.Zero,
                        out uint dataSize,
                        out dataPtr,
                        out _);
                    if (rc != 0 || dataPtr == IntPtr.Zero || dataSize < 520)
                    {
                        continue;
                    }

                    var attrs = Marshal.PtrToStructure<WlanConnectionAttributesHeader>(dataPtr);
                    string profileName = attrs.ProfileName?.Trim() ?? string.Empty;
                    string? ssid = null;
                    if (attrs.Ssid.Length is > 0 and <= 32 && attrs.Ssid.Ssid != null)
                    {
                        ssid = Encoding.UTF8.GetString(attrs.Ssid.Ssid, 0, (int)attrs.Ssid.Length);
                    }

                    if (!string.IsNullOrWhiteSpace(profileName))
                    {
                        return new PreviousNetworkSnapshot(
                            ProfileOrUuid: profileName,
                            Ssid: string.IsNullOrWhiteSpace(ssid) ? profileName : ssid,
                            InterfaceId: ifaceGuid.ToString());
                    }
                }
                finally
                {
                    if (dataPtr != IntPtr.Zero)
                    {
                        try { WlanFreeMemory(dataPtr); } catch { }
                    }
                }
            }

            return null;
        }
        catch
        {
            return null;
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
    }

    public static (bool Succeeded, string Message) ReconnectProfile(PreviousNetworkSnapshot previous)
    {
        if (!OperatingSystem.IsWindows())
        {
            return (false, "Not running on Windows.");
        }
        if (previous == null || string.IsNullOrWhiteSpace(previous.ProfileOrUuid))
        {
            return (false, "No previous Wi-Fi profile was recorded.");
        }

        IntPtr clientHandle = IntPtr.Zero;
        IntPtr interfaceListPtr = IntPtr.Zero;
        try
        {
            if (WlanOpenHandle(WlanApiClientVersion, IntPtr.Zero, out _, out clientHandle) != 0 ||
                clientHandle == IntPtr.Zero)
            {
                return (false, "Could not open Windows WLAN handle.");
            }

            if (WlanEnumInterfaces(clientHandle, IntPtr.Zero, out interfaceListPtr) != 0 ||
                interfaceListPtr == IntPtr.Zero)
            {
                return (false, "Could not enumerate Wi-Fi adapters.");
            }

            Guid? targetGuid = Guid.TryParse(previous.InterfaceId, out Guid parsed) ? parsed : null;
            int count = Marshal.ReadInt32(interfaceListPtr, 0);
            int entrySize = Marshal.SizeOf<WlanInterfaceInfo>();
            IntPtr currentPtr = IntPtr.Add(interfaceListPtr, 8);

            uint lastErr = 1168; // ERROR_NOT_FOUND
            for (int i = 0; i < count; i++)
            {
                WlanInterfaceInfo info = Marshal.PtrToStructure<WlanInterfaceInfo>(currentPtr);
                currentPtr = IntPtr.Add(currentPtr, entrySize);
                if (targetGuid.HasValue && info.InterfaceGuid != targetGuid.Value)
                {
                    continue;
                }

                Guid ifaceGuid = info.InterfaceGuid;
                var parms = new WlanConnectionParameters
                {
                    ConnectionMode = WlanConnectionModeProfile,
                    Profile = previous.ProfileOrUuid,
                    Dot11SsidPtr = IntPtr.Zero,
                    DesiredBssidListPtr = IntPtr.Zero,
                    Dot11BssType = Dot11BssTypeAny,
                    Flags = 0
                };

                uint rc = WlanConnect(clientHandle, ref ifaceGuid, ref parms, IntPtr.Zero);
                if (rc == 0)
                {
                    return (true, $"Reconnected to {previous.Ssid ?? previous.ProfileOrUuid}.");
                }
                lastErr = rc;
            }

            return (false, $"Could not reconnect to '{previous.Ssid ?? previous.ProfileOrUuid}' (error {lastErr}).");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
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
    }

    public static bool DeleteProfile(string profileName, Guid? adapterId = null)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(profileName))
        {
            return false;
        }

        IntPtr clientHandle = IntPtr.Zero;
        IntPtr interfaceListPtr = IntPtr.Zero;
        bool deletedAny = false;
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
            int entrySize = Marshal.SizeOf<WlanInterfaceInfo>();
            IntPtr currentPtr = IntPtr.Add(interfaceListPtr, 8);

            for (int i = 0; i < count; i++)
            {
                WlanInterfaceInfo info = Marshal.PtrToStructure<WlanInterfaceInfo>(currentPtr);
                currentPtr = IntPtr.Add(currentPtr, entrySize);
                if (adapterId.HasValue && info.InterfaceGuid != adapterId.Value)
                {
                    continue;
                }

                Guid ifaceGuid = info.InterfaceGuid;
                uint rc = WlanDeleteProfile(clientHandle, ref ifaceGuid, profileName, IntPtr.Zero);
                if (rc == 0)
                {
                    deletedAny = true;
                }
            }

            return deletedAny;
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
    }

    public static (string? LocalIp, string? GatewayIp) ResolveAdapterIpv4AndGateway(Guid? adapterId)
    {
        try
        {
            NetworkInterface[] interfaces = NetworkInterface.GetAllNetworkInterfaces();
            // First pass: exact adapter GUID match.
            if (adapterId.HasValue && adapterId.Value != Guid.Empty)
            {
                foreach (NetworkInterface ni in interfaces)
                {
                    if (!Guid.TryParse(ni.Id, out Guid niId) || niId != adapterId.Value) continue;
                    (string? ip, string? gw) = ExtractIpv4AndGateway(ni);
                    if (ip != null) return (ip, gw);
                }
                return (null, null);
            }

            // Fallback: first non-Wi-Fi-Direct wireless adapter with usable IPv4.
            foreach (NetworkInterface ni in interfaces)
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType != NetworkInterfaceType.Wireless80211) continue;
                if (ni.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase)) continue;
                (string? ip, string? gw) = ExtractIpv4AndGateway(ni);
                if (ip != null) return (ip, gw);
            }
        }
        catch { }

        return (null, null);
    }

    private static (string? LocalIp, string? GatewayIp) ExtractIpv4AndGateway(NetworkInterface ni)
    {
        if (ni.OperationalStatus != OperationalStatus.Up) return (null, null);

        IPInterfaceProperties props = ni.GetIPProperties();
        string? localIp = null;
        foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
        {
            if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
            if (IPAddress.IsLoopback(ua.Address)) continue;
            byte[] b = ua.Address.GetAddressBytes();
            if (b[0] == 169 && b[1] == 254) continue;
            localIp = ua.Address.ToString();
            break;
        }
        if (localIp == null) return (null, null);

        string? gatewayIp = null;
        foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
        {
            if (gw?.Address == null || gw.Address.AddressFamily != AddressFamily.InterNetwork) continue;
            if (IPAddress.IsLoopback(gw.Address) || gw.Address.Equals(IPAddress.Any)) continue;
            byte[] b = gw.Address.GetAddressBytes();
            if (b[0] == 169 && b[1] == 254) continue;
            gatewayIp = gw.Address.ToString();
            break;
        }

        if (gatewayIp == null)
        {
            foreach (IPAddress dhcp in props.DhcpServerAddresses)
            {
                if (dhcp.AddressFamily != AddressFamily.InterNetwork) continue;
                if (IPAddress.IsLoopback(dhcp) || dhcp.Equals(IPAddress.Any)) continue;
                byte[] b = dhcp.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue;
                gatewayIp = dhcp.ToString();
                break;
            }
        }

        return (localIp, gatewayIp);
    }
}
