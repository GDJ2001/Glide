using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using Glide.Core.Pairing;
using Glide.Core.Security;
using Glide.Desktop.Network;
using Glide.Desktop.Services;
using Glide.Transport.Framing;
using Glide.Transport.Pairing;
using Glide.Transport.Sockets;
using Xunit;

namespace Glide.Tests;

public sealed class HotspotAdapterAndEndpointTests
{
    private sealed class TestIdentityStore : IDesktopPersistentIdentityStore, IDisposable
    {
        private readonly ECDsa _ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public bool HasIdentity() => true;
        public byte[] GetOrCreatePublicKeyDer() => _ecdsa.ExportSubjectPublicKeyInfo();
        public string GetFingerprintHex() => Convert.ToHexStringLower(SHA256.HashData(GetOrCreatePublicKeyDer()));
        public byte[] SignTranscript(ReadOnlySpan<byte> transcript) =>
            _ecdsa.SignData(transcript, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        public void DeleteIdentity() { }
        public void Dispose() => _ecdsa.Dispose();
    }

    [Fact]
    public void EvaluateReadiness_PrioritizesGatewaylessHotspotAdapterOverHyperVVirtualSwitches()
    {
        var wslVirtual = new DesktopNetworkInterface(
            Id: "wsl",
            Name: "vEthernet (WSL)",
            InterfaceType: NetworkInterfaceType.Ethernet,
            OperationalStatus: OperationalStatus.Up,
            UnicastAddresses: [new DesktopUnicastAddress(IPAddress.Parse("172.25.16.1"), IPAddress.Parse("255.255.240.0"), 20)],
            GatewayAddresses: Array.Empty<IPAddress>(),
            Description: "Hyper-V Virtual Ethernet Adapter");

        var hotspotAdapter = new DesktopNetworkInterface(
            Id: "softap",
            Name: "Local Area Connection* 12",
            InterfaceType: NetworkInterfaceType.Wireless80211,
            OperationalStatus: OperationalStatus.Up,
            UnicastAddresses: [new DesktopUnicastAddress(IPAddress.Parse("192.168.137.1"), IPAddress.Parse("255.255.255.0"), 24)],
            GatewayAddresses: Array.Empty<IPAddress>(),
            Description: "Microsoft Wi-Fi Direct Virtual Adapter #2");

        DesktopInvitationReadiness readiness = DesktopInvitationManager.EvaluateReadiness([wslVirtual, hotspotAdapter]);
        Assert.True(readiness.IsReady);
        Assert.Equal("192.168.137.1", readiness.PrimaryAddress);
        Assert.Equal(["192.168.137.1", "172.25.16.1"], readiness.CandidateAddresses);
    }

    [Fact]
    public void LanEndpointOrderer_PutsActiveLocalSubnetFirst()
    {
        var endpoints = new[]
        {
            new LanEndpoint("10.0.2.15", 45847),
            new LanEndpoint("192.168.137.1", 45847)
        };

        IReadOnlyList<LanEndpoint> ordered = LanEndpointOrderer.OrderForLocalSubnets(
            endpoints,
            localSubnetsOverride: [(IPAddress.Parse("192.168.137.42"), IPAddress.Parse("255.255.255.0"))]);

        Assert.Equal("192.168.137.1", ordered[0].Address);
        Assert.Equal("10.0.2.15", ordered[1].Address);
    }

    [Fact]
    public async Task Profile2QrPair_FallsBackWhenPrimaryEndpointPortIsUnreachable()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"glide-ep-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        using var initId = new TestIdentityStore();
        using var respId = new TestIdentityStore();
        try
        {
            var initTrust = new DesktopPersistentTrustManager(initId, new DesktopTrustStore(Path.Combine(tempRoot, "init.json")));
            var respTrust = new DesktopPersistentTrustManager(respId, new DesktopTrustStore(Path.Combine(tempRoot, "resp.json")));
            initTrust.Initialize();
            respTrust.Initialize();

            using var unusedPortSocket = new TcpListener(IPAddress.Loopback, 0);
            unusedPortSocket.Start();
            int deadPort = ((IPEndPoint)unusedPortSocket.LocalEndpoint).Port;
            unusedPortSocket.Stop();

            using var listener = new TlsSocketListener(port: 0);
            string presence = "0123456789abcdef0123456789abcdef";
            using var authority = new PairReadyWindowAuthority(
                presenceId: presence,
                deviceName: "Hotspot Host",
                platform: "windows",
                endpoints:
                [
                    new LanEndpoint("127.0.0.1", deadPort),
                    new LanEndpoint("127.0.0.1", listener.BoundPort)
                ],
                serverSpkiSha256Hex: listener.LocalSpkiSha256);

            Task<Profile2PairOutcome> serverTask = Task.Run(async () =>
            {
                await using var conn = await listener.AcceptConnectionAsync();
                LanSessionDispatchKind kind = await LanSessionPreambleInspector.InspectAndPrepareAsync(conn);
                Assert.Equal(LanSessionDispatchKind.Profile2Gld2, kind);
                var open = Assert.IsType<Profile2Message.SessionOpen>(await Profile2WireCodec.ReadMessageAsync(conn.TransportStream));
                return await Profile2PairingEngine.HandleResponderPairOnlySessionAsync(
                    conn, open, authority, isBusy: false, "Hotspot Host", "windows", respTrust,
                    (_, _) => Task.FromResult(true));
            });

            Profile2PairOutcome clientOutcome = await Profile2PairingEngine.RunInitiatorQrPairAsync(
                invitation: authority.QrInvitation,
                localDeviceName: "Client Phone",
                localPlatform: "android",
                trustManager: initTrust,
                approvePeerAsync: (_, _) => Task.FromResult(true),
                tcpConnectTimeout: TimeSpan.FromSeconds(2));

            Profile2PairOutcome serverOutcome = await serverTask;
            Assert.True(clientOutcome.Succeeded, clientOutcome.UserMessage);
            Assert.True(serverOutcome.Succeeded, serverOutcome.UserMessage);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
