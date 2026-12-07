using System.IO;
using System.Net;
using System.Security.Cryptography;
using Glide.Core.Pairing;
using Glide.Core.Models;
using Glide.Core.Security;
using Glide.Core.Storage;
using Glide.Desktop;
using Glide.Desktop.Pairing;
using Glide.Desktop.Services;
using Glide.Transport.Discovery;
using Glide.Transport.Framing;
using Glide.Transport.Sockets;
using Xunit;

namespace Glide.Tests;

public sealed class DesktopPairingCoordinatorTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task TrustedBatchResumesRemainingFilesAndDoesNotRepeatCommittedFiles(bool senderInitiates, bool changeSource)
    {
        string root = Path.Combine(Path.GetTempPath(), $"glide-live-resume-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var senderIdentity = new InMemoryIdentityStore();
            using var receiverIdentity = new InMemoryIdentityStore();
            var senderTrust = new DesktopPersistentTrustManager(senderIdentity, new DesktopTrustStore(Path.Combine(root, "s.json")));
            var receiverTrust = new DesktopPersistentTrustManager(receiverIdentity, new DesktopTrustStore(Path.Combine(root, "r.json")));
            senderTrust.Initialize();
            receiverTrust.Initialize();
            void Enroll(DesktopPersistentTrustManager local, DesktopPersistentTrustManager peer, string name) =>
                local.EnrollVerifiedPeer(new VerifiedDesktopPeerIdentity(peer.LocalFingerprintHex(),
                    Convert.ToHexStringLower(peer.LocalPublicKeyDer()), name, "windows"), userApproved: true);
            Enroll(senderTrust, receiverTrust, "Receiver");
            Enroll(receiverTrust, senderTrust, "Sender");
            var senderJournal = new DesktopResumeStore(Path.Combine(root, "sr"));
            var receiverJournal = new DesktopResumeStore(Path.Combine(root, "rr"));
            var senderLocal = new DesktopReceiveRequest(
                new QuarantineStagingStore(Path.Combine(root, "stg-s"), Path.Combine(root, "dst-s")),
                TrustManager: senderTrust, ResumeStore: senderJournal);
            string received = Path.Combine(root, "dst-r");
            var receiverLocal = new DesktopReceiveRequest(
                new QuarantineStagingStore(Path.Combine(root, "stg-r"), received),
                TrustManager: receiverTrust, ResumeStore: receiverJournal);
            string a = Path.Combine(root, "a.txt");
            string b = Path.Combine(root, "b.bin");
            string c = Path.Combine(root, "c.txt");
            File.WriteAllText(a, "First");
            byte[] bytes = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 271);
            File.WriteAllBytes(b, bytes);
            File.WriteAllBytes(c, []);
            var senderEngine = new DesktopTransferEngine(ioOptions: new DesktopTransferIoOptions { EnableBoundedPipeline = false });
            var receiverEngine = new DesktopTransferEngine(ioOptions: new DesktopTransferIoOptions { EnableBoundedPipeline = false });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var initial = new TlsSocketListener(0);
            var originalReceiver = Task.Run(async () =>
            {
                await using var conn = await initial.AcceptConnectionAsync(timeout.Token);
                await LanSessionPreambleInspector.InspectAndPrepareAsync(conn, timeout.Token);
                var open = Assert.IsType<Profile2Message.SessionOpen>(
                    await Profile2WireCodec.ReadMessageAsync(conn.TransportStream, timeout.Token));
                return await receiverEngine.ReceiveTrustedAsync(conn, open, receiverLocal, new ResumeInteraction(progress =>
                {
                    if (progress.ItemName == "b.bin" && progress.TransferredBytes >= 1024 * 1024 + 5)
                        conn.AbortTransport();
                }), cancellationToken: timeout.Token);
            }, timeout.Token);
            var sent = await senderEngine.SendTrustedAsync(new DesktopSendRequest("127.0.0.1", initial.BoundPort,
                [new(a), new(b), new(c)], TrustManager: senderTrust,
                ExpectedPeerFingerprintHex: receiverTrust.LocalFingerprintHex(), ResumeStore: senderJournal,
                CandidateEndpoints: [new("127.0.0.1", initial.BoundPort)]), new ResumeInteraction(), timeout.Token);
            var interrupted = await originalReceiver;
            Assert.False(sent.Success);
            Assert.False(interrupted.Success);
            Assert.True(File.Exists(Path.Combine(received, "a.txt")), $"{sent.Message} / {interrupted.Message}");
            Assert.Equal("First", File.ReadAllText(Path.Combine(received, "a.txt")));
            var senderBatch = Assert.Single(await senderJournal.ListAcceptedBatchesAsync(timeout.Token));
            var receiverBatch = Assert.Single(await receiverJournal.ListAcceptedBatchesAsync(timeout.Token));
            Assert.Equal(1, receiverBatch.VerifiedCount);
            var partial = await receiverJournal.LoadAsync(new SessionId(receiverBatch.Manifest.SessionId),
                new ItemId(receiverBatch.Manifest.Items[1].Id), timeout.Token);
            Assert.Equal(1024 * 1024, partial?.ContiguousByteOffset);
            if (changeSource)
            {
                bytes[^1] ^= 0xff;
                File.WriteAllBytes(b, bytes);
            }

            using var reconnect = new TlsSocketListener(0);
            int approvals = 0;
            var incoming = Task.Run(async () =>
            {
                await using var conn = await reconnect.AcceptConnectionAsync(timeout.Token);
                await LanSessionPreambleInspector.InspectAndPrepareAsync(conn, timeout.Token);
                var open = Assert.IsType<Profile2Message.SessionOpen>(
                    await Profile2WireCodec.ReadMessageAsync(conn.TransportStream, timeout.Token));
                return await (senderInitiates ? receiverEngine : senderEngine).ReceiveTrustedResumeAsync(conn, open,
                    senderInitiates ? receiverLocal : senderLocal, new ResumeInteraction(approval: () => approvals++),
                    cancellationToken: timeout.Token);
            }, timeout.Token);
            var resumed = await (senderInitiates ? senderEngine : receiverEngine).ResumeTrustedAsync(
                new DesktopResumeRequest(senderInitiates ? senderBatch : receiverBatch,
                    senderInitiates ? senderLocal : receiverLocal, [new(new("127.0.0.1", reconnect.BoundPort), false, true)]),
                new ResumeInteraction(approval: () => approvals++), timeout.Token);
            var inbound = await incoming;
            if (changeSource)
            {
                Assert.False(resumed.Success);
                Assert.False(inbound.Success);
                Assert.False(File.Exists(Path.Combine(received, "b.bin")));
                Assert.False(File.Exists(Path.Combine(received, "c.txt")));
                Assert.Single(Directory.GetFiles(received, "a*"));
                return;
            }
            Assert.True(resumed.Success, $"{resumed.Message} / {inbound.Message}");
            Assert.True(inbound.Success, inbound.Message);
            Assert.Equal(0, approvals);
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(received, "b.bin")));
            Assert.Equal(0, new FileInfo(Path.Combine(received, "c.txt")).Length);
            Assert.Single(Directory.GetFiles(received, "a*"));
            Assert.Empty(await senderJournal.ListAcceptedBatchesAsync(timeout.Token));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task StopActiveTransferForResume_PausesMultiFileBatch_PreservesVerifiedPrefix_AndCompletesOnResume()
    {
        string root = Path.Combine(Path.GetTempPath(), $"glide-stop-resume-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var senderIdentity = new InMemoryIdentityStore();
            using var receiverIdentity = new InMemoryIdentityStore();
            var senderTrust = new DesktopPersistentTrustManager(senderIdentity, new DesktopTrustStore(Path.Combine(root, "s.json")));
            var receiverTrust = new DesktopPersistentTrustManager(receiverIdentity, new DesktopTrustStore(Path.Combine(root, "r.json")));
            senderTrust.Initialize();
            receiverTrust.Initialize();
            void Enroll(DesktopPersistentTrustManager local, DesktopPersistentTrustManager peer, string name) =>
                local.EnrollVerifiedPeer(new VerifiedDesktopPeerIdentity(peer.LocalFingerprintHex(),
                    Convert.ToHexStringLower(peer.LocalPublicKeyDer()), name, "windows"), userApproved: true);
            Enroll(senderTrust, receiverTrust, "Receiver");
            Enroll(receiverTrust, senderTrust, "Sender");
            var senderJournal = new DesktopResumeStore(Path.Combine(root, "sr"));
            var receiverJournal = new DesktopResumeStore(Path.Combine(root, "rr"));
            string received = Path.Combine(root, "dst-r");
            var senderLocal = new DesktopReceiveRequest(
                new QuarantineStagingStore(Path.Combine(root, "stg-s"), Path.Combine(root, "dst-s")),
                TrustManager: senderTrust, ResumeStore: senderJournal);
            var receiverLocal = new DesktopReceiveRequest(
                new QuarantineStagingStore(Path.Combine(root, "stg-r"), received),
                TrustManager: receiverTrust, ResumeStore: receiverJournal);
            string a = Path.Combine(root, "a.txt");
            string b = Path.Combine(root, "b.bin");
            File.WriteAllText(a, "First");
            byte[] bytes = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 123);
            File.WriteAllBytes(b, bytes);
            var senderEngine = new DesktopTransferEngine(ioOptions: new DesktopTransferIoOptions { EnableBoundedPipeline = false });
            var receiverEngine = new DesktopTransferEngine(ioOptions: new DesktopTransferIoOptions { EnableBoundedPipeline = false });
            await using var senderRuntime = new DesktopTransferRuntime(senderEngine);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var initial = new TlsSocketListener(0);

            var incoming = Task.Run(async () =>
            {
                await using var conn = await initial.AcceptConnectionAsync(timeout.Token);
                await LanSessionPreambleInspector.InspectAndPrepareAsync(conn, timeout.Token);
                var open = Assert.IsType<Profile2Message.SessionOpen>(
                    await Profile2WireCodec.ReadMessageAsync(conn.TransportStream, timeout.Token));
                return await receiverEngine.ReceiveTrustedAsync(conn, open, receiverLocal, new ResumeInteraction(),
                    cancellationToken: timeout.Token);
            }, timeout.Token);

            int stopped = 0;
            var sendTask = senderRuntime.SendAsync(new DesktopSendRequest("127.0.0.1", initial.BoundPort,
                [new(a), new(b)], TrustManager: senderTrust,
                ExpectedPeerFingerprintHex: receiverTrust.LocalFingerprintHex(), ResumeStore: senderJournal,
                CandidateEndpoints: [new("127.0.0.1", initial.BoundPort)]),
                new ResumeInteraction(progress =>
                {
                    if (progress.ItemName == "b.bin" && progress.TransferredBytes >= 1024 * 1024 &&
                        Interlocked.Exchange(ref stopped, 1) == 0)
                    {
                        senderRuntime.StopActiveTransferForResume();
                    }
                }),
                timeout.Token);

            var stoppedResult = await sendTask;
            var receiverInterrupted = await incoming;
            Assert.True(stoppedResult.Paused, stoppedResult.Message);
            Assert.False(stoppedResult.Cancelled);
            Assert.Equal(DesktopTransferPhase.Paused, senderRuntime.Snapshot.Phase);
            Assert.True(receiverInterrupted.Paused, receiverInterrupted.Message);
            Assert.True(File.Exists(Path.Combine(received, "a.txt")));

            var senderBatch = Assert.Single(await senderJournal.ListAcceptedBatchesAsync(timeout.Token));
            Assert.Single(await receiverJournal.ListAcceptedBatchesAsync(timeout.Token));

            using var reconnect = new TlsSocketListener(0);
            int approvals = 0;
            var resumeIncoming = Task.Run(async () =>
            {
                await using var conn = await reconnect.AcceptConnectionAsync(timeout.Token);
                await LanSessionPreambleInspector.InspectAndPrepareAsync(conn, timeout.Token);
                var open = Assert.IsType<Profile2Message.SessionOpen>(
                    await Profile2WireCodec.ReadMessageAsync(conn.TransportStream, timeout.Token));
                return await receiverEngine.ReceiveTrustedResumeAsync(conn, open, receiverLocal,
                    new ResumeInteraction(approval: () => approvals++), cancellationToken: timeout.Token);
            }, timeout.Token);

            var resumed = await senderEngine.ResumeTrustedAsync(
                new DesktopResumeRequest(senderBatch, senderLocal, [new(new("127.0.0.1", reconnect.BoundPort), false, true)]),
                new ResumeInteraction(approval: () => approvals++), timeout.Token);
            var inbound = await resumeIncoming;
            Assert.True(resumed.Success, resumed.Message);
            Assert.True(inbound.Success, inbound.Message);
            Assert.Equal(0, approvals);
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(received, "b.bin")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ResumeInteraction(Action<DesktopTransferProgress>? progress = null, Action? approval = null)
        : DesktopTransferInteractionBase
    {
        public override void OnProgress(DesktopTransferProgress snapshot) => progress?.Invoke(snapshot);
        public override Task<bool> ConfirmOfferAsync(DesktopOffer offer, CancellationToken cancellationToken)
        {
            approval?.Invoke();
            return Task.FromResult(true);
        }
    }

    private sealed class InMemoryIdentityStore : IDesktopPersistentIdentityStore, IDisposable
    {
        private readonly ECDsa _ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public bool HasIdentity() => true;

        public byte[] GetOrCreatePublicKeyDer() => _ecdsa.ExportSubjectPublicKeyInfo();

        public string GetFingerprintHex() =>
            Convert.ToHexStringLower(SHA256.HashData(GetOrCreatePublicKeyDer()));

        public byte[] SignTranscript(ReadOnlySpan<byte> transcript) =>
            _ecdsa.SignData(transcript, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        public void DeleteIdentity() { }

        public void Dispose() => _ecdsa.Dispose();
    }

    [Fact]
    public void IsAllowedLocalLanAddress_RejectsLoopbackLinkLocalAndPublicWan_AllowsRfc1918()
    {
        Assert.False(DesktopPairingCoordinator.IsAllowedLocalLanAddress(IPAddress.Loopback));
        Assert.False(DesktopPairingCoordinator.IsAllowedLocalLanAddress(IPAddress.Parse("169.254.12.34")));
        Assert.False(DesktopPairingCoordinator.IsAllowedLocalLanAddress(IPAddress.Parse("8.8.8.8")));

        Assert.True(DesktopPairingCoordinator.IsAllowedLocalLanAddress(IPAddress.Parse("192.168.1.42")));
        Assert.True(DesktopPairingCoordinator.IsAllowedLocalLanAddress(IPAddress.Parse("10.0.0.15")));
        Assert.True(DesktopPairingCoordinator.IsAllowedLocalLanAddress(IPAddress.Parse("172.20.4.9")));
    }

    [Fact]
    public async Task TrustedResumeWithoutRuntimeReturnsUnsupportedWithoutRoutingToSend()
    {
        string root = Path.Combine(Path.GetTempPath(), $"glide-resume-router-{Guid.NewGuid():N}");
        using var identity = new InMemoryIdentityStore();
        using var mdns = new MdnsDiscoveryService();
        using var listener = new TlsSocketListener(port: 0);
        using var coordinator = new DesktopPairingCoordinator(
            new DesktopPersistentTrustManager(identity, new DesktopTrustStore(Path.Combine(root, "trust.json"))),
            new DesktopInvitationManager(), mdns, () => "Receiver",
            _ => Task.FromResult(listener), () => { }, () => false, addressPolicy: _ => true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var server = Task.Run(async () =>
        {
            await using var connection = await listener.AcceptConnectionAsync(timeout.Token);
            Assert.Equal(LanSessionDispatchKind.Profile2Gld2,
                await LanSessionPreambleInspector.InspectAndPrepareAsync(connection, timeout.Token));
            await DesktopProfile2Router.RouteAsync(connection, coordinator,
                (_, _, _) => throw new InvalidOperationException("Resume cannot enter the ordinary send flow"), timeout.Token);
        }, timeout.Token);
        var client = new TlsSocketClient();
        await using var sender = await client.ConnectAsync(
            IPAddress.Loopback.ToString(), listener.BoundPort, expectedSpkiSha256: null, timeout.Token);
        var open = new Profile2Message.SessionOpen(
            SessionId: Guid.NewGuid().ToString(),
            Purpose: Profile2Constants.PurposeTrustedResume,
            AuthMethod: Profile2Constants.AuthMethodIdentityV1,
            InitiatorNonce: InvitationCodec.ToUnpaddedBase64Url(new byte[32]),
            InitiatorDeviceName: "Sender",
            InitiatorPlatform: "windows",
            InitiatorIdentityPublicKey: InvitationCodec.ToUnpaddedBase64Url(identity.GetOrCreatePublicKeyDer()),
            ExpectedPeerIdentityFingerprint: identity.GetFingerprintHex(),
            OriginalSessionId: Guid.NewGuid().ToString(),
            ItemId: Guid.NewGuid().ToString(),
            InitiatorRole: "sender",
            ResumeManifestDigest: new string('a', 64));
        await LanSessionPreambleInspector.WriteGld2PreambleAsync(sender.TransportStream, timeout.Token);
        await Profile2WireCodec.WriteMessageAsync(sender.TransportStream, open, timeout.Token);
        var ack = Assert.IsType<Profile2Message.SessionOpenAck>(
            await Profile2WireCodec.ReadMessageAsync(sender.TransportStream, timeout.Token));
        Assert.False(ack.Accepted);
        Assert.Equal(Profile2Constants.ErrorUnsupportedVersion, ack.ErrorCode);
        Assert.Equal(open.SessionId, ack.SessionId);
        await server;
    }

    [Fact]
    public async Task StartReadyAsync_PublishesCodeLinkAndLocalEndpointsInDiagnostic()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"glide-pair-coord-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        using var idStore = new InMemoryIdentityStore();
        using var mdns = new MdnsDiscoveryService();
        using var listener = new TlsSocketListener(port: 0);
        try
        {
            var trust = new DesktopPersistentTrustManager(
                idStore,
                new DesktopTrustStore(Path.Combine(tempRoot, "trust.json")));
            trust.Initialize();

            var invManager = new DesktopInvitationManager();
            using var coordinator = new DesktopPairingCoordinator(
                trust,
                invManager,
                mdns,
                () => "Target-PC",
                _ => Task.FromResult(listener),
                () => { },
                () => false,
                addressPolicy: _ => true);

            await coordinator.StartReadyAsync();
            var snap = coordinator.Snapshot;

            Assert.Equal(DesktopPairingPhase.TargetReady, snap.Phase);
            Assert.Matches(@"^\d{3} \d{3}$", snap.Code);
            Assert.StartsWith("glide://pair/v2#", snap.QrUri);
            Assert.Equal("Enter this code on the other computer.", snap.Message);
            Assert.Contains($":{listener.BoundPort}", snap.Diagnostic);
            Assert.True(coordinator.IsReadyWindowActive);

            coordinator.Cancel();
            Assert.Equal(DesktopPairingPhase.Idle, coordinator.Snapshot.Phase);
            Assert.False(coordinator.IsReadyWindowActive);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PairWithAddressAsync_CompletesSpake2PinPairAndEnrollsBothPeers()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"glide-pair-coord-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        using var initId = new InMemoryIdentityStore();
        using var respId = new InMemoryIdentityStore();
        using var initMdns = new MdnsDiscoveryService();
        using var respMdns = new MdnsDiscoveryService();
        using var listener = new TlsSocketListener(port: 0);
        try
        {
            var initTrust = new DesktopPersistentTrustManager(
                initId,
                new DesktopTrustStore(Path.Combine(tempRoot, "init-trust.json")));
            var respTrust = new DesktopPersistentTrustManager(
                respId,
                new DesktopTrustStore(Path.Combine(tempRoot, "resp-trust.json")));
            initTrust.Initialize();
            respTrust.Initialize();

            var initInv = new DesktopInvitationManager();
            var respInv = new DesktopInvitationManager();

            using var initiator = new DesktopPairingCoordinator(
                initTrust,
                initInv,
                initMdns,
                () => "Initiator-Desktop",
                _ => Task.FromResult(listener),
                () => { },
                () => false,
                addressPolicy: _ => true);

            using var responder = new DesktopPairingCoordinator(
                respTrust,
                respInv,
                respMdns,
                () => "Responder-Desktop",
                _ => Task.FromResult(listener),
                () => { },
                () => false,
                addressPolicy: _ => true);

            responder.Changed += snap =>
            {
                if (snap.Phase == DesktopPairingPhase.TargetApproval)
                {
                    responder.Approve();
                }
            };

            await responder.StartReadyAsync();
            var readySnap = responder.Snapshot;
            string rawPin = readySnap.Code.Replace(" ", "");

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var serverTask = Task.Run(async () =>
            {
                await using var conn = await listener.AcceptConnectionAsync(cts.Token);
                var kind = await LanSessionPreambleInspector.InspectAndPrepareAsync(conn, cts.Token);
                Assert.Equal(LanSessionDispatchKind.Profile2Gld2, kind);
                await DesktopProfile2Router.RouteAsync(conn, responder, null, cts.Token);
            }, cts.Token);

            await Task.WhenAll(
                initiator.PairWithAddressAsync($"127.0.0.1:{listener.BoundPort}", rawPin),
                serverTask);

            Assert.Equal(DesktopPairingPhase.Success, initiator.Snapshot.Phase);
            Assert.Equal("Paired with Responder-Desktop", initiator.Snapshot.Message);
            Assert.Equal(DesktopPairingPhase.Success, responder.Snapshot.Phase);
            Assert.Equal("Paired with Initiator-Desktop", responder.Snapshot.Message);

            var initSaved = initTrust.GetTrustedPeer(respTrust.LocalFingerprintHex());
            var respSaved = respTrust.GetTrustedPeer(initTrust.LocalFingerprintHex());
            Assert.NotNull(initSaved);
            Assert.NotNull(respSaved);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PairWithLinkAsync_RejectsTransferV1Uri_SucceedsWithPairOnlyV2Uri()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"glide-pair-coord-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        using var initId = new InMemoryIdentityStore();
        using var respId = new InMemoryIdentityStore();
        using var initMdns = new MdnsDiscoveryService();
        using var respMdns = new MdnsDiscoveryService();
        using var listener = new TlsSocketListener(port: 0);
        try
        {
            var initTrust = new DesktopPersistentTrustManager(
                initId,
                new DesktopTrustStore(Path.Combine(tempRoot, "init-trust.json")));
            var respTrust = new DesktopPersistentTrustManager(
                respId,
                new DesktopTrustStore(Path.Combine(tempRoot, "resp-trust.json")));
            initTrust.Initialize();
            respTrust.Initialize();

            var initInv = new DesktopInvitationManager();
            var respInv = new DesktopInvitationManager();

            using var initiator = new DesktopPairingCoordinator(
                initTrust,
                initInv,
                initMdns,
                () => "Initiator-Phone",
                _ => Task.FromResult(listener),
                () => { },
                () => false,
                addressPolicy: _ => true);

            using var responder = new DesktopPairingCoordinator(
                respTrust,
                respInv,
                respMdns,
                () => "Responder-PC",
                _ => Task.FromResult(listener),
                () => { },
                () => false,
                addressPolicy: _ => true);

            responder.Changed += snap =>
            {
                if (snap.Phase == DesktopPairingPhase.TargetApproval)
                {
                    responder.Approve();
                }
            };

            var v1Inv = respInv.CreateReceiverInvitation(listener, "Sender", listener.BoundPort);
            string v1Uri = InvitationCodec.Encode(v1Inv);

            await initiator.PairWithLinkAsync(v1Uri);
            Assert.Equal(DesktopPairingPhase.UseLink, initiator.Snapshot.Phase);
            Assert.Contains("sends files", initiator.Snapshot.Message, StringComparison.OrdinalIgnoreCase);

            await responder.StartReadyAsync();
            var readySnap = responder.Snapshot;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var serverTask = Task.Run(async () =>
            {
                await using var conn = await listener.AcceptConnectionAsync(cts.Token);
                var kind = await LanSessionPreambleInspector.InspectAndPrepareAsync(conn, cts.Token);
                Assert.Equal(LanSessionDispatchKind.Profile2Gld2, kind);
                await DesktopProfile2Router.RouteAsync(conn, responder, null, cts.Token);
            }, cts.Token);

            await Task.WhenAll(
                initiator.PairWithLinkAsync(readySnap.QrUri),
                serverTask);

            Assert.Equal(DesktopPairingPhase.Success, initiator.Snapshot.Phase);
            Assert.Equal("Paired with Responder-PC", initiator.Snapshot.Message);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ReceiverInitiatedStopForResume_PausesBothPeers_AndCompletesAndPurgesBothJournals()
    {
        string root = Path.Combine(Path.GetTempPath(), $"glide-rx-stop-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var senderIdentity = new InMemoryIdentityStore();
            using var receiverIdentity = new InMemoryIdentityStore();
            var senderTrust = new DesktopPersistentTrustManager(senderIdentity, new DesktopTrustStore(Path.Combine(root, "s.json")));
            var receiverTrust = new DesktopPersistentTrustManager(receiverIdentity, new DesktopTrustStore(Path.Combine(root, "r.json")));
            senderTrust.Initialize();
            receiverTrust.Initialize();
            void Enroll(DesktopPersistentTrustManager local, DesktopPersistentTrustManager peer, string name) =>
                local.EnrollVerifiedPeer(new VerifiedDesktopPeerIdentity(peer.LocalFingerprintHex(),
                    Convert.ToHexStringLower(peer.LocalPublicKeyDer()), name, "windows"), userApproved: true);
            Enroll(senderTrust, receiverTrust, "Receiver");
            Enroll(receiverTrust, senderTrust, "Sender");
            var senderJournal = new DesktopResumeStore(Path.Combine(root, "sr"));
            var receiverJournal = new DesktopResumeStore(Path.Combine(root, "rr"));
            string received = Path.Combine(root, "dst-r");
            var senderLocal = new DesktopReceiveRequest(
                new QuarantineStagingStore(Path.Combine(root, "stg-s"), Path.Combine(root, "dst-s")),
                TrustManager: senderTrust, ResumeStore: senderJournal);
            var receiverLocal = new DesktopReceiveRequest(
                new QuarantineStagingStore(Path.Combine(root, "stg-r"), received),
                TrustManager: receiverTrust, ResumeStore: receiverJournal);
            string a = Path.Combine(root, "a.txt");
            string b = Path.Combine(root, "b.bin");
            File.WriteAllText(a, "First");
            byte[] bytes = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 123);
            File.WriteAllBytes(b, bytes);
            var senderEngine = new DesktopTransferEngine(ioOptions: new DesktopTransferIoOptions { EnableBoundedPipeline = false });
            var receiverEngine = new DesktopTransferEngine(ioOptions: new DesktopTransferIoOptions { EnableBoundedPipeline = false });
            await using var senderRuntime = new DesktopTransferRuntime(senderEngine);
            await using var receiverRuntime = new DesktopTransferRuntime(receiverEngine);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var initial = new TlsSocketListener(0);

            int receiverStopped = 0;
            var incoming = Task.Run(async () =>
            {
                await using var conn = await initial.AcceptConnectionAsync(timeout.Token);
                await LanSessionPreambleInspector.InspectAndPrepareAsync(conn, timeout.Token);
                var open = Assert.IsType<Profile2Message.SessionOpen>(
                    await Profile2WireCodec.ReadMessageAsync(conn.TransportStream, timeout.Token));
                return await receiverRuntime.ReceiveTrustedAsync(conn, open, receiverLocal,
                    new ResumeInteraction(progress =>
                    {
                        if (progress.ItemName == "b.bin" && progress.TransferredBytes >= 1024 * 1024 &&
                            Interlocked.Exchange(ref receiverStopped, 1) == 0)
                        {
                            receiverRuntime.StopActiveTransferForResume();
                        }
                    }),
                    cancellationToken: timeout.Token);
            }, timeout.Token);

            var senderResult = await senderRuntime.SendAsync(new DesktopSendRequest("127.0.0.1", initial.BoundPort,
                [new(a), new(b)], TrustManager: senderTrust,
                ExpectedPeerFingerprintHex: receiverTrust.LocalFingerprintHex(), ResumeStore: senderJournal,
                CandidateEndpoints: [new("127.0.0.1", initial.BoundPort)]),
                new ResumeInteraction(),
                timeout.Token);

            var receiverResult = await incoming;
            Assert.True(receiverResult.Paused, receiverResult.Message);
            Assert.Equal(DesktopTransferPhase.Paused, receiverRuntime.Snapshot.Phase);
            Assert.True(senderResult.Paused, senderResult.Message);
            Assert.Equal(DesktopTransferPhase.Paused, senderRuntime.Snapshot.Phase);

            var senderBatch = Assert.Single(await senderJournal.ListAcceptedBatchesAsync(timeout.Token));
            Assert.Single(await receiverJournal.ListAcceptedBatchesAsync(timeout.Token));

            using var reconnect = new TlsSocketListener(0);
            var resumeIncoming = Task.Run(async () =>
            {
                await using var conn = await reconnect.AcceptConnectionAsync(timeout.Token);
                await LanSessionPreambleInspector.InspectAndPrepareAsync(conn, timeout.Token);
                var open = Assert.IsType<Profile2Message.SessionOpen>(
                    await Profile2WireCodec.ReadMessageAsync(conn.TransportStream, timeout.Token));
                return await receiverRuntime.ReceiveTrustedResumeAsync(conn, open, receiverLocal,
                    new ResumeInteraction(), cancellationToken: timeout.Token);
            }, timeout.Token);

            var resumed = await senderRuntime.ResumeTrustedAsync(
                new DesktopResumeRequest(senderBatch, senderLocal, [new(new("127.0.0.1", reconnect.BoundPort), false, true)]),
                new ResumeInteraction(), timeout.Token);
            var inbound = await resumeIncoming;
            Assert.True(resumed.Success, resumed.Message);
            Assert.True(inbound.Success, inbound.Message);
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(received, "b.bin")));
            Assert.Empty(await senderJournal.ListAcceptedBatchesAsync(timeout.Token));
            Assert.Empty(await receiverJournal.ListAcceptedBatchesAsync(timeout.Token));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ResumeTrustedAsync_WhenPeerUnreachable_RemainsPausedWithoutFailing()
    {
        string root = Path.Combine(Path.GetTempPath(), $"glide-resume-unreachable-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var senderIdentity = new InMemoryIdentityStore();
            using var receiverIdentity = new InMemoryIdentityStore();
            var senderTrust = new DesktopPersistentTrustManager(senderIdentity, new DesktopTrustStore(Path.Combine(root, "s.json")));
            var receiverTrust = new DesktopPersistentTrustManager(receiverIdentity, new DesktopTrustStore(Path.Combine(root, "r.json")));
            senderTrust.Initialize();
            receiverTrust.Initialize();
            senderTrust.EnrollVerifiedPeer(new VerifiedDesktopPeerIdentity(receiverTrust.LocalFingerprintHex(),
                Convert.ToHexStringLower(receiverTrust.LocalPublicKeyDer()), "Receiver", "windows"), userApproved: true);
            var senderJournal = new DesktopResumeStore(Path.Combine(root, "sr"));
            var senderLocal = new DesktopReceiveRequest(
                new QuarantineStagingStore(Path.Combine(root, "stg-s"), Path.Combine(root, "dst-s")),
                TrustManager: senderTrust, ResumeStore: senderJournal);

            byte[] payload = RandomNumberGenerator.GetBytes(2048);
            string digest = Convert.ToHexStringLower(SHA256.HashData(payload));
            var originalSession = new SessionId("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
            var batchId = new BatchId("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
            var itemId = new ItemId("cccccccc-cccc-4ccc-8ccc-cccccccccccc");
            var manifest = new ResumeBatchManifest(
                originalSession,
                batchId,
                senderTrust.LocalFingerprintHex(),
                receiverTrust.LocalFingerprintHex(),
                [new ResumeBatchManifest.Item(itemId, "big.bin", null, payload.Length, 1024, new string('d', 64), digest)]);
            await senderJournal.SaveAcceptedBatchAsync(
                manifest,
                DesktopResumeJournalRoles.Sender);

            using var unusedPortListener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            unusedPortListener.Start();
            int deadPort = ((IPEndPoint)unusedPortListener.LocalEndpoint).Port;
            unusedPortListener.Stop();

            var batch = Assert.Single(await senderJournal.ListAcceptedBatchesAsync());
            var engine = new DesktopTransferEngine(timeoutPolicy: new DesktopTimeoutPolicy
            {
                TotalCandidateBudget = TimeSpan.FromSeconds(3),
                TcpConnectTimeout = TimeSpan.FromMilliseconds(500)
            });
            var result = await engine.ResumeTrustedAsync(
                new DesktopResumeRequest(batch, senderLocal, [new(new("127.0.0.1", deadPort), false, true)]),
                new ResumeInteraction());

            Assert.True(result.Paused, result.Message);
            Assert.False(result.Success);
            Assert.Equal(originalSession.Value, result.ResumableSessionId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
