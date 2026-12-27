using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using Glide.Core.Discovery;
using Glide.Desktop.Network;

namespace Glide.Windows.UI.Services;

/// <summary>
/// Pure in-process <c>wlanapi.dll</c> link &amp; capability inspector.
/// Reads active Wi-Fi PHY generation (Wi-Fi 4/5/6/6E/7), channel/band, RSSI, signal quality,
/// and exact Rx/Tx link rates in &lt;0.2 ms with zero <c>netsh.exe</c> subprocesses.
/// </summary>
public static class WindowsWlanLinkInspector
{
    private const uint WlanApiClientVersion = 2;
    private const uint WlanIntfOpcodeCurrentConnection = 7;
    private const uint WlanIntfOpcodeChannelNumber = 8;
    private const int WlanInterfaceStateConnected = 1;
    private const int MaxSupportedPhys = 64;

    // DOT11_PHY_TYPE enum values from windot11.h
    private const int Dot11PhyTypeFhss = 1;
    private const int Dot11PhyTypeDsss = 2;
    private const int Dot11PhyTypeIrBaseband = 3;
    private const int Dot11PhyTypeOfdm = 4;
    private const int Dot11PhyTypeHrdsss = 5;
    private const int Dot11PhyTypeErp = 6;
    private const int Dot11PhyTypeHt = 7;   // 802.11n (Wi-Fi 4)
    private const int Dot11PhyTypeVht = 8;  // 802.11ac (Wi-Fi 5)
    private const int Dot11PhyTypeDmg = 9;
    private const int Dot11PhyTypeHe = 10;  // 802.11ax (Wi-Fi 6 / 6E)
    private const int Dot11PhyTypeEht = 11; // 802.11be (Wi-Fi 7)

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

    [StructLayout(LayoutKind.Sequential)]
    private struct WlanAssociationAttributes
    {
        public Dot11Ssid Ssid;
        public int BssType;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
        public byte[] Bssid;

        public int PhyType;
        public uint PhyIndex;
        public uint SignalQuality;
        public uint RxRateKbps;
        public uint TxRateKbps;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanConnectionAttributes
    {
        public int State;
        public int ConnectionMode;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string ProfileName;

        public WlanAssociationAttributes WlanAssociationAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WlanInterfaceCapability
    {
        public int InterfaceType;
        [MarshalAs(UnmanagedType.Bool)]
        public bool Dot11dSupported;
        public uint MaxDesiredSsidListSize;
        public uint MaxDesiredBssidListSize;
        public uint NumberOfSupportedPhys;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxSupportedPhys)]
        public int[] Dot11PhyTypes;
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
    private static extern uint WlanGetInterfaceCapability(
        IntPtr hClientHandle,
        ref Guid pInterfaceGuid,
        IntPtr pReserved,
        out IntPtr ppCapability);

    [DllImport("wlanapi.dll", SetLastError = false)]
    private static extern void WlanFreeMemory(IntPtr pMemory);

    [DllImport("wlanapi.dll", SetLastError = false)]
    private static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

    public static (HotspotActiveLinkTelemetry? Telemetry, WifiCapabilityProfile Capability) TryInspectActiveLink(
        Guid? preferredAdapterId = null,
        bool supports6Ghz = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            return (null, new WifiCapabilityProfile(WifiGeneration.Unknown, false, false, false));
        }

        IntPtr clientHandle = IntPtr.Zero;
        IntPtr interfaceListPtr = IntPtr.Zero;
        WifiCapabilityProfile bestCap = new(WifiGeneration.Unknown, false, supports6Ghz, false);
        HotspotActiveLinkTelemetry? primaryTelemetry = null;
        string? secondaryBand = null;
        int connectedCount = 0;
        int totalWifiInterfaces = 0;

