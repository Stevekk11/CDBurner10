using System.Collections.Concurrent;
using System.Net;
using CDBurner10.Core.Lan;
using CDBurner10.Core.Settings;

namespace CDBurner10.Tests;

public sealed class LanFeatureTests
{
    [Fact]
    public void LanDriveSummaryPropertiesCanBeUpdatedAfterCreation()
    {
        var drive = new LanDriveSummary(
            0,
            "D:",
            "Drive D",
            IsWriter: true,
            HasDisc: true,
            DiscTypeDescription: "DVD+R",
            DiscLabel: "Old Label",
            IsBlank: false,
            IsErasable: false,
            FreeSizeBytes: 0,
            TotalSizeBytes: 4_700_000_000);

        drive.DiscLabel = "New Label";

        Assert.Equal("DVD+R • New Label", drive.StatusSummary);
    }

    #region Security Unit Tests

    [Fact]
    public void PairingCode_HasHighEntropyAndReadableFormat()
    {
        string code1 = LanSecurity.GeneratePairingCode();
        string code2 = LanSecurity.GeneratePairingCode();

        Assert.NotEqual(code1, code2);
        Assert.Equal(29, code1.Length); // 6 groups of 4 chars + 5 dashes
        Assert.Equal(6, code1.Split('-').Length);
        Assert.DoesNotContain('0', code1);
        Assert.DoesNotContain('O', code1);
        Assert.DoesNotContain('1', code1);
        Assert.DoesNotContain('I', code1);
    }

    [Fact]
    public void DeriveClusterKey_EnforcesMinimumLengthAndIsDeterministic()
    {
        Assert.Throws<ArgumentException>(() => LanSecurity.DeriveClusterKey("short"));
        Assert.Throws<ArgumentException>(() => LanSecurity.DeriveClusterKey("   "));

        byte[] k1 = LanSecurity.DeriveClusterKey("MyStrongLanSecret#2026");
        byte[] k2 = LanSecurity.DeriveClusterKey("  MyStrongLanSecret#2026  ");
        byte[] k3 = LanSecurity.DeriveClusterKey("DifferentLanSecret#2026");

        Assert.Equal(32, k1.Length);
        Assert.Equal(k1, k2);
        Assert.NotEqual(k1, k3);
    }

