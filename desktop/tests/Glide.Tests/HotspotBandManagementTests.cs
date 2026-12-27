using Glide.Core.Pairing;
using Glide.Desktop;
using Glide.Desktop.Network;
using Glide.Transport.Discovery;

namespace Glide.Tests;

public sealed class HotspotBandManagementTests
{
    [Fact]
    public void BandScorer_Prefers5GhzAtCloseAndMediumRange_And24GhzAtLongRange()
    {
        var close5G = new DiscoveredHotspotNetwork("GLIDE-BR1-7K3M-HOST", "WPA2", 90, "5 GHz", Kind: DiscoveredHotspotKind.GlideDirectBridge, RadioType: "802.11ax", Channel: 36);
        var close24G = new DiscoveredHotspotNetwork("GLIDE-BR1-7K3M-HOST", "WPA2", 90, "2.4 GHz", Kind: DiscoveredHotspotKind.GlideDirectBridge, RadioType: "802.11ax", Channel: 11);

        HotspotBandScoreResult scoreClose5 = HotspotBandScorer.EvaluateScanCandidate(close5G);
        HotspotBandScoreResult scoreClose24 = HotspotBandScorer.EvaluateScanCandidate(close24G);

        Assert.InRange(scoreClose5.Score, 80, 98);
        Assert.InRange(scoreClose24.Score, 45, 58);
        Assert.True(scoreClose5.Score > scoreClose24.Score + 25);
        Assert.False(scoreClose5.RecommendLongRange24GhzFallback);
        Assert.Equal(HotspotTransportTier.UltraMultiGigOr5Ghz, scoreClose5.Tier);

        // Medium range (-72 dBm, 56% signal) 5 GHz Wi-Fi 6 must stay comfortably above downshift threshold.
        var medium5G = new DiscoveredHotspotNetwork("GLIDE-BR1-7K3M-HOST", "WPA2", 56, "5 GHz", Kind: DiscoveredHotspotKind.GlideDirectBridge, RadioType: "802.11ax", Channel: 36);
        HotspotBandScoreResult scoreMedium5 = HotspotBandScorer.EvaluateScanCandidate(medium5G);
        Assert.True(scoreMedium5.Score >= 60, $"Expected -72 dBm 5 GHz Wi-Fi 6 score >= 60, got {scoreMedium5.Score}");
        Assert.False(scoreMedium5.RecommendLongRange24GhzFallback);

        // Long distance: 5 GHz collapses to 22% (-89 dBm), 2.4 GHz holds 50% (-75 dBm).
        var weak5G = new DiscoveredHotspotNetwork("GLIDE-BR1-7K3M-HOST", "WPA2", 22, "5 GHz", Kind: DiscoveredHotspotKind.GlideDirectBridge, RadioType: "802.11ax", Channel: 36);
        var steady24G = new DiscoveredHotspotNetwork("GLIDE-BR1-7K3M-HOST", "WPA2", 50, "2.4 GHz", Kind: DiscoveredHotspotKind.GlideDirectBridge, RadioType: "802.11ax", Channel: 11);

        HotspotBandScoreResult scoreWeak5 = HotspotBandScorer.EvaluateScanCandidate(weak5G);
        HotspotBandScoreResult scoreSteady24 = HotspotBandScorer.EvaluateScanCandidate(steady24G);

        Assert.True(scoreWeak5.RecommendLongRange24GhzFallback);
        Assert.True(scoreWeak5.Score < HotspotBandScorer.LongRangeDownshiftScoreThreshold);
        Assert.True(scoreSteady24.Score > scoreWeak5.Score);

        DiscoveredHotspotNetwork? bestLongRange = HotspotBandScorer.CompareAndSelectBestCandidate([weak5G, steady24G]);
        Assert.NotNull(bestLongRange);
        Assert.Equal("2.4 GHz", bestLongRange.Band);

        DiscoveredHotspotNetwork? bestClose = HotspotBandScorer.CompareAndSelectBestCandidate([close24G, close5G]);
        Assert.NotNull(bestClose);
        Assert.Equal("5 GHz", bestClose.Band);
    }