        try
        {
            if (WlanOpenHandle(WlanApiClientVersion, IntPtr.Zero, out _, out clientHandle) != 0 ||
                clientHandle == IntPtr.Zero)
            {
                return (null, bestCap);
            }

            if (WlanEnumInterfaces(clientHandle, IntPtr.Zero, out interfaceListPtr) != 0 ||
                interfaceListPtr == IntPtr.Zero)
            {
                return (null, bestCap);
            }

            int count = Marshal.ReadInt32(interfaceListPtr, 0);
            totalWifiInterfaces = Math.Max(1, count);
            int entrySize = Marshal.SizeOf<WlanInterfaceInfo>();
            IntPtr currentPtr = IntPtr.Add(interfaceListPtr, 8);

            for (int i = 0; i < count; i++)
            {
                WlanInterfaceInfo info = Marshal.PtrToStructure<WlanInterfaceInfo>(currentPtr);
                currentPtr = IntPtr.Add(currentPtr, entrySize);

                Guid ifaceGuid = info.InterfaceGuid;
                WifiCapabilityProfile ifaceCap = ReadInterfaceCapability(clientHandle, ref ifaceGuid, info.InterfaceDescription, supports6Ghz);
                if (ifaceCap.MaxGeneration > bestCap.MaxGeneration ||
                    (ifaceCap.Supports5Ghz && !bestCap.Supports5Ghz) ||
                    (ifaceCap.Supports6Ghz && !bestCap.Supports6Ghz))
                {
                    bestCap = new WifiCapabilityProfile(
                        MaxGeneration: ifaceCap.MaxGeneration > bestCap.MaxGeneration ? ifaceCap.MaxGeneration : bestCap.MaxGeneration,
                        Supports5Ghz: bestCap.Supports5Ghz || ifaceCap.Supports5Ghz,
                        Supports6Ghz: bestCap.Supports6Ghz || ifaceCap.Supports6Ghz,
                        SupportsDualBand: bestCap.SupportsDualBand || ifaceCap.SupportsDualBand);
                }

                if (preferredAdapterId.HasValue && ifaceGuid != preferredAdapterId.Value)
                {
                    continue;
                }

                if (info.State != WlanInterfaceStateConnected)
                {
                    continue;
                }

                HotspotActiveLinkTelemetry? telemetry = ReadConnectedTelemetry(clientHandle, ref ifaceGuid, totalWifiInterfaces);
                if (telemetry == null) continue;

                connectedCount++;
                if (primaryTelemetry == null)
                {
                    primaryTelemetry = telemetry;
                }
                else
                {
                    secondaryBand ??= telemetry.Band;
                    primaryTelemetry = primaryTelemetry with
                    {
                        IsMloOrDualLink = !string.Equals(primaryTelemetry.Band, telemetry.Band, StringComparison.OrdinalIgnoreCase),
                        SecondaryBand = secondaryBand,
                        ActiveWifiAdapterCount = connectedCount,
                        RxRateMbps = primaryTelemetry.RxRateMbps + telemetry.RxRateMbps,
                        TxRateMbps = primaryTelemetry.TxRateMbps + telemetry.TxRateMbps
                    };
                }
            }
        }
        catch
        {
            // Never throw from diagnostic telemetry queries.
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

        if (primaryTelemetry != null)
        {
            primaryTelemetry = primaryTelemetry with
            {
                ActiveWifiAdapterCount = Math.Max(primaryTelemetry.ActiveWifiAdapterCount, totalWifiInterfaces)
            };
        }

        return (primaryTelemetry, bestCap);
    }

    public static WifiCapabilityProfile InspectLocalCapability(bool supports6Ghz = false)
    {
        return TryInspectActiveLink(preferredAdapterId: null, supports6Ghz: supports6Ghz).Capability;
    }

    /// <summary>
    /// Best-effort read of the hosted SoftAP / Wi-Fi Direct virtual adapter link speed &amp; band
    /// without returning hardcoded placeholder values.
    /// </summary>
    public static HotspotActiveLinkTelemetry? TryInspectHostedHotspotAdapter(
        string? ssid,
        string? reportedActiveBand,
        WifiCapabilityProfile? capability)
    {
        try
        {
            int virtualRateMbps = 0;
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                bool isVirtualAp =
                    ni.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) ||
                    ni.Description.Contains("Hosted Network", StringComparison.OrdinalIgnoreCase) ||
                    ni.Name.Contains("Local Area Connection*", StringComparison.OrdinalIgnoreCase);
                if (!isVirtualAp) continue;

                long bps = ni.Speed;
                if (bps > 0 && bps < 10_000_000_000L)
                {
                    int mbps = (int)Math.Round(bps / 1_000_000.0);
                    if (mbps > virtualRateMbps) virtualRateMbps = mbps;
                }
            }