    [Fact]
    public void AuthProof_BindsCertFingerprintsAndRejectsMitmTampering()
    {
        byte[] key = LanSecurity.DeriveClusterKey("ClusterSecretPassphrase123");
        byte[] sNonce = new byte[32];
        byte[] cNonce = new byte[32];
        Random.Shared.NextBytes(sNonce);
        Random.Shared.NextBytes(cNonce);

        string clientFp = new string('A', 64);
        string serverFp = new string('B', 64);
        string mitmFp = new string('C', 64);

        byte[] proof = LanSecurity.ComputeAuthProof(key, "CLIENT", sNonce, cNonce, "peer-c", "peer-s", clientFp, serverFp);

        Assert.True(LanSecurity.VerifyAuthProof(key, "CLIENT", sNonce, cNonce, "peer-c", "peer-s", clientFp, serverFp, proof));
        // Wrong role
        Assert.False(LanSecurity.VerifyAuthProof(key, "SERVER", sNonce, cNonce, "peer-c", "peer-s", clientFp, serverFp, proof));
        // MITM substituted server TLS certificate fingerprint
        Assert.False(LanSecurity.VerifyAuthProof(key, "CLIENT", sNonce, cNonce, "peer-c", "peer-s", clientFp, mitmFp, proof));
        // Wrong key
        byte[] wrongKey = LanSecurity.DeriveClusterKey("WrongClusterPassphrase123");
        Assert.False(LanSecurity.VerifyAuthProof(wrongKey, "CLIENT", sNonce, cNonce, "peer-c", "peer-s", clientFp, serverFp, proof));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.42", true)]
    [InlineData("172.16.5.10", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("192.168.1.100", true)]
    [InlineData("169.254.12.34", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd12:3456:789a::1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("1.1.1.1", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("203.0.113.5", false)]
    public void IsPrivateOrLoopbackAddress_RejectsPublicWanIps(string ipText, bool expectedPrivate)
    {
        var ip = IPAddress.Parse(ipText);
        Assert.Equal(expectedPrivate, LanSecurity.IsPrivateOrLoopbackAddress(ip));
    }

    [Fact]
    public void SafeStagingAndCopyOutputPaths_PreventPathTraversal()
    {
        using var tmp = new TempDirectory();
        string validOpId = Guid.NewGuid().ToString("N");

        string stagingPath = LanSecurity.CreateSafeStagingFilePath(tmp.Path, validOpId, ".iso");
        Assert.StartsWith(Path.GetFullPath(tmp.Path), stagingPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".iso", stagingPath, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<LanSecurityException>(() => LanSecurity.CreateSafeStagingFilePath(tmp.Path, "../../evil", ".iso"));
        Assert.Throws<LanSecurityException>(() => LanSecurity.CreateSafeStagingFilePath(tmp.Path, validOpId, ".iso/../../pwn"));

        string copyPath = LanSecurity.CreateSafeCopyOutputPath(tmp.Path, validOpId, "../../Windows/System32/evil", "Label");
        Assert.Equal(Path.GetFullPath(tmp.Path), Path.GetDirectoryName(copyPath));
        Assert.DoesNotContain("..", Path.GetFileName(copyPath));
        Assert.EndsWith(".iso", copyPath, StringComparison.OrdinalIgnoreCase);

        string mp4Path = LanSecurity.CreateSafeCopyOutputPath(tmp.Path, validOpId, "../movie/../../pwn", "DVD_MOVIE", ".mp4");
        Assert.Equal(Path.GetFullPath(tmp.Path), Path.GetDirectoryName(mp4Path));
        Assert.DoesNotContain("..", Path.GetFileName(mp4Path));
        Assert.EndsWith(".mp4", mp4Path, StringComparison.OrdinalIgnoreCase);

        Assert.Equal("fast", LanSecurity.SanitizeFfmpegPreset("FAST"));
        Assert.Equal("medium", LanSecurity.SanitizeFfmpegPreset("medium; rm -rf /"));
        Assert.Equal("medium", LanSecurity.SanitizeFfmpegPreset("-vf evil"));
    }

    [Fact]
    public void AuthRateLimiter_BlocksAfterThresholdAndClearsOnSuccess()
    {
        var limiter = new LanAuthRateLimiter(maxFailures: 3, window: TimeSpan.FromMinutes(1), baseLockout: TimeSpan.FromMinutes(1));
        var ip = IPAddress.Parse("192.168.1.77");

        Assert.False(limiter.IsBlocked(ip, out _));
        limiter.RecordFailure(ip);
        limiter.RecordFailure(ip);
        Assert.False(limiter.IsBlocked(ip, out _));

        limiter.RecordFailure(ip);
        Assert.True(limiter.IsBlocked(ip, out var retryAfter));
        Assert.True(retryAfter > TimeSpan.Zero);

        limiter.RecordSuccess(ip);
        Assert.False(limiter.IsBlocked(ip, out _));
    }

    [Fact]
    public void IdentityManager_PersistsPeerIdAndCertificateAcrossReloads()
    {
        using var tmp = new TempDirectory();
        string peerId1;
        string fp1;
        using (var id1 = new LanIdentityManager(tmp.Path))
        {
            peerId1 = id1.PeerId;
            fp1 = id1.CertFingerprint;
            Assert.NotEmpty(peerId1);
            Assert.Equal(64, fp1.Length);
            Assert.True(id1.Certificate.HasPrivateKey);
        }

        using var id2 = new LanIdentityManager(tmp.Path);
        Assert.Equal(peerId1, id2.PeerId);
        Assert.Equal(fp1, id2.CertFingerprint);
    }

    #endregion

    #region End-to-End TLS, Discovery, Parallel Burn & Copy Integration Tests

    [Fact]
    public async Task EndToEnd_TlsMutualAuth_QueryStatus_AndRejectWrongPassphrase()
    {
        using var dirServer = new TempDirectory();
        using var dirClient = new TempDirectory();

        var serverSettings = CreateLanSettings(dirServer.Path, "Station-A", "SharedSecret#2026", allowRemote: true);
        var clientSettings = CreateLanSettings(dirClient.Path, "Controller", "SharedSecret#2026", allowRemote: false);

        var serverExec = new FakeLanExecutor("Station-A", "E");
        using var serverCoord = new LanCoordinatorService(serverSettings, serverExec);
        using var clientCoord = new LanCoordinatorService(clientSettings, new FakeLanExecutor("Controller", "D"));

        serverSettings.Current.LanTcpPort = 0; // Ephemeral free port
        serverCoord.ApplySettingsAndRestart();
        Assert.True(serverCoord.IsServerRunning);
        int port = serverCoord.ListeningPort;
        Assert.True(port > 0);

        var peer = clientCoord.AddManualPeer("127.0.0.1", port, "Station-A");
        var queried = await clientCoord.QueryPeerStatusAsync(peer);

        Assert.Equal(serverCoord.LocalPeerId, queried.PeerId);
        Assert.Equal("Station-A", queried.DisplayName);
        Assert.Equal(LanPeerTrustState.Trusted, queried.TrustState);
        Assert.Single(queried.Drives!);
        Assert.Equal("E", queried.Drives![0].Letter);

        // Now connect with a WRONG passphrase -> must be rejected with LanSecurityException
        using var dirBad = new TempDirectory();
        var badSettings = CreateLanSettings(dirBad.Path, "Attacker", "WrongPassphrase#9999", allowRemote: false);
        using var badCoord = new LanCoordinatorService(badSettings, new FakeLanExecutor("Attacker", "F"));
        var badPeer = badCoord.AddManualPeer("127.0.0.1", port, "Target");

        await Assert.ThrowsAsync<LanSecurityException>(() => badCoord.QueryPeerStatusAsync(badPeer));
    }

    [Fact]
    public async Task EndToEnd_CertificatePinning_DetectsKeyChangeAsMismatch()
    {
        using var dirServer = new TempDirectory();
        using var dirClient = new TempDirectory();

        var serverSettings = CreateLanSettings(dirServer.Path, "PinServer", "PinSecret#2026", allowRemote: true);
        var clientSettings = CreateLanSettings(dirClient.Path, "PinClient", "PinSecret#2026", allowRemote: false);
        serverSettings.Current.LanTcpPort = 0;

        using var clientCoord = new LanCoordinatorService(clientSettings, new FakeLanExecutor("PinClient", "D"));

        int port;
        string originalPeerId;
        using (var server1 = new LanCoordinatorService(serverSettings, new FakeLanExecutor("PinServer", "E")))
        {
            server1.ApplySettingsAndRestart();
            port = server1.ListeningPort;
            originalPeerId = server1.LocalPeerId;

            var peer = clientCoord.AddManualPeer("127.0.0.1", port, "PinServer");
            var queried = await clientCoord.QueryPeerStatusAsync(peer);
            Assert.Equal(LanPeerTrustState.Trusted, queried.TrustState);
        }

        // Simulate a rogue/MITM server reusing the same PeerId directory but with a newly forged certificate
        // Create a fresh server with a different cert, and manually pin the old fingerprint under its PeerId on client
        using var dirRogue = new TempDirectory();
        var rogueSettings = CreateLanSettings(dirRogue.Path, "RogueServer", "PinSecret#2026", allowRemote: true);
        rogueSettings.Current.LanTcpPort = 0;
        using var rogueServer = new LanCoordinatorService(rogueSettings, new FakeLanExecutor("RogueServer", "E"));
        rogueServer.ApplySettingsAndRestart();

        // Pin a DIFFERENT fingerprint for rogueServer.LocalPeerId on the client
        clientSettings.Current.LanTrustedPeers.Add(new LanTrustedPeerRecord(
            rogueServer.LocalPeerId, "RogueServer", new string('0', 64), DateTime.UtcNow));

        var roguePeer = clientCoord.AddManualPeer("127.0.0.1", rogueServer.ListeningPort, "RogueServer");
        await Assert.ThrowsAsync<LanCertificateMismatchException>(() => clientCoord.QueryPeerStatusAsync(roguePeer));
    }

    [Fact]
    public async Task EndToEnd_ParallelBurnIso_AcrossMultipleLanPeersWithSha256Verification()
    {
        using var dirCtrl = new TempDirectory();
        using var dirW1 = new TempDirectory();
        using var dirW2 = new TempDirectory();
        using var isoDir = new TempDirectory();

        // Create a 1.2 MB test ISO payload
        string isoPath = Path.Combine(isoDir.Path, "test_image.iso");
        byte[] isoBytes = new byte[1_200_000];
        Random.Shared.NextBytes(isoBytes);
        await File.WriteAllBytesAsync(isoPath, isoBytes);
        string expectedSha = await LanSecurity.ComputeFileSha256HexAsync(isoPath);

        var ctrlSettings = CreateLanSettings(dirCtrl.Path, "Controller", "BurnCluster#2026", allowRemote: false);
        var w1Settings = CreateLanSettings(dirW1.Path, "Worker-1", "BurnCluster#2026", allowRemote: true);
        var w2Settings = CreateLanSettings(dirW2.Path, "Worker-2", "BurnCluster#2026", allowRemote: true);
        w1Settings.Current.LanTcpPort = 0;
        w2Settings.Current.LanTcpPort = 0;

        var exec1 = new FakeLanExecutor("Worker-1", "E");
        var exec2 = new FakeLanExecutor("Worker-2", "F");
        using var w1 = new LanCoordinatorService(w1Settings, exec1);
        using var w2 = new LanCoordinatorService(w2Settings, exec2);
        using var ctrl = new LanCoordinatorService(ctrlSettings, new FakeLanExecutor("Controller", "D"));

        w1.ApplySettingsAndRestart();
        w2.ApplySettingsAndRestart();

        var p1 = await ctrl.QueryPeerStatusAsync(ctrl.AddManualPeer("127.0.0.1", w1.ListeningPort, "Worker-1"));
        var p2 = await ctrl.QueryPeerStatusAsync(ctrl.AddManualPeer("127.0.0.1", w2.ListeningPort, "Worker-2"));

        var progressEvents = new ConcurrentBag<LanOperationProgressEvent>();
        var batch = ctrl.StartBatchOperation(new LanBatchOperationSpec
        {
            OperationType = LanOperationType.BurnIso,
            Title = "Burn test_image.iso",
            LocalIsoFilePath = isoPath,
            Targets =
            [
                new LanTargetPeerSpec(p1, "E"),
                new LanTargetPeerSpec(p2, "F")
            ]
        });

        batch.PeerProgressChanged += (_, ev) => progressEvents.Add(ev);
        await batch.CompletionTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(batch.IsCompleted);
        Assert.Equal(2, batch.CompletedCount);
        Assert.Equal(0, batch.FailedCount);
        Assert.Equal(100, batch.OverallPercent);

        // Both workers must have received exact byte-for-byte SHA-256 verified payloads
        Assert.Equal(expectedSha, exec1.LastReceivedIsoSha256);
        Assert.Equal(expectedSha, exec2.LastReceivedIsoSha256);
        Assert.Equal(isoBytes.Length, exec1.LastReceivedIsoSize);
        Assert.Equal(isoBytes.Length, exec2.LastReceivedIsoSize);

        // Progress stream included Transferring, Burning, and Completed for both peers
        Assert.Contains(progressEvents, e => e.PeerId == p1.PeerId && e.State == LanPeerOpState.Transferring);
        Assert.Contains(progressEvents, e => e.PeerId == p2.PeerId && e.State == LanPeerOpState.Burning);
        Assert.Contains(progressEvents, e => e.PeerId == p1.PeerId && e.State == LanPeerOpState.Completed);
        Assert.Contains(progressEvents, e => e.PeerId == p2.PeerId && e.State == LanPeerOpState.Completed);
    }

    [Fact]
    public async Task EndToEnd_CopyOperations_MasterDuplicationAndPeerCopyToIso_WorkAcrossAllPeers()
    {
        using var dirCtrl = new TempDirectory();
        using var dirW1 = new TempDirectory();
        using var dirW2 = new TempDirectory();

        var ctrlSettings = CreateLanSettings(dirCtrl.Path, "Controller", "CopyCluster#2026", allowRemote: false);
        var w1Settings = CreateLanSettings(dirW1.Path, "CopyNode-1", "CopyCluster#2026", allowRemote: true);
        var w2Settings = CreateLanSettings(dirW2.Path, "CopyNode-2", "CopyCluster#2026", allowRemote: true);
        w1Settings.Current.LanTcpPort = 0;
        w2Settings.Current.LanTcpPort = 0;

        var ctrlExec = new FakeLanExecutor("Controller", "D");
        var exec1 = new FakeLanExecutor("CopyNode-1", "E");
        var exec2 = new FakeLanExecutor("CopyNode-2", "F");

        using var w1 = new LanCoordinatorService(w1Settings, exec1);
        using var w2 = new LanCoordinatorService(w2Settings, exec2);
        using var ctrl = new LanCoordinatorService(ctrlSettings, ctrlExec);

        w1.ApplySettingsAndRestart();
        w2.ApplySettingsAndRestart();

        var p1 = await ctrl.QueryPeerStatusAsync(ctrl.AddManualPeer("127.0.0.1", w1.ListeningPort, "CopyNode-1"));
        var p2 = await ctrl.QueryPeerStatusAsync(ctrl.AddManualPeer("127.0.0.1", w2.ListeningPort, "CopyNode-2"));

        // 1. Test 1-to-Many Master Disc Duplication (grab once on controller, distribute & burn to all peers)
        var dupBatch = ctrl.StartBatchOperation(new LanBatchOperationSpec
        {
            OperationType = LanOperationType.BurnIso,
            Title = "Copy Master Disc (D:) to 2 Peers",
            LocalMasterSourceDriveLetter = "D",
            Targets =
            [
                new LanTargetPeerSpec(p1, "E"),
                new LanTargetPeerSpec(p2, "F")
            ]
        });

        await dupBatch.CompletionTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, dupBatch.CompletedCount);
        Assert.Equal(0, dupBatch.FailedCount);
        Assert.Equal(1, ctrlExec.MasterGrabCount);
        Assert.Equal(exec1.LastReceivedIsoSha256, exec2.LastReceivedIsoSha256);
        Assert.NotEmpty(exec1.LastReceivedIsoSha256);

        // 2. Test Peer-Local Copy Disc to ISO across all peers simultaneously
        var grabBatch = ctrl.StartBatchOperation(new LanBatchOperationSpec
        {
            OperationType = LanOperationType.CopyDiscToImage,
            Title = "Copy Disc to ISO (2 Peers)",
            CopyOutputNamePrefix = "Backup2026",
            Targets =
            [
                new LanTargetPeerSpec(p1, "E"),
                new LanTargetPeerSpec(p2, "F")
            ]
        });

        await grabBatch.CompletionTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, grabBatch.CompletedCount);
        Assert.Equal(LanOperationType.CopyDiscToImage, exec1.LastExecutedOpType);
        Assert.Equal(LanOperationType.CopyDiscToImage, exec2.LastExecutedOpType);

        // 3. Test Peer-Local Copy Disc-to-Disc across all peers simultaneously
        var d2dBatch = ctrl.StartBatchOperation(new LanBatchOperationSpec
        {
            OperationType = LanOperationType.CopyDiscToDisc,
            Title = "Copy Disc-to-Disc (2 Peers)",
            Targets =
            [
                new LanTargetPeerSpec(p1, "E", "G"),
                new LanTargetPeerSpec(p2, "F", "H")
            ]
        });

        await d2dBatch.CompletionTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, d2dBatch.CompletedCount);
        Assert.Equal(LanOperationType.CopyDiscToDisc, exec1.LastExecutedOpType);
        Assert.Equal("G", exec1.LastCopyDestinationDrive);
        Assert.Equal("H", exec2.LastCopyDestinationDrive);
    }

    [Fact]
    public async Task EndToEnd_RemoteCancelPropagatesImmediatelyToWorker()
    {
        using var dirCtrl = new TempDirectory();
        using var dirWorker = new TempDirectory();

        var ctrlSettings = CreateLanSettings(dirCtrl.Path, "Controller", "CancelSecret#2026", allowRemote: false);
        var workerSettings = CreateLanSettings(dirWorker.Path, "SlowWorker", "CancelSecret#2026", allowRemote: true);
        workerSettings.Current.LanTcpPort = 0;

        var slowExec = new FakeLanExecutor("SlowWorker", "E", stepDelayMs: 150);
        using var worker = new LanCoordinatorService(workerSettings, slowExec);
        using var ctrl = new LanCoordinatorService(ctrlSettings, new FakeLanExecutor("Controller", "D"));

        worker.ApplySettingsAndRestart();
        var peer = await ctrl.QueryPeerStatusAsync(ctrl.AddManualPeer("127.0.0.1", worker.ListeningPort, "SlowWorker"));

        var batch = ctrl.StartBatchOperation(new LanBatchOperationSpec
        {
            OperationType = LanOperationType.EraseDisc,
            Title = "Erase Slow Disc",
            FullErase = true,
            Targets = [new LanTargetPeerSpec(peer, "E")]
        });

        // Wait until worker starts erasing, then cancel
        await slowExec.StartedSignal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        batch.CancelAll();

        await batch.CompletionTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, batch.CancelledCount);
        Assert.Equal(0, batch.CompletedCount);
    }

    [Fact]
    public async Task EndToEnd_RemoteOperationsDisabled_RejectsExecutionButAllowsStatusQuery()
    {
        using var dirCtrl = new TempDirectory();
        using var dirWorker = new TempDirectory();

        var ctrlSettings = CreateLanSettings(dirCtrl.Path, "Controller", "ReadOnlySecret#2026", allowRemote: false);
        var workerSettings = CreateLanSettings(dirWorker.Path, "ReadOnlyNode", "ReadOnlySecret#2026", allowRemote: false);
        workerSettings.Current.LanTcpPort = 0;

        using var worker = new LanCoordinatorService(workerSettings, new FakeLanExecutor("ReadOnlyNode", "E"));
        using var ctrl = new LanCoordinatorService(ctrlSettings, new FakeLanExecutor("Controller", "D"));

        worker.ApplySettingsAndRestart();
        var peer = await ctrl.QueryPeerStatusAsync(ctrl.AddManualPeer("127.0.0.1", worker.ListeningPort, "ReadOnlyNode"));
        Assert.Equal(LanPeerTrustState.Trusted, peer.TrustState);

        var batch = ctrl.StartBatchOperation(new LanBatchOperationSpec
        {
            OperationType = LanOperationType.EjectTray,
            Title = "Eject Tray",
            Targets = [new LanTargetPeerSpec(peer, "E")]
        });

        await batch.CompletionTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, batch.FailedCount);
        Assert.Contains("disabled", batch.PeerHandles[0].Latest.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EndToEnd_UdpLanDiscovery_DiscoversPeerOnLocalNetwork()
    {
        using var dirA = new TempDirectory();
        using var dirB = new TempDirectory();

        int discoveryPort = 49250 + Random.Shared.Next(0, 500);

        var settingsA = CreateLanSettings(dirA.Path, "Discovery-A", "DiscSecret#2026", allowRemote: true);
        var settingsB = CreateLanSettings(dirB.Path, "Discovery-B", "DiscSecret#2026", allowRemote: true);
        settingsA.Current.LanDiscoveryPort = discoveryPort;
        settingsB.Current.LanDiscoveryPort = discoveryPort;
        settingsA.Current.LanTcpPort = 0;
        settingsB.Current.LanTcpPort = 0;

        using var nodeA = new LanCoordinatorService(settingsA, new FakeLanExecutor("Discovery-A", "D"), enableLoopbackDiscovery: true);
        using var nodeB = new LanCoordinatorService(settingsB, new FakeLanExecutor("Discovery-B", "E"), enableLoopbackDiscovery: true);

        var discoveredTcs = new TaskCompletionSource<LanPeerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        nodeA.PeersChanged += (_, _) =>
        {
            var found = nodeA.Peers.FirstOrDefault(p => p.PeerId == nodeB.LocalPeerId);
            if (found is not null) discoveredTcs.TrySetResult(found);
        };

        nodeA.ApplySettingsAndRestart();
        nodeB.ApplySettingsAndRestart();
        await nodeA.ScanLanAsync();

        var peerB = await discoveredTcs.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal("Discovery-B", peerB.DisplayName);
        Assert.Equal(nodeB.ListeningPort, peerB.TcpPort);
        Assert.Equal(nodeB.LocalCertFingerprint, peerB.CertFingerprint);
    }

    [Fact]
    public async Task EndToEnd_DvdToMp4_RunsInParallelAcrossAllSelectedPeers()
    {
        using var dirCtrl = new TempDirectory();
        using var dirW1 = new TempDirectory();
        using var dirW2 = new TempDirectory();

        var ctrlSettings = CreateLanSettings(dirCtrl.Path, "Controller", "DvdMp4Secret#2026", allowRemote: false);
        var w1Settings = CreateLanSettings(dirW1.Path, "Ripper-1", "DvdMp4Secret#2026", allowRemote: true);
        var w2Settings = CreateLanSettings(dirW2.Path, "Ripper-2", "DvdMp4Secret#2026", allowRemote: true);
        w1Settings.Current.LanTcpPort = 0;
        w2Settings.Current.LanTcpPort = 0;

        var exec1 = new FakeLanExecutor("Ripper-1", "E");
        var exec2 = new FakeLanExecutor("Ripper-2", "F");
        using var w1 = new LanCoordinatorService(w1Settings, exec1);
        using var w2 = new LanCoordinatorService(w2Settings, exec2);
        using var ctrl = new LanCoordinatorService(ctrlSettings, new FakeLanExecutor("Controller", "D"));

        w1.ApplySettingsAndRestart();
        w2.ApplySettingsAndRestart();

        var p1 = await ctrl.QueryPeerStatusAsync(ctrl.AddManualPeer("127.0.0.1", w1.ListeningPort, "Ripper-1"));
        var p2 = await ctrl.QueryPeerStatusAsync(ctrl.AddManualPeer("127.0.0.1", w2.ListeningPort, "Ripper-2"));

        var events = new ConcurrentBag<LanOperationProgressEvent>();
        var batch = ctrl.StartBatchOperation(new LanBatchOperationSpec
        {
            OperationType = LanOperationType.DvdToMp4,
            Title = "DVD to MP4 (2 Peers)",
            CopyOutputNamePrefix = "Season1",
            DvdCrf = 19,
            DvdPreset = "fast",
            DvdDeinterlace = true,
            DvdStereoDownmix = true,
            EjectAfterCopy = true,
            Targets =
            [
                new LanTargetPeerSpec(p1, "E"),
                new LanTargetPeerSpec(p2, "F")
            ]
        });

        batch.PeerProgressChanged += (_, ev) => events.Add(ev);
        await batch.CompletionTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(2, batch.CompletedCount);
        Assert.Equal(0, batch.FailedCount);
        Assert.Equal(LanOperationType.DvdToMp4, exec1.LastExecutedOpType);
        Assert.Equal(LanOperationType.DvdToMp4, exec2.LastExecutedOpType);
        Assert.Equal(19, exec1.LastRequest?.DvdCrf);
        Assert.Equal("fast", exec2.LastRequest?.DvdPreset);
        Assert.Contains(events, e => e.PeerId == p1.PeerId && e.State == LanPeerOpState.Converting);
        Assert.Contains(events, e => e.PeerId == p2.PeerId && e.State == LanPeerOpState.Converting);
    }

    #endregion

    private static SettingsService CreateLanSettings(string dir, string name, string passphrase, bool allowRemote)
    {
        var svc = new SettingsService(dir);
        svc.Current.LanEnabled = true;
        svc.Current.LanAllowRemoteOperations = allowRemote;
        svc.Current.LanDisplayName = name;
        svc.Current.LanRestrictToPrivateSubnets = true;
        svc.Current.LanClusterPassphraseProtected = LanSecurity.ProtectString(passphrase);
        svc.Save();
        return svc;
    }

    private sealed class FakeLanExecutor(string machineName, string driveLetter, int stepDelayMs = 15) : ILanOperationExecutor
    {
        public string LastReceivedIsoSha256 { get; private set; } = string.Empty;
        public long LastReceivedIsoSize { get; private set; }
        public LanOperationType? LastExecutedOpType { get; private set; }
        public LanOperationRequest? LastRequest { get; private set; }
        public string? LastCopyDestinationDrive { get; private set; }
        public int MasterGrabCount { get; private set; }
        public TaskCompletionSource StartedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<LanDriveSummary>> GetDrivesAsync(CancellationToken ct = default)
        {
            IReadOnlyList<LanDriveSummary> drives =
            [
                new LanDriveSummary(
                    0,
                    driveLetter,
                    $"{driveLetter}: {machineName} BD-RE Writer",
                    IsWriter: true,
                    HasDisc: true,
                    DiscTypeDescription: "DVD+R",
                    DiscLabel: "",
                    IsBlank: true,
                    IsErasable: true,
                    FreeSizeBytes: 4_700_000_000,
                    TotalSizeBytes: 4_700_000_000)
            ];
            return Task.FromResult(drives);
        }

        public Task<string> ResolveDriveDisplayNameAsync(string? targetDriveLetter, LanOperationType opType, CancellationToken ct = default)
        {
            string letter = string.IsNullOrWhiteSpace(targetDriveLetter) ? driveLetter : targetDriveLetter;
            return Task.FromResult($"{letter}: {machineName} BD-RE Writer");
        }

        public async Task GrabDiscToFileAsync(
            string? sourceDriveLetter,
            string outputIsoPath,
            int readSpeedKBps,
            bool ignoreBadBlocks,
            bool disableHardwareEc,
            int readRetries,
            bool decryptCss,
            IProgress<LanExecutionUpdate> progress,
            CancellationToken ct = default)
        {
            MasterGrabCount++;
            byte[] data = new byte[512 * 1024];
            new Random(42).NextBytes(data);

            for (int pct = 20; pct <= 100; pct += 20)
            {
                ct.ThrowIfCancellationRequested();
                progress.Report(new LanExecutionUpdate(LanPeerOpState.Grabbing, pct, Message: $"Reading master disc... {pct}%"));
                await Task.Delay(stepDelayMs, ct);
            }

            await File.WriteAllBytesAsync(outputIsoPath, data, ct);
        }

        public async Task ExecuteAsync(
            LanOperationRequest request,
            string? stagedIsoFilePath,
            IProgress<LanExecutionUpdate> progress,
            CancellationToken ct = default)
        {
            LastRequest = request;
            LastExecutedOpType = request.OperationType;
            LastCopyDestinationDrive = request.CopyDestinationDriveLetter;
            StartedSignal.TrySetResult();

            if (request.OperationType == LanOperationType.BurnIso)
            {
                Assert.NotNull(stagedIsoFilePath);
                Assert.True(File.Exists(stagedIsoFilePath));
                LastReceivedIsoSize = new FileInfo(stagedIsoFilePath!).Length;
                LastReceivedIsoSha256 = await LanSecurity.ComputeFileSha256HexAsync(stagedIsoFilePath!, ct);
            }

            LanPeerOpState activeState = request.OperationType switch
            {
                LanOperationType.EraseDisc => LanPeerOpState.Erasing,
                LanOperationType.CopyDiscToImage => LanPeerOpState.Grabbing,
                LanOperationType.CopyDiscToDisc => LanPeerOpState.Burning,
                LanOperationType.DvdToMp4 => LanPeerOpState.Converting,
                LanOperationType.BurnIso => LanPeerOpState.Burning,
                _ => LanPeerOpState.Preparing
            };

            for (int pct = 25; pct <= 100; pct += 25)
            {
                ct.ThrowIfCancellationRequested();
                progress.Report(new LanExecutionUpdate(
                    pct == 100 ? LanPeerOpState.Completed : activeState,
                    pct,
                    BufferPercent: activeState == LanPeerOpState.Burning ? 98 : 0,
                    TimeRemaining: TimeSpan.FromSeconds((100 - pct) / 10.0),
                    Message: $"{activeState}... {pct}%"));
                await Task.Delay(stepDelayMs, ct);
            }
        }
    }
}
