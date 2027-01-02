using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using Glide.Core.Pairing;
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanProfileInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string ProfileName;

        public uint Flags;
    }

    [DllImport("wlanapi.dll", SetLastError = false)]
    private static extern uint WlanGetProfileList(
        IntPtr hClientHandle,
        ref Guid pInterfaceGuid,
        IntPtr pReserved,
        out IntPtr ppProfileList);

    [DllImport("wlanapi.dll", SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern uint WlanGetProfile(
        IntPtr hClientHandle,
        ref Guid pInterfaceGuid,
        string strProfileName,
        IntPtr pReserved,
        out IntPtr pstrProfileXml,
        ref uint pdwFlags,
        out uint pdwGrantedAccess);

    [DllImport("wlanapi.dll", SetLastError = false)]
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
        TryCaptureConnectedProfileNative(out PreviousNetworkSnapshot? connected, preferredAdapterId);
        return connected;
    }

    public static bool TryCaptureConnectedProfileNative(
        out PreviousNetworkSnapshot? connected,
        Guid? preferredAdapterId = null)
    {
        connected = null;
        if (!OperatingSystem.IsWindows()) return false;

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
                        connected = new PreviousNetworkSnapshot(
                            ProfileOrUuid: profileName,
                            Ssid: string.IsNullOrWhiteSpace(ssid) ? profileName : ssid,
                            InterfaceId: ifaceGuid.ToString());
                        return true;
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

            return true;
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
        bool isEphemeral = GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(profileName);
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
            string numberedPrefix = profileName + " ";

            for (int i = 0; i < count; i++)
            {
                WlanInterfaceInfo info = Marshal.PtrToStructure<WlanInterfaceInfo>(currentPtr);
                currentPtr = IntPtr.Add(currentPtr, entrySize);
                if (adapterId.HasValue && info.InterfaceGuid != adapterId.Value)
                {
                    continue;
                }

                Guid ifaceGuid = info.InterfaceGuid;
                var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { profileName };
                foreach (var entry in EnumerateProfilesForInterface(clientHandle, ref ifaceGuid))
                {
                    bool matches =
                        string.Equals(entry.ProfileName, profileName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(entry.Ssid, profileName, StringComparison.OrdinalIgnoreCase) ||
                        (isEphemeral && entry.ProfileName.StartsWith(numberedPrefix, StringComparison.OrdinalIgnoreCase));
                    if (matches && !string.IsNullOrWhiteSpace(entry.ProfileName))
                    {
                        targets.Add(entry.ProfileName);
                    }
                }

                foreach (string target in targets)
                {
                    if (DeleteProfileNameAllScopes(clientHandle, ref ifaceGuid, target) > 0)
                    {
                        deletedAny = true;
                    }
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

    public static int DeleteAllDisconnectedEphemeralProfiles(Func<string?, bool> isEphemeralPredicate)
    {
        ArgumentNullException.ThrowIfNull(isEphemeralPredicate);
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        IntPtr clientHandle = IntPtr.Zero;
        IntPtr interfaceListPtr = IntPtr.Zero;
        int deletedCount = 0;
        try
        {
            if (WlanOpenHandle(WlanApiClientVersion, IntPtr.Zero, out _, out clientHandle) != 0 ||
                clientHandle == IntPtr.Zero)
            {
                return 0;
            }

            if (WlanEnumInterfaces(clientHandle, IntPtr.Zero, out interfaceListPtr) != 0 ||
                interfaceListPtr == IntPtr.Zero)
            {
                return 0;
            }

            int count = Marshal.ReadInt32(interfaceListPtr, 0);
            int entrySize = Marshal.SizeOf<WlanInterfaceInfo>();
            IntPtr currentPtr = IntPtr.Add(interfaceListPtr, 8);

            for (int i = 0; i < count; i++)
            {
                WlanInterfaceInfo info = Marshal.PtrToStructure<WlanInterfaceInfo>(currentPtr);
                currentPtr = IntPtr.Add(currentPtr, entrySize);
                Guid ifaceGuid = info.InterfaceGuid;

                string? connectedProfile = null;
                string? connectedSsid = null;
                if (info.State == WlanInterfaceStateConnected)
                {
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
                        if (rc == 0 && dataPtr != IntPtr.Zero && dataSize >= 520)
                        {
                            var attrs = Marshal.PtrToStructure<WlanConnectionAttributesHeader>(dataPtr);
                            connectedProfile = attrs.ProfileName?.Trim();
                            if (attrs.Ssid.Length is > 0 and <= 32 && attrs.Ssid.Ssid != null)
                            {
                                connectedSsid = Encoding.UTF8.GetString(attrs.Ssid.Ssid, 0, (int)attrs.Ssid.Length);
                            }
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

                foreach (var entry in EnumerateProfilesForInterface(clientHandle, ref ifaceGuid))
                {
                    bool ephemeral = isEphemeralPredicate(entry.Ssid) || isEphemeralPredicate(entry.ProfileName);
                    if (!ephemeral) continue;

                    bool isConnected =
                        (!string.IsNullOrWhiteSpace(connectedSsid) &&
                         (string.Equals(entry.Ssid, connectedSsid, StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(entry.ProfileName, connectedSsid, StringComparison.OrdinalIgnoreCase))) ||
                        (!string.IsNullOrWhiteSpace(connectedProfile) &&
                         string.Equals(entry.ProfileName, connectedProfile, StringComparison.OrdinalIgnoreCase));
                    if (isConnected) continue;

                    deletedCount += DeleteProfileNameAllScopes(clientHandle, ref ifaceGuid, entry.ProfileName);
                }
            }

            return deletedCount;
        }
        catch
        {
            return deletedCount;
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

    private static int DeleteProfileNameAllScopes(IntPtr clientHandle, ref Guid ifaceGuid, string profileName)
    {
        int deleted = 0;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint rc = WlanDeleteProfile(clientHandle, ref ifaceGuid, profileName, IntPtr.Zero);
            if (rc != 0) break;
            deleted++;
        }
        return deleted;
    }

    public static HashSet<string> ListSavedProfileSsids(Guid? adapterId = null)
    {
        TryListSavedProfileSsidsNative(out HashSet<string> ssids, adapterId);
        return ssids;
    }

    public static bool TryListSavedProfileSsidsNative(out HashSet<string> ssids, Guid? adapterId = null)
    {
        ssids = new HashSet<string>(StringComparer.Ordinal);
        if (!OperatingSystem.IsWindows()) return false;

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
            int entrySize = Marshal.SizeOf<WlanInterfaceInfo>();
            IntPtr currentPtr = IntPtr.Add(interfaceListPtr, 8);

            for (int i = 0; i < count; i++)
            {
                WlanInterfaceInfo info = Marshal.PtrToStructure<WlanInterfaceInfo>(currentPtr);
                currentPtr = IntPtr.Add(currentPtr, entrySize);
                if (adapterId.HasValue && info.InterfaceGuid != adapterId.Value) continue;

                Guid ifaceGuid = info.InterfaceGuid;
                foreach (var entry in EnumerateProfilesForInterface(clientHandle, ref ifaceGuid))
                {
                    if (!string.IsNullOrWhiteSpace(entry.Ssid))
                    {
                        ssids.Add(entry.Ssid);
                    }
                    if (!string.IsNullOrWhiteSpace(entry.ProfileName))
                    {
                        ssids.Add(entry.ProfileName);
                    }
                }
            }
            return true;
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

    public static (bool Succeeded, string Message, Guid? InterfaceGuid) TryConnectSavedProfileForSsid(
        string ssid,
        Guid? preferredAdapterId = null)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(ssid))
        {
            return (false, "No saved profile available.", null);
        }

        IntPtr clientHandle = IntPtr.Zero;
        IntPtr interfaceListPtr = IntPtr.Zero;
        try
        {
            if (WlanOpenHandle(WlanApiClientVersion, IntPtr.Zero, out _, out clientHandle) != 0 ||
                clientHandle == IntPtr.Zero)
            {
                return (false, "Could not open Windows WLAN handle.", null);
            }

            if (WlanEnumInterfaces(clientHandle, IntPtr.Zero, out interfaceListPtr) != 0 ||
                interfaceListPtr == IntPtr.Zero)
            {
                return (false, "Could not enumerate Wi-Fi adapters.", null);
            }

            int count = Marshal.ReadInt32(interfaceListPtr, 0);
            int entrySize = Marshal.SizeOf<WlanInterfaceInfo>();
            IntPtr currentPtr = IntPtr.Add(interfaceListPtr, 8);

            for (int i = 0; i < count; i++)
            {
                WlanInterfaceInfo info = Marshal.PtrToStructure<WlanInterfaceInfo>(currentPtr);
                currentPtr = IntPtr.Add(currentPtr, entrySize);
                if (preferredAdapterId.HasValue && info.InterfaceGuid != preferredAdapterId.Value) continue;

                Guid ifaceGuid = info.InterfaceGuid;
                var matches = EnumerateProfilesForInterface(clientHandle, ref ifaceGuid)
                    .Where(p => string.Equals(p.Ssid, ssid, StringComparison.Ordinal) ||
                                string.Equals(p.ProfileName, ssid, StringComparison.Ordinal))
                    .ToList();

                foreach (var match in matches)
                {
                    var parms = new WlanConnectionParameters
                    {
                        ConnectionMode = WlanConnectionModeProfile,
                        Profile = match.ProfileName,
                        Dot11SsidPtr = IntPtr.Zero,
                        DesiredBssidListPtr = IntPtr.Zero,
                        Dot11BssType = Dot11BssTypeAny,
                        Flags = 0
                    };
                    uint rc = WlanConnect(clientHandle, ref ifaceGuid, ref parms, IntPtr.Zero);
                    if (rc == 0)
                    {
                        return (true, $"Connecting to saved hotspot '{ssid}'...", ifaceGuid);
                    }
                }
            }

            return (false, $"No saved Wi-Fi profile matched '{ssid}'.", null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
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

    public static string? ResolveFriendlyInterfaceName(string? interfaceNameOrGuid)
    {
        if (string.IsNullOrWhiteSpace(interfaceNameOrGuid)) return null;
        if (!Guid.TryParse(interfaceNameOrGuid.Trim(), out Guid parsed))
        {
            return interfaceNameOrGuid.Trim();
        }
        return ResolveFriendlyInterfaceName(parsed);
    }

    public static string? ResolveFriendlyInterfaceName(Guid? adapterId)
    {
        if (!adapterId.HasValue || adapterId.Value == Guid.Empty) return null;
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (Guid.TryParse(ni.Id, out Guid niId) && niId == adapterId.Value)
                {
                    return string.IsNullOrWhiteSpace(ni.Name) ? null : ni.Name;
                }
            }
        }
        catch { }
        return null;
    }

    private static List<(string ProfileName, string? Ssid)> EnumerateProfilesForInterface(
        IntPtr clientHandle,
        ref Guid ifaceGuid)
    {
        var results = new List<(string ProfileName, string? Ssid)>();
        IntPtr profileListPtr = IntPtr.Zero;
        try
        {
            if (WlanGetProfileList(clientHandle, ref ifaceGuid, IntPtr.Zero, out profileListPtr) != 0 ||
                profileListPtr == IntPtr.Zero)
            {
                return results;
            }

            int count = Marshal.ReadInt32(profileListPtr, 0);
            int entrySize = Marshal.SizeOf<WlanProfileInfo>();
            IntPtr cur = IntPtr.Add(profileListPtr, 8);
            for (int i = 0; i < count; i++)
            {
                WlanProfileInfo p = Marshal.PtrToStructure<WlanProfileInfo>(cur);
                cur = IntPtr.Add(cur, entrySize);
                string profileName = p.ProfileName?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(profileName)) continue;

                string? ssid = null;
                IntPtr xmlPtr = IntPtr.Zero;
                try
                {
                    uint flags = 0;
                    uint rc = WlanGetProfile(clientHandle, ref ifaceGuid, profileName, IntPtr.Zero, out xmlPtr, ref flags, out _);
                    if (rc == 0 && xmlPtr != IntPtr.Zero)
                    {
                        string? xml = Marshal.PtrToStringUni(xmlPtr);
                        ssid = ExtractSsidFromProfileXml(xml);
                    }
                }
                catch { }
                finally
                {
                    if (xmlPtr != IntPtr.Zero)
                    {
                        try { WlanFreeMemory(xmlPtr); } catch { }
                    }
                }

                results.Add((profileName, ssid));
            }
        }
        catch { }
        finally
        {
            if (profileListPtr != IntPtr.Zero)
            {
                try { WlanFreeMemory(profileListPtr); } catch { }
            }
        }
        return results;
    }

    private static string? ExtractSsidFromProfileXml(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            XDocument doc = XDocument.Parse(xml);
            XNamespace ns = doc.Root?.Name.Namespace ?? XNamespace.None;
            XElement? ssidEl = doc.Root?.Element(ns + "SSIDConfig")?.Element(ns + "SSID");
            if (ssidEl == null) return null;

            string? hex = ssidEl.Element(ns + "hex")?.Value?.Trim();
            if (!string.IsNullOrEmpty(hex) && hex.Length % 2 == 0)
            {
                try
                {
                    return Encoding.UTF8.GetString(Convert.FromHexString(hex));
                }
                catch { }
            }

            string? name = ssidEl.Element(ns + "name")?.Value;
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch
        {
            return null;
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