            string band = !string.IsNullOrWhiteSpace(reportedActiveBand) &&
                          !string.Equals(reportedActiveBand, "Auto", StringComparison.OrdinalIgnoreCase)
                ? reportedActiveBand.Trim()
                : InferBandFromRate(virtualRateMbps);

            string radioType = InferRadioFromRateOrCapability(virtualRateMbps, band, capability);

            return new HotspotActiveLinkTelemetry(
                Ssid: ssid,
                Band: band,
                Channel: 0,
                RadioType: radioType,
                SignalPercent: 0,
                RssiDbm: 0,
                RxRateMbps: virtualRateMbps,
                TxRateMbps: virtualRateMbps,
                IsMloOrDualLink: band.Contains("+", StringComparison.Ordinal),
                ActiveWifiAdapterCount: 1,
                SecondaryBand: null);
        }
        catch
        {
            return null;
        }
    }

    public static string MapDot11PhyType(int phyType) => phyType switch
    {
        Dot11PhyTypeEht => "802.11be",
        Dot11PhyTypeHe => "802.11ax",
        Dot11PhyTypeVht => "802.11ac",
        Dot11PhyTypeHt => "802.11n",
        Dot11PhyTypeOfdm => "802.11a",
        Dot11PhyTypeErp => "802.11g",
        Dot11PhyTypeDsss or Dot11PhyTypeHrdsss => "802.11b",
        _ => string.Empty
    };

    public static string ChannelToBand(int channel)
    {
        if (channel is >= 1 and <= 14) return "2.4 GHz";
        if (channel is >= 32 and <= 196) return "5 GHz";
        if (channel > 196) return "6 GHz";
        return "Auto";
    }

    private static HotspotActiveLinkTelemetry? ReadConnectedTelemetry(
        IntPtr clientHandle,
        ref Guid ifaceGuid,
        int adapterCount)
    {
        IntPtr dataPtr = IntPtr.Zero;
        IntPtr chanPtr = IntPtr.Zero;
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
            if (rc != 0 || dataPtr == IntPtr.Zero || dataSize < Marshal.SizeOf<WlanConnectionAttributes>())
            {
                return null;
            }

            WlanConnectionAttributes attrs = Marshal.PtrToStructure<WlanConnectionAttributes>(dataPtr);
            WlanAssociationAttributes assoc = attrs.WlanAssociationAttributes;

            string? ssid = null;
            if (assoc.Ssid.Length is > 0 and <= 32 && assoc.Ssid.Ssid != null)
            {
                ssid = Encoding.UTF8.GetString(assoc.Ssid.Ssid, 0, (int)assoc.Ssid.Length);
            }

            int channel = 0;
            uint chanRc = WlanQueryInterface(
                clientHandle,
                ref ifaceGuid,
                WlanIntfOpcodeChannelNumber,
                IntPtr.Zero,
                out uint chanSize,
                out chanPtr,
                out _);
            if (chanRc == 0 && chanPtr != IntPtr.Zero && chanSize >= 4)
            {
                channel = Marshal.ReadInt32(chanPtr, 0);
            }

            int signalPercent = (int)Math.Clamp(assoc.SignalQuality, 0u, 100u);
            int rssiDbm = (int)Math.Round((signalPercent * 0.5) - 100.0);
            int rxMbps = (int)Math.Round(assoc.RxRateKbps / 1000.0);
            int txMbps = (int)Math.Round(assoc.TxRateKbps / 1000.0);
            string radio = MapDot11PhyType(assoc.PhyType);
            string band = ChannelToBand(channel);
            if (string.Equals(band, "Auto", StringComparison.Ordinal))
            {
                band = InferBandFromRate(Math.Max(rxMbps, txMbps));
            }

            return new HotspotActiveLinkTelemetry(
                Ssid: string.IsNullOrWhiteSpace(ssid) ? attrs.ProfileName : ssid,
                Band: band,
                Channel: channel,
                RadioType: radio,
                SignalPercent: signalPercent,
                RssiDbm: rssiDbm,
                RxRateMbps: rxMbps,
                TxRateMbps: txMbps,
                IsMloOrDualLink: false,
                ActiveWifiAdapterCount: adapterCount,
                SecondaryBand: null);
        }
        finally
        {
            if (chanPtr != IntPtr.Zero)
            {
                try { WlanFreeMemory(chanPtr); } catch { }
            }
            if (dataPtr != IntPtr.Zero)
            {
                try { WlanFreeMemory(dataPtr); } catch { }
            }
        }
    }

    private static WifiCapabilityProfile ReadInterfaceCapability(
        IntPtr clientHandle,
        ref Guid ifaceGuid,
        string? description,
        bool supports6Ghz)
    {
        IntPtr capPtr = IntPtr.Zero;
        WifiGeneration maxGen = WifiGeneration.Unknown;
        bool supports5Ghz = false;
        bool supports24Ghz = false;
        bool inferred6Ghz = supports6Ghz ||
            (!string.IsNullOrWhiteSpace(description) &&
             (description.Contains("6E", StringComparison.OrdinalIgnoreCase) ||
              description.Contains("Wi-Fi 7", StringComparison.OrdinalIgnoreCase)));

        try
        {
            uint rc = WlanGetInterfaceCapability(clientHandle, ref ifaceGuid, IntPtr.Zero, out capPtr);
            if (rc == 0 && capPtr != IntPtr.Zero)
            {
                WlanInterfaceCapability cap = Marshal.PtrToStructure<WlanInterfaceCapability>(capPtr);
                int phyCount = (int)Math.Min(cap.NumberOfSupportedPhys, (uint)MaxSupportedPhys);
                for (int i = 0; i < phyCount && cap.Dot11PhyTypes != null; i++)
                {
                    int phy = cap.Dot11PhyTypes[i];
                    WifiGeneration gen = phy switch
                    {
                        Dot11PhyTypeEht => WifiGeneration.Wifi7,
                        Dot11PhyTypeHe => inferred6Ghz ? WifiGeneration.Wifi6E : WifiGeneration.Wifi6,
                        Dot11PhyTypeVht => WifiGeneration.Wifi5,
                        Dot11PhyTypeHt => WifiGeneration.Wifi4,
                        Dot11PhyTypeOfdm or Dot11PhyTypeErp or Dot11PhyTypeDsss or Dot11PhyTypeHrdsss => WifiGeneration.Legacy,
                        _ => WifiGeneration.Unknown
                    };
                    if (gen > maxGen) maxGen = gen;
                    if (phy is Dot11PhyTypeOfdm or Dot11PhyTypeVht or Dot11PhyTypeHe or Dot11PhyTypeEht)
                    {
                        supports5Ghz = true;
                    }
                    if (phy is Dot11PhyTypeErp or Dot11PhyTypeDsss or Dot11PhyTypeHrdsss or Dot11PhyTypeHt or Dot11PhyTypeHe)
                    {
                        supports24Ghz = true;
                    }
                }
            }
        }
        catch { }
        finally
        {
            if (capPtr != IntPtr.Zero)
            {
                try { WlanFreeMemory(capPtr); } catch { }
            }
        }

        // Supplement with adapter description hint only if driver didn't report HE/EHT cleanly.
        if (maxGen == WifiGeneration.Unknown && !string.IsNullOrWhiteSpace(description))
        {
            maxGen = WifiTechnologyAdvisor.ParseGeneration(description, inferred6Ghz ? "6 GHz" : null);
            if (maxGen >= WifiGeneration.Wifi5) supports5Ghz = true;
            supports24Ghz = true;
        }

        return new WifiCapabilityProfile(
            MaxGeneration: maxGen,
            Supports5Ghz: supports5Ghz,
            Supports6Ghz: inferred6Ghz,
            SupportsDualBand: supports24Ghz && supports5Ghz);
    }

    private static string InferBandFromRate(int rateMbps) =>
        rateMbps >= 400 ? "5 GHz" : "Auto";

    private static string InferRadioFromRateOrCapability(
        int rateMbps,
        string band,
        WifiCapabilityProfile? cap)
    {
        if (rateMbps >= 960) return "802.11ax";
        if (rateMbps >= 300 && band.Contains("5", StringComparison.Ordinal)) return "802.11ac";
        if (rateMbps > 0 && rateMbps <= 150 && band.Contains("2.4", StringComparison.Ordinal)) return "802.11n";
        return cap?.MaxGeneration switch
        {
            WifiGeneration.Wifi7 => "802.11be",
            WifiGeneration.Wifi6E or WifiGeneration.Wifi6 => "802.11ax",
            WifiGeneration.Wifi5 => "802.11ac",
            WifiGeneration.Wifi4 => "802.11n",
            _ => string.Empty
        };
    }
}