    [Fact]
    public void BandScorer_ScoresWifi7MloAndDualAdapterAsUltraTier()
    {
        var mloTelemetry = new HotspotActiveLinkTelemetry(
            Ssid: "GLIDE-BR1-7K3M-HOST",
            Band: "5 GHz",
            Channel: 36,
            RadioType: "802.11be",
            SignalPercent: 90,
            RssiDbm: -55,
            RxRateMbps: 2400,
            TxRateMbps: 2400,
            IsMloOrDualLink: true,
            ActiveWifiAdapterCount: 1);

        HotspotBandScoreResult mloScore = HotspotBandScorer.EvaluateActiveLink(mloTelemetry);
        Assert.InRange(mloScore.Score, 95, 100);
        Assert.Equal(HotspotTransportTier.UltraMultiGigOr5Ghz, mloScore.Tier);
        Assert.Equal("Ultra", mloScore.QualityRating);
        Assert.Contains("MLO", mloScore.BandSummaryLabel);

        var dualAdapterTelemetry = new HotspotActiveLinkTelemetry(
            Ssid: "GLIDE-BR1-7K3M-HOST",
            Band: "5 GHz",
            Channel: 36,
            RadioType: "802.11ax",
            SignalPercent: 88,
            RssiDbm: -56,
            RxRateMbps: 1339,
            TxRateMbps: 1356,
            IsMloOrDualLink: true,
            ActiveWifiAdapterCount: 2,
            SecondaryBand: "2.4 GHz");

        HotspotBandScoreResult dualScore = HotspotBandScorer.EvaluateActiveLink(dualAdapterTelemetry);
        Assert.InRange(dualScore.Score, 95, 100);
        Assert.Equal(HotspotTransportTier.UltraMultiGigOr5Ghz, dualScore.Tier);
        Assert.Contains("Dual-Band Parallel", dualScore.BandSummaryLabel);
    }

    [Fact]
    public void ShouldDownshiftTo24Ghz_Enforces4SampleHysteresisBusyGuardAndOneShotLatch()
    {
        var weak = new HotspotBandScoreResult(20, 40, HotspotTransportTier.LongRange24Ghz, "5 GHz", "Weak — Fallback Recommended", true);
        var strong = new HotspotBandScoreResult(88, 820, HotspotTransportTier.UltraMultiGigOr5Ghz, "5 GHz", "Optimal", false);

        Assert.False(HotspotBandScorer.ShouldDownshiftTo24Ghz([weak], isTransferBusy: false, alreadyDownshiftedThisSession: false));
        Assert.False(HotspotBandScorer.ShouldDownshiftTo24Ghz([weak, weak], isTransferBusy: false, alreadyDownshiftedThisSession: false));
        Assert.False(HotspotBandScorer.ShouldDownshiftTo24Ghz([weak, weak, weak], isTransferBusy: false, alreadyDownshiftedThisSession: false));
        Assert.False(HotspotBandScorer.ShouldDownshiftTo24Ghz([strong, weak, weak, weak], isTransferBusy: false, alreadyDownshiftedThisSession: false));
        Assert.False(HotspotBandScorer.ShouldDownshiftTo24Ghz([weak, weak, weak, weak], isTransferBusy: true, alreadyDownshiftedThisSession: false));
        Assert.False(HotspotBandScorer.ShouldDownshiftTo24Ghz([weak, weak, weak, weak], isTransferBusy: false, alreadyDownshiftedThisSession: true));
        Assert.True(HotspotBandScorer.ShouldDownshiftTo24Ghz([weak, weak, weak, weak], isTransferBusy: false, alreadyDownshiftedThisSession: false));
    }

    [Fact]
    public void AdaptiveLinkTransportTuner_MapsAllThreeTiersBdpScalingAndDefault()
    {
        DesktopTransferIoOptions defaultOpts = AdaptiveLinkTransportTuner.CreateIoOptions(null);
        Assert.Equal(DesktopTransferIoOptions.DefaultSocketBufferBytes, defaultOpts.SocketBufferBytes);

        var ultra = new HotspotBandScoreResult(95, 1100, HotspotTransportTier.UltraMultiGigOr5Ghz, "5 GHz (802.11ax · Ch 36)", "Ultra", false);
        DesktopTransferIoOptions ultraOpts = AdaptiveLinkTransportTuner.CreateIoOptions(ultra);
        Assert.Equal(2 * 1024 * 1024, ultraOpts.SocketBufferBytes);
        Assert.Equal(2 * 1024 * 1024, ultraOpts.WriteCoalesceBufferBytes);
        Assert.Equal(96, ultraOpts.QueueBufferCount);

        var standard = new HotspotBandScoreResult(68, 300, HotspotTransportTier.Standard5Ghz, "5 GHz (802.11ax · Ch 36)", "Good", false);
        DesktopTransferIoOptions stdOpts = AdaptiveLinkTransportTuner.CreateIoOptions(standard);
        Assert.Equal(2 * 1024 * 1024, stdOpts.SocketBufferBytes);
        Assert.Equal(1 * 1024 * 1024, stdOpts.WriteCoalesceBufferBytes);
        Assert.Equal(64, stdOpts.QueueBufferCount);

        var standardWifi5 = new HotspotBandScoreResult(68, 300, HotspotTransportTier.Standard5Ghz, "5 GHz (802.11ac · Ch 36)", "Good", false);
        DesktopTransferIoOptions wifi5Opts = AdaptiveLinkTransportTuner.CreateIoOptions(standardWifi5);
        Assert.Equal(3 * 512 * 1024, wifi5Opts.SocketBufferBytes);

        var longRange = new HotspotBandScoreResult(40, 80, HotspotTransportTier.LongRange24Ghz, "2.4 GHz", "Long-Range", false);
        DesktopTransferIoOptions lrOpts = AdaptiveLinkTransportTuner.CreateIoOptions(longRange);
        Assert.Equal(1 * 1024 * 1024, lrOpts.SocketBufferBytes);
        Assert.Equal(256 * 1024, lrOpts.WriteCoalesceBufferBytes);
        Assert.Equal(32, lrOpts.QueueBufferCount);
        Assert.Equal(TimeSpan.FromMilliseconds(1), lrOpts.MaxWriteBatchDelay);

        // Explicit BDP scaling (~20 ms RTT budget clamped to [512 KiB, 4 MiB])
        var midTel = new HotspotActiveLinkTelemetry("GLIDE-BR1-7K3M-HOST", "5 GHz", 36, "802.11ax", 85, -55, 1201, 1201);
        Assert.Equal(3_002_500, AdaptiveLinkTransportTuner.CreateIoOptions(ultra, telemetry: midTel).SocketBufferBytes);
        var lowTel = new HotspotActiveLinkTelemetry("GLIDE-BR1-7K3M-HOST", "2.4 GHz", 6, "802.11ax", 60, -70, 144, 144);
        Assert.Equal(512 * 1024, AdaptiveLinkTransportTuner.CreateIoOptions(longRange, telemetry: lowTel).SocketBufferBytes);
        var highTel = new HotspotActiveLinkTelemetry("GLIDE-BR1-7K3M-HOST", "5 GHz", 36, "802.11be", 95, -45, 2400, 2400);
        Assert.Equal(4 * 1024 * 1024, AdaptiveLinkTransportTuner.CreateIoOptions(ultra, telemetry: highTel).SocketBufferBytes);
    }

    [Fact]
    public void ParseNetshActiveLinkTelemetry_ParsesRealAx201AndDualAdapterSamples()
    {
        const string ax201Sample = """
            There is 1 interface on the system:

                Name                   : Wi-Fi
                Description            : Intel(R) Wi-Fi 6 AX201 160MHz
                State                  : connected
                SSID                   : GLIDE-BR1-CA3A-LAPTOP-0DL5ABDM
                Band                   : 2.4 GHz
                Channel                : 11
                Radio type             : 802.11ax
                Receive rate (Mbps)    : 138
                Transmit rate (Mbps)   : 155
                Signal                 : 58%
                Rssi                   : -72
            """;

        HotspotActiveLinkTelemetry? t24 = HotspotScanParsers.ParseNetshActiveLinkTelemetry(ax201Sample);
        Assert.NotNull(t24);
        Assert.Equal("2.4 GHz", t24.Band);
        Assert.Equal(11, t24.Channel);
        Assert.Equal("802.11ax", t24.RadioType);
        Assert.Equal(138, t24.RxRateMbps);
        Assert.Equal(155, t24.TxRateMbps);
        Assert.Equal(58, t24.SignalPercent);
        Assert.Equal(-72, t24.RssiDbm);
        Assert.False(t24.IsMloOrDualLink);
        Assert.Equal(1, t24.ActiveWifiAdapterCount);

        const string dualSample = """
            There are 2 interfaces on the system:

                Name                   : Wi-Fi
                State                  : connected
                SSID                   : GLIDE-BR1-7K3M-HOST
                Band                   : 5 GHz
                Channel                : 36
                Radio type             : 802.11ax
                Receive rate (Mbps)    : 1201
                Transmit rate (Mbps)   : 1201
                Signal                 : 88%
                Rssi                   : -54

                Name                   : Wi-Fi 2
                State                  : connected
                SSID                   : GLIDE-BR1-9P2Q-HOST
                Band                   : 2.4 GHz
                Channel                : 6
                Radio type             : 802.11ax
                Receive rate (Mbps)    : 144
                Transmit rate (Mbps)   : 144
                Signal                 : 84%
                Rssi                   : -58
            """;

        HotspotActiveLinkTelemetry? dual = HotspotScanParsers.ParseNetshActiveLinkTelemetry(dualSample);
        Assert.NotNull(dual);
        Assert.True(dual.IsMloOrDualLink);
        Assert.Equal(2, dual.ActiveWifiAdapterCount);
        Assert.Equal("5 GHz", dual.Band);
        Assert.Equal("2.4 GHz", dual.SecondaryBand);
        Assert.Equal(1345, dual.RxRateMbps);
    }

    [Fact]
    public void ParseNmcliActiveLinkTelemetry_Parses5GhzRateAndChannel()
    {
        const string sample = """
            no:OtherNet:40:2412 MHz:130 Mbit/s:1
            yes:GLIDE-BR1-7K3M-HOST:86:5180 MHz:866 Mbit/s:36
            """;

        HotspotActiveLinkTelemetry? tel = HotspotScanParsers.ParseNmcliActiveLinkTelemetry(sample);
        Assert.NotNull(tel);
        Assert.Equal("GLIDE-BR1-7K3M-HOST", tel.Ssid);
        Assert.Equal("5 GHz", tel.Band);
        Assert.Equal(36, tel.Channel);
        Assert.Equal(86, tel.SignalPercent);
        Assert.Equal(866, tel.RxRateMbps);
        Assert.Equal(866, tel.TxRateMbps);
    }

    [Fact]
    public void ParseNetshNetworksOutput_ExtractsRadioTypeAndChannel()
    {
        const string sample = """
            SSID 1 : GLIDE-BR1-7K3M-HOST
                Authentication          : WPA2-Personal
                BSSID 1                 : aa:bb:cc:dd:ee:01
                     Signal             : 82%
                     Radio type         : 802.11ax
                     Band               : 5 GHz
                     Channel            : 36
            """;

        IReadOnlyList<DiscoveredHotspotNetwork> nets = HotspotScanParsers.ParseNetshNetworksOutput(sample);
        DiscoveredHotspotNetwork net = Assert.Single(nets);
        Assert.Equal("802.11ax", net.RadioType);
        Assert.Equal(36, net.Channel);
        Assert.Equal("5 GHz", net.Band);
        Assert.True(net.LinkScore >= 80);
    }

    [Fact]
    public async Task DirectBridgeService_AutoDownshiftsHostTo24GhzAfter4DegradedIdleSamplesOnly()
    {
        var fake = new FakeBandHotspotService
        {
            TelemetryToReturn = new HotspotActiveLinkTelemetry(
                "GLIDE-BR1-7K3M-HOST", "5 GHz", 36, "802.11ax", 18, -91, 24, 18)
        };
        bool isBusy = true;

        using var service = new DesktopDirectBridgeService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>(),
            probeTimeout: TimeSpan.FromMilliseconds(30),
            hostWatchInterval: TimeSpan.FromMinutes(1),
            isTransferBusy: () => isBusy);

        await service.StartHostingBridgeAsync("HOST-PC", HotspotBandPreference.SmartAuto5GhzPriority);
        Assert.Equal(HotspotBandPreference.SmartAuto5GhzPriority, fake.StartedPreferences[0]);

        // While transfer is busy, even 4+ degraded samples must NOT trigger a downshift.
        await service.ProbeBridgedPeersAsync();
        await service.ProbeBridgedPeersAsync();
        await service.ProbeBridgedPeersAsync();
        await service.ProbeBridgedPeersAsync();
        Assert.Single(fake.StartedPreferences);
        Assert.False(service.Snapshot.AutoDownshiftedTo24Ghz);

        // Once idle, the degraded window triggers a single one-shot downshift to 2.4 GHz Long-Range.
        isBusy = false;
        await service.ProbeBridgedPeersAsync();
        Assert.Equal(2, fake.StartedPreferences.Count);
        Assert.Equal(HotspotBandPreference.TwoPointFourGhzLongRange, fake.StartedPreferences[1]);
        Assert.True(service.Snapshot.AutoDownshiftedTo24Ghz);

        // Further degraded samples must not loop/re-host due to one-shot latch.
        await service.ProbeBridgedPeersAsync();
        await service.ProbeBridgedPeersAsync();
        Assert.Equal(2, fake.StartedPreferences.Count);
    }

    [Fact]
    public void BandScorer_UnmeasuredHostedSoftApTelemetry_StaysHighPerformanceWithoutFallback()
    {
        var unmeasuredSoftAp = new HotspotActiveLinkTelemetry(
            Ssid: "GLIDE-BR1-7K3M-HOST",
            Band: "5 GHz",
            Channel: 0,
            RadioType: "802.11ax",
            SignalPercent: 0,
            RssiDbm: 0,
            RxRateMbps: 0,
            TxRateMbps: 0);

        Assert.False(HotspotBandScorer.HasMeasuredSignal(unmeasuredSoftAp));

        HotspotBandScoreResult score = HotspotBandScorer.EvaluateActiveLink(unmeasuredSoftAp);
        Assert.False(score.RecommendLongRange24GhzFallback);
        Assert.True(score.Score >= 75, $"Expected unmeasured 5 GHz SoftAP score >= 75, got {score.Score}");
        Assert.Equal(HotspotTransportTier.UltraMultiGigOr5Ghz, score.Tier);
    }

    [Fact]
    public async Task DirectBridgeService_HostedSoftApWithoutMeasuredRssi_NeverAutoDownshifts()
    {
        var fake = new FakeBandHotspotService
        {
            TelemetryToReturn = new HotspotActiveLinkTelemetry(
                "GLIDE-BR1-7K3M-HOST", "5 GHz", 0, "802.11ax", 0, 0, 0, 0)
        };

        using var service = new DesktopDirectBridgeService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>(),
            probeTimeout: TimeSpan.FromMilliseconds(30),
            hostWatchInterval: TimeSpan.FromMinutes(1),
            isTransferBusy: () => false);

        await service.StartHostingBridgeAsync("HOST-PC", HotspotBandPreference.SmartAuto5GhzPriority);
        Assert.Single(fake.StartedPreferences);

        for (int i = 0; i < 6; i++)
        {
            await service.ProbeBridgedPeersAsync();
        }

        Assert.Single(fake.StartedPreferences);
        Assert.False(service.Snapshot.AutoDownshiftedTo24Ghz);
    }

    private sealed class FakeBandHotspotService : IDesktopHotspotService, IDesktopHotspotScanner
    {
        public bool IsHosting { get; private set; }
        public DesktopHotspotHostInfo? ActiveHost { get; private set; }
        public List<HotspotBandPreference> StartedPreferences { get; } = [];
        public HotspotActiveLinkTelemetry? TelemetryToReturn { get; set; }

        public Task<DesktopHotspotHostInfo> StartHostAsync(CancellationToken cancellationToken = default) =>
            StartBridgeHostAsync("GLIDE-BR1-7K3M-HOST", "Passphrase123456", HotspotBandPreference.SmartAuto5GhzPriority, cancellationToken);

        public Task<DesktopHotspotHostInfo> StartBridgeHostAsync(
            string preferredSsid,
            string preferredPassphrase,
            HotspotBandPreference bandPreference,
            CancellationToken cancellationToken = default)
        {
            StartedPreferences.Add(bandPreference);
            IsHosting = true;
            string activeBand = bandPreference == HotspotBandPreference.TwoPointFourGhzLongRange ? "2.4 GHz" : "5 GHz";
            ActiveHost = new DesktopHotspotHostInfo(
                preferredSsid,
                preferredPassphrase,
                HotspotInvitationCodec.SecurityWpa2,
                IsExternalSystemHotspot: false,
                LocalIpAddress: "192.168.137.1",
                ActiveBand: activeBand);
            return Task.FromResult(ActiveHost);
        }

        public Task<HotspotActiveLinkTelemetry?> GetActiveLinkTelemetryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(TelemetryToReturn);

        public Task StopHostAsync()
        {
            IsHosting = false;
            ActiveHost = null;
            return Task.CompletedTask;
        }

        public Task<DesktopHotspotJoinResult> JoinHotspotAsync(string ssid, string passphrase, string security, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DesktopHotspotJoinResult(true, "Connected", "192.168.137.10"));

        public Task<IReadOnlyList<DiscoveredHotspotNetwork>> ScanNetworksAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DiscoveredHotspotNetwork>>(Array.Empty<DiscoveredHotspotNetwork>());

        public Task<string?> GetConnectedSsidAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public void Dispose() { }
    }
}
