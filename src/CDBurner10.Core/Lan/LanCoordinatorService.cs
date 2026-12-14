using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Settings;
using CDBurner10.Core.Utilities;

namespace CDBurner10.Core.Lan;

public sealed class LanPeerOperationHandle
{
    private readonly CancellationTokenSource _cts;
    private readonly object _lock = new();
    private LanOperationProgressEvent _latest;

    public string OperationId { get; }
    public LanPeerInfo Peer { get; }
    public string? TargetDriveLetter { get; }
    public string? CopyDestinationDriveLetter { get; }

    public LanOperationProgressEvent Latest
    {
        get { lock (_lock) return _latest; }
    }

    internal CancellationToken Token => _cts.Token;

    public bool IsActive => !Latest.IsTerminal;

    internal LanPeerOperationHandle(
        string operationId,
        LanPeerInfo peer,
        string? targetDriveLetter,
        string? copyDestinationDriveLetter = null)
    {
        OperationId = operationId;
        Peer = peer;
        TargetDriveLetter = targetDriveLetter;
        CopyDestinationDriveLetter = copyDestinationDriveLetter;
        _cts = new CancellationTokenSource();
        _latest = new LanOperationProgressEvent(
            operationId,
            peer.PeerId,
            peer.DisplayName,
            peer.Endpoint,
            string.IsNullOrWhiteSpace(targetDriveLetter) ? "Default Drive" : $"{targetDriveLetter}:",
            LanPeerOpState.Pending,
            0,
            Message: "Queued...");
    }

    internal void Update(LanOperationProgressEvent ev)
    {
        lock (_lock)
        {
            _latest = ev;
        }
    }

    public void Cancel()
    {
        try { _cts.Cancel(); } catch { }
    }

    internal void DisposeCts()
    {
        try { _cts.Dispose(); } catch { }
    }
}

public sealed class LanBatchExecution
{
    private readonly List<LanPeerOperationHandle> _handles;
    private readonly TaskCompletionSource _completionTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string BatchId { get; } = Guid.NewGuid().ToString("N");
    public string Title { get; }
    public LanOperationType OperationType { get; }
    public DateTime StartedAtUtc { get; } = DateTime.UtcNow;
    public DateTime? FinishedAtUtc { get; private set; }
    public IReadOnlyList<LanPeerOperationHandle> PeerHandles => _handles;
    public Task CompletionTask => _completionTcs.Task;

    public event EventHandler<LanOperationProgressEvent>? PeerProgressChanged;
    public event EventHandler? BatchCompleted;

    public bool IsCompleted => FinishedAtUtc.HasValue;

    public int ActiveCount => _handles.Count(h => h.IsActive);
    public int CompletedCount => _handles.Count(h => h.Latest.State == LanPeerOpState.Completed);
    public int FailedCount => _handles.Count(h => h.Latest.State == LanPeerOpState.Failed);
    public int CancelledCount => _handles.Count(h => h.Latest.State == LanPeerOpState.Cancelled);

    public int OverallPercent
    {
        get
        {
            if (_handles.Count == 0) return 100;
            double sum = 0;
            foreach (var h in _handles)
            {
                var latest = h.Latest;
                sum += latest.State switch
                {
                    LanPeerOpState.Completed => 100,
                    LanPeerOpState.Failed or LanPeerOpState.Cancelled => 100,
                    _ => Math.Clamp(latest.Percent, 0, 100)
                };
            }
            return (int)Math.Clamp(Math.Round(sum / _handles.Count), 0, 100);
        }
    }

    internal LanBatchExecution(string title, LanOperationType operationType, List<LanPeerOperationHandle> handles)
    {
        Title = title;
        OperationType = operationType;
        _handles = handles;
    }

    public void CancelPeer(string peerId)
    {
        var handle = _handles.FirstOrDefault(h => h.Peer.PeerId.Equals(peerId, StringComparison.OrdinalIgnoreCase));
        handle?.Cancel();
    }

    public void CancelAll()
    {
        foreach (var h in _handles)
            h.Cancel();
    }

    internal void NotifyProgress(LanPeerOperationHandle handle, LanOperationProgressEvent ev)
    {
        handle.Update(ev);
        PeerProgressChanged?.Invoke(this, ev);
    }

    internal void MarkFinished()
    {
        FinishedAtUtc = DateTime.UtcNow;
        foreach (var h in _handles)
            h.DisposeCts();
        _completionTcs.TrySetResult();
        BatchCompleted?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// Central coordinator for LAN peer discovery, secure TLS server/client, peer trust pinning,
/// and concurrent multi-peer optical operations.
/// </summary>
public sealed class LanCoordinatorService : IDisposable
{
    private readonly SettingsService _settings;
    private readonly ILanOperationExecutor _executor;
    private readonly LanIdentityManager _identity;
    private readonly LanDiscoveryService _discovery;
    private readonly LanPeerServer _server;
    private readonly LanPeerClient _client = new();
    private readonly ConcurrentDictionary<string, LanPeerInfo> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<LanBatchExecution> _batches = [];
    private readonly object _stateLock = new();
    private readonly string _appVersion;
    private readonly bool _enableLoopbackDiscovery;

    private byte[]? _clusterKey;
    private bool _disposed;

    public string LocalPeerId => _identity.PeerId;
    public string LocalCertFingerprint => _identity.CertFingerprint;
    public string LocalDisplayName => ResolveDisplayName(_settings.Current.LanDisplayName);
    public bool IsDiscoveryRunning => _discovery.IsRunning;
    public bool IsServerRunning => _server.IsRunning;
    public int ListeningPort => _server.ListeningPort;
    public bool HasClusterPassphrase { get { lock (_stateLock) return _clusterKey is { Length: 32 }; } }
    public bool IsLocalServerBusy => _server.IsBusy;

    public IReadOnlyList<LanPeerInfo> Peers =>
        _peers.Values.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();

    public IReadOnlyList<LanBatchExecution> Batches
    {
        get { lock (_stateLock) return _batches.ToList(); }
    }

    public event EventHandler? PeersChanged;
    public event EventHandler<LanBatchExecution>? BatchStarted;
    public event EventHandler<LanIncomingOperationEvent>? IncomingOperationUpdated;
    public event EventHandler? ServiceStateChanged;

    public LanCoordinatorService(
        SettingsService settings,
        ILanOperationExecutor? executor = null,
        bool enableLoopbackDiscovery = false)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _executor = executor ?? new LocalOpticalOperationExecutor(_settings);
        _enableLoopbackDiscovery = enableLoopbackDiscovery;
        _appVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "10.8.1";

        _identity = new LanIdentityManager(_settings.SettingsDirectory);
        _discovery = new LanDiscoveryService();
        _server = new LanPeerServer(_identity, _executor);

        _discovery.PeerDiscoveredOrUpdated += OnDiscoveryPeerUpdated;
        _discovery.PeerExpired += OnDiscoveryPeerExpired;
        _server.IncomingOperationUpdated += (_, ev) => IncomingOperationUpdated?.Invoke(this, ev);

        LoadClusterKeyFromSettings();
        LoadManualPeersFromSettings();
    }

    public string GetSavedPassphrase() =>
        LanSecurity.UnprotectString(_settings.Current.LanClusterPassphraseProtected);

    public void SetClusterPassphrase(string passphrase, bool saveSettings = true)
    {
        byte[] derived = LanSecurity.DeriveClusterKey(passphrase);
        lock (_stateLock)
        {
            if (_clusterKey is not null)
                CryptographicOperations.ZeroMemory(_clusterKey);
            _clusterKey = derived;
        }

        _settings.Current.LanClusterPassphraseProtected = LanSecurity.ProtectString(passphrase.Trim());
        if (saveSettings)
            _settings.Save();

        if (IsDiscoveryRunning || IsServerRunning)
        {
            ApplySettingsAndRestart();
        }
        else
        {
            ServiceStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void ApplySettingsAndRestart()
    {
        var s = _settings.Current;
        if (!s.LanEnabled)
        {
            Stop();
            return;
        }

        LoadClusterKeyFromSettings();

        byte[]? keyCopy = GetClusterKeyCopy();
        int tcpPort = s.LanTcpPort == 0 ? 0 : ClampPort(s.LanTcpPort, LanConstants.DefaultTcpPort);
        int discPort = ClampPort(s.LanDiscoveryPort, LanConstants.DefaultDiscoveryPort);

        // Start TLS server if cluster passphrase is configured
        if (keyCopy is not null)
        {
            long maxUploadBytes = Math.Clamp(s.LanMaxUploadSizeGb, 1, 200) * 1024L * 1024L * 1024L;
            string stagingDir = Path.Combine(_settings.GetTempDirectory(), "LanStaging");

            _server.Start(new LanServerOptions(
                tcpPort,
                LocalDisplayName,
                _appVersion,
                keyCopy,
                s.LanAllowRemoteOperations,
                s.LanRestrictToPrivateSubnets,
                s.LanRequireTrustedPeer,
                maxUploadBytes,
                stagingDir,
                ValidateIncomingPeerTrust));
        }
        else
        {
            _server.Stop();
        }

        int advertisedPort = _server.IsRunning ? _server.ListeningPort : tcpPort;

        _discovery.Start(new LanDiscoveryOptions(
            _identity.PeerId,
            LocalDisplayName,
            _appVersion,
            discPort,
            advertisedPort,
            _identity.CertFingerprint,
            s.LanAllowRemoteOperations && keyCopy is not null,
            s.LanRestrictToPrivateSubnets,
            keyCopy,
            _enableLoopbackDiscovery));

        ServiceStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Stop()
    {
        _discovery.Stop();
        _server.Stop();
        ServiceStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task ScanLanAsync(CancellationToken ct = default)
    {
        if (!_discovery.IsRunning)
            return Task.CompletedTask;
        return _discovery.SendDiscoveryProbeAsync(ct);
    }

    public LanPeerInfo CreateLocalPeerInfo(IReadOnlyList<LanDriveSummary>? drives = null)
    {
        return new LanPeerInfo(
            _identity.PeerId,
            $"{LocalDisplayName} (This PC)",
            "127.0.0.1",
            ListeningPort > 0 ? ListeningPort : ClampPort(_settings.Current.LanTcpPort, LanConstants.DefaultTcpPort),
            _appVersion,
            _identity.CertFingerprint,
            DateTime.UtcNow,
            IsManual: false,
            IsLocal: true,
            TrustState: LanPeerTrustState.Trusted,
            Drives: drives ?? Array.Empty<LanDriveSummary>(),
            IsBusy: _server.IsBusy,
            ActiveOperationSummary: _server.ActiveOperationSummary);
    }

    public Task<IReadOnlyList<LanDriveSummary>> GetLocalDrivesAsync(CancellationToken ct = default) =>
        _executor.GetDrivesAsync(ct);

    public LanPeerInfo AddManualPeer(string address, int tcpPort, string? label = null)
    {
        if (string.IsNullOrWhiteSpace(address))
            throw new ArgumentException("Host or IP address is required.", nameof(address));
        if (tcpPort is < 1024 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(tcpPort), "Port must be between 1024 and 65535.");

        string trimmedAddr = address.Trim();
        string peerKey = $"manual:{trimmedAddr.ToLowerInvariant()}:{tcpPort}";
        string display = string.IsNullOrWhiteSpace(label) ? trimmedAddr : label.Trim();

        var peer = new LanPeerInfo(
            peerKey,
            display,
            trimmedAddr,
            tcpPort,
            "unknown",
            string.Empty,
            DateTime.UtcNow,
            IsManual: true,
            IsLocal: false,
            TrustState: LanPeerTrustState.Unknown);

        _peers[peerKey] = peer;

        var list = _settings.Current.LanManualPeers;
        if (!list.Any(m => m.Address.Equals(trimmedAddr, StringComparison.OrdinalIgnoreCase) && m.TcpPort == tcpPort))
        {
            list.Add(new LanManualPeerRecord(trimmedAddr, tcpPort, display));
            _settings.Save();
        }

        PeersChanged?.Invoke(this, EventArgs.Empty);
        return peer;
    }

    public void RemoveManualPeer(string peerId)
    {
        if (_peers.TryRemove(peerId, out var removed) && removed.IsManual)
        {
            _settings.Current.LanManualPeers.RemoveAll(m =>
                m.Address.Equals(removed.Address, StringComparison.OrdinalIgnoreCase) &&
                m.TcpPort == removed.TcpPort);
            _settings.Save();
            PeersChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void TrustPeer(LanPeerInfo peer)
    {
        if (peer is null || string.IsNullOrWhiteSpace(peer.PeerId) || string.IsNullOrWhiteSpace(peer.CertFingerprint))
            return;

        string normFp = LanSecurity.NormalizeFingerprint(peer.CertFingerprint);
        var trusted = _settings.Current.LanTrustedPeers;
        trusted.RemoveAll(t => t.PeerId.Equals(peer.PeerId, StringComparison.OrdinalIgnoreCase));
        trusted.Add(new LanTrustedPeerRecord(peer.PeerId, peer.DisplayName, normFp, DateTime.UtcNow));
        _settings.Save();

        if (_peers.TryGetValue(peer.PeerId, out var existing))
        {
            _peers[peer.PeerId] = existing with { TrustState = LanPeerTrustState.Trusted, LastError = null };
            PeersChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void RevokePeerTrust(string peerId)
    {
        if (string.IsNullOrWhiteSpace(peerId)) return;
        _settings.Current.LanTrustedPeers.RemoveAll(t => t.PeerId.Equals(peerId, StringComparison.OrdinalIgnoreCase));
        _settings.Save();

        if (_peers.TryGetValue(peerId, out var existing))
        {
            _peers[peerId] = existing with { TrustState = LanPeerTrustState.Unknown };
            PeersChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task<LanPeerInfo> QueryPeerStatusAsync(LanPeerInfo peer, CancellationToken ct = default)
    {
        if (peer.IsLocal)
        {
            var localDrives = await _executor.GetDrivesAsync(ct).ConfigureAwait(false);
            return CreateLocalPeerInfo(localDrives);
        }

        var authCtx = CreateClientAuthContext();
        try
        {
            var (snapshot, auth) = await _client.QueryStatusAsync(peer, authCtx, ct).ConfigureAwait(false);

            // Auto-pin (TOFU) on first verified mutual authentication
            EnsurePeerPinnedOnFirstAuth(auth.ServerPeerId, snapshot.DisplayName, auth.ServerCertFingerprint);

            var updated = peer with
            {
                PeerId = auth.ServerPeerId,
                DisplayName = string.IsNullOrWhiteSpace(snapshot.DisplayName) ? peer.DisplayName : snapshot.DisplayName,
                AppVersion = snapshot.AppVersion,
                CertFingerprint = auth.ServerCertFingerprint,
                LastSeenUtc = DateTime.UtcNow,
                TrustState = LanPeerTrustState.Trusted,
                Drives = snapshot.Drives,
                IsBusy = snapshot.IsBusy,
                ActiveOperationSummary = snapshot.ActiveOperationSummary,
                LastError = null
            };

            // If this was a manual placeholder ID, replace it with the authenticated PeerId
            if (!peer.PeerId.Equals(updated.PeerId, StringComparison.OrdinalIgnoreCase))
                _peers.TryRemove(peer.PeerId, out _);

            _peers[updated.PeerId] = updated;
            PeersChanged?.Invoke(this, EventArgs.Empty);
            return updated;
        }
        catch (LanCertificateMismatchException ex)
        {
            var flagged = peer with
            {
                TrustState = LanPeerTrustState.FingerprintMismatch,
                CertFingerprint = ex.ActualFingerprint,
                LastError = ex.Message
            };
            _peers[peer.PeerId] = flagged;
            PeersChanged?.Invoke(this, EventArgs.Empty);
            throw;
        }
        catch (LanSecurityException ex)
        {
            var failed = peer with
            {
                TrustState = LanPeerTrustState.AuthFailed,
                LastError = ex.Message
            };
            _peers[peer.PeerId] = failed;
            PeersChanged?.Invoke(this, EventArgs.Empty);
            throw;
        }
        catch (Exception ex)
        {
            var failed = peer with { LastError = ex.Message };
            _peers[peer.PeerId] = failed;
            PeersChanged?.Invoke(this, EventArgs.Empty);
            throw;
        }
    }

    public async Task QueryAllPeersStatusAsync(CancellationToken ct = default)
    {
        var snapshot = Peers;
        var tasks = snapshot.Select(async p =>
        {
            try
            {
                await QueryPeerStatusAsync(p, ct).ConfigureAwait(false);
            }
            catch
            {
                // Error already recorded on peer item
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts a coordinated batch operation concurrently across all specified LAN peers (and optionally this PC).
    /// Returns immediately with a <see cref="LanBatchExecution"/> handle for live multi-progress monitoring and cancellation.
    /// </summary>
    public LanBatchExecution StartBatchOperation(LanBatchOperationSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.Targets.Count == 0)
            throw new ArgumentException("At least one target peer must be selected.", nameof(spec));

        bool hasRemoteTargets = spec.Targets.Any(t => !t.Peer.IsLocal);
        if (hasRemoteTargets && !HasClusterPassphrase)
            throw new LanSecurityException("Configure a LAN cluster passphrase before running operations on remote peers.");

        bool hasMasterSourceDrive = !string.IsNullOrWhiteSpace(spec.LocalMasterSourceDriveLetter);
        bool hasIsoBuilder = spec.LocalIsoBuilder is not null;
        if (spec.OperationType == LanOperationType.BurnIso &&
            !hasMasterSourceDrive &&
            !hasIsoBuilder &&
            (string.IsNullOrWhiteSpace(spec.LocalIsoFilePath) || !File.Exists(spec.LocalIsoFilePath)))
        {
            throw new FileNotFoundException("ISO image file not found.", spec.LocalIsoFilePath);
        }

        var handles = new List<LanPeerOperationHandle>(spec.Targets.Count);
        foreach (var target in spec.Targets)
        {
            handles.Add(new LanPeerOperationHandle(
                Guid.NewGuid().ToString("N"),
                target.Peer,
                target.TargetDriveLetter,
                target.CopyDestinationDriveLetter));
        }

        var batch = new LanBatchExecution(spec.Title, spec.OperationType, handles);
        lock (_stateLock)
        {
            _batches.Insert(0, batch);
            if (_batches.Count > 25)
                _batches.RemoveAt(_batches.Count - 1);
        }

        BatchStarted?.Invoke(this, batch);
        _ = RunBatchAsync(batch, spec);
        return batch;
    }

    private async Task RunBatchAsync(LanBatchExecution batch, LanBatchOperationSpec spec)
    {
        string? effectiveIsoPath = spec.LocalIsoFilePath;
        bool deleteIsoAfterBatch = spec.DeleteLocalIsoOnCompletion;

        try
        {
            long isoSize = 0;
            string isoSha256 = string.Empty;
            string displayFileName = string.Empty;

            // Optional Phase 0: 1-to-Many Master Disc Duplication — grab master disc on coordinator once
            if (spec.OperationType == LanOperationType.BurnIso &&
                !string.IsNullOrWhiteSpace(spec.LocalMasterSourceDriveLetter))
            {
                effectiveIsoPath = _settings.GetTempFileName(".iso");
                deleteIsoAfterBatch = true;

                using var grabCts = new CancellationTokenSource();
                var registrations = new List<CancellationTokenRegistration>(batch.PeerHandles.Count);
                try
                {
                    foreach (var h in batch.PeerHandles)
                    {
                        registrations.Add(h.Token.Register(() =>
                        {
                            if (batch.PeerHandles.All(x => x.Token.IsCancellationRequested))
                            {
                                try { grabCts.Cancel(); } catch { }
                            }
                        }));
                    }

                    var masterProgress = new SynchronousProgress<LanExecutionUpdate>(u =>
                    {
                        foreach (var h in batch.PeerHandles.Where(x => x.IsActive && !x.Token.IsCancellationRequested))
                        {
                            batch.NotifyProgress(h, new LanOperationProgressEvent(
                                h.OperationId,
                                h.Peer.PeerId,
                                h.Peer.DisplayName,
                                h.Peer.Endpoint,
                                h.Latest.DriveDisplayName,
                                LanPeerOpState.Grabbing,
                                u.Percent,
                                0,
                                u.TimeRemaining,
                                $"Reading master disc ({spec.LocalMasterSourceDriveLetter}:)... {u.Percent}%"));
                        }
                    });

                    await _executor.GrabDiscToFileAsync(
                        spec.LocalMasterSourceDriveLetter,
                        effectiveIsoPath,
                        spec.ReadSpeedKBps,
                        spec.IgnoreBadBlocks,
                        spec.DisableHardwareErrorCorrection,
                        spec.ReadRetries,
                        spec.DecryptCss,
                        masterProgress,
                        grabCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    foreach (var r in registrations)
                        r.Dispose();
                }
            }
            else if (spec.OperationType == LanOperationType.BurnIso && spec.LocalIsoBuilder is not null)
            {
                effectiveIsoPath = _settings.GetTempFileName(".iso");
                deleteIsoAfterBatch = true;

                using var buildCts = new CancellationTokenSource();
                var registrations = new List<CancellationTokenRegistration>(batch.PeerHandles.Count);
                try
                {
                    foreach (var h in batch.PeerHandles)
                    {
                        registrations.Add(h.Token.Register(() =>
                        {
                            if (batch.PeerHandles.All(x => x.Token.IsCancellationRequested))
                            {
                                try { buildCts.Cancel(); } catch { }
                            }
                        }));
                    }

                    var buildProgress = new SynchronousProgress<BurnProgress>(bp =>
                    {
                        foreach (var h in batch.PeerHandles.Where(x => x.IsActive && !x.Token.IsCancellationRequested))
                        {
                            batch.NotifyProgress(h, new LanOperationProgressEvent(
                                h.OperationId,
                                h.Peer.PeerId,
                                h.Peer.DisplayName,
                                h.Peer.Endpoint,
                                h.Latest.DriveDisplayName,
                                LanPeerOpState.Preparing,
                                Math.Clamp(bp.Percent, 0, 99),
                                0,
                                bp.TimeRemaining,
                                string.IsNullOrWhiteSpace(bp.Message) ? $"Building temporary ISO... {bp.Percent}%" : bp.Message));
                        }
                    });

                    await spec.LocalIsoBuilder(effectiveIsoPath, buildProgress, buildCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    foreach (var r in registrations)
                        r.Dispose();
                }
            }

            if (spec.OperationType == LanOperationType.BurnIso && !string.IsNullOrWhiteSpace(effectiveIsoPath))
            {
                var fi = new FileInfo(effectiveIsoPath);
                isoSize = fi.Length;
                displayFileName = fi.Name;

                foreach (var h in batch.PeerHandles.Where(x => x.IsActive && !x.Token.IsCancellationRequested))
                {
                    batch.NotifyProgress(h, new LanOperationProgressEvent(
                        h.OperationId, h.Peer.PeerId, h.Peer.DisplayName, h.Peer.Endpoint,
                        h.Latest.DriveDisplayName, LanPeerOpState.Preparing, 0,
                        Message: "Computing SHA-256 checksum of ISO image..."));
                }

                // Compute SHA-256 once on the coordinator before streaming to all peers in parallel
                using var hashCts = new CancellationTokenSource();
                isoSha256 = await LanSecurity.ComputeFileSha256HexAsync(effectiveIsoPath, hashCts.Token)
                    .ConfigureAwait(false);
            }

            LanClientAuthContext? authCtx = spec.Targets.Any(t => !t.Peer.IsLocal)
                ? CreateClientAuthContext()
                : null;

            var tasks = batch.PeerHandles.Select(handle =>
                RunSinglePeerAsync(batch, handle, spec, effectiveIsoPath, isoSize, isoSha256, displayFileName, authCtx));

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            foreach (var h in batch.PeerHandles.Where(x => x.IsActive))
            {
                batch.NotifyProgress(h, new LanOperationProgressEvent(
                    h.OperationId, h.Peer.PeerId, h.Peer.DisplayName, h.Peer.Endpoint,
                    h.Latest.DriveDisplayName, LanPeerOpState.Cancelled, 0,
                    Message: "Cancelled."));
            }
        }
        catch (Exception ex)
        {
            foreach (var h in batch.PeerHandles.Where(x => x.IsActive))
            {
                batch.NotifyProgress(h, new LanOperationProgressEvent(
                    h.OperationId, h.Peer.PeerId, h.Peer.DisplayName, h.Peer.Endpoint,
                    h.Latest.DriveDisplayName, LanPeerOpState.Failed, 0,
                    Message: "Batch setup failed.", ErrorMessage: ex.Message));
            }
        }
        finally
        {
            if (deleteIsoAfterBatch && !string.IsNullOrWhiteSpace(effectiveIsoPath))
            {
                try
                {
                    if (File.Exists(effectiveIsoPath))
                        File.Delete(effectiveIsoPath);
                }
                catch { }
            }

            batch.MarkFinished();
        }
    }

    private async Task RunSinglePeerAsync(
        LanBatchExecution batch,
        LanPeerOperationHandle handle,
        LanBatchOperationSpec spec,
        string? effectiveIsoPath,
        long isoSize,
        string isoSha256,
        string displayFileName,
        LanClientAuthContext? authCtx)
    {
        var req = new LanOperationRequest
        {
            OperationId = handle.OperationId,
            OperationType = spec.OperationType,
            DisplayTitle = spec.Title,
            TargetDriveLetter = handle.TargetDriveLetter,
            CopyDestinationDriveLetter = handle.CopyDestinationDriveLetter,
            DisplayFileName = displayFileName,
            IsoPayloadSizeBytes = isoSize,
            IsoPayloadSha256 = isoSha256,
            WriteSpeedKBps = spec.WriteSpeedKBps,
            WriteMode = spec.WriteMode,
            FinalizeDisc = spec.FinalizeDisc,
            VerifyData = spec.VerifyData,
            TestBurn = spec.TestBurn,
            EjectAfterBurn = spec.EjectAfterBurn,
            Copies = spec.Copies,
            FullErase = spec.FullErase,
            EjectAfterErase = spec.EjectAfterErase,
            CopyOutputNamePrefix = spec.CopyOutputNamePrefix,
            ReadSpeedKBps = spec.ReadSpeedKBps,
            IgnoreBadBlocks = spec.IgnoreBadBlocks,
            DisableHardwareErrorCorrection = spec.DisableHardwareErrorCorrection,
            ReadRetries = spec.ReadRetries,
            DecryptCss = spec.DecryptCss,
            EjectAfterCopy = spec.EjectAfterCopy,
            CopyMainTitleMpg = spec.CopyMainTitleMpg,
            AllowUnfinalizedRecovery = spec.AllowUnfinalizedRecovery,
            PullOutputToCoordinator = spec.PullOutputToCoordinator,
            DvdTitleNumber = spec.DvdTitleNumber,
            DvdAngleNumber = spec.DvdAngleNumber,
            DvdChapterMode = spec.DvdChapterMode,
            DvdChapterNumber = spec.DvdChapterNumber,
            DvdCrf = spec.DvdCrf,
            DvdPreset = spec.DvdPreset,
            DvdEncoder = spec.DvdEncoder,
            DvdAspectRatio = spec.DvdAspectRatio,
            DvdDeinterlace = spec.DvdDeinterlace,
            DvdStereoDownmix = spec.DvdStereoDownmix,
            DvdUseReadBufferPipe = spec.DvdUseReadBufferPipe,
            DvdIncludeFirstSubtitle = spec.DvdIncludeFirstSubtitle,
            DvdSubtitleOutputMode = spec.DvdSubtitleOutputMode,
            DvdPreferredAudioLanguage = spec.DvdPreferredAudioLanguage,
            DvdPreferredSubtitleLanguage = spec.DvdPreferredSubtitleLanguage,
            DvdSubtitleOcrLanguage = spec.DvdSubtitleOcrLanguage,
            CopyMoviesPreserveSubfolders = spec.CopyMoviesPreserveSubfolders,
            CopyMoviesIncludeSubtitles = spec.CopyMoviesIncludeSubtitles,
            CopyMoviesConvertLegacyToMp4 = spec.CopyMoviesConvertLegacyToMp4,
            CopyMoviesMediaFilter = spec.CopyMoviesMediaFilter,
            RipAudioFormat = spec.RipAudioFormat
        };

        try
        {
            handle.Token.ThrowIfCancellationRequested();

            if (handle.Peer.IsLocal)
            {
                string driveName = await _executor.ResolveDriveDisplayNameAsync(
                    handle.TargetDriveLetter,
                    spec.OperationType,
                    handle.Token).ConfigureAwait(false);

                var localProgress = new SynchronousProgress<LanExecutionUpdate>(u =>
                {
                    batch.NotifyProgress(handle, new LanOperationProgressEvent(
                        handle.OperationId,
                        handle.Peer.PeerId,
                        handle.Peer.DisplayName,
                        handle.Peer.Endpoint,
                        string.IsNullOrWhiteSpace(u.DriveDisplayName) ? driveName : u.DriveDisplayName,
                        u.State,
                        u.Percent,
                        u.BufferPercent,
                        u.TimeRemaining,
                        u.Message));
                });

                await _executor.ExecuteAsync(req, effectiveIsoPath, localProgress, handle.Token).ConfigureAwait(false);

                if (handle.IsActive)
                {
                    batch.NotifyProgress(handle, new LanOperationProgressEvent(
                        handle.OperationId, handle.Peer.PeerId, handle.Peer.DisplayName, handle.Peer.Endpoint,
                        driveName, LanPeerOpState.Completed, 100, Message: "Completed successfully."));
                }
            }
            else
            {
                var remoteProgress = new SynchronousProgress<LanOperationProgressEvent>(ev =>
                {
                    batch.NotifyProgress(handle, ev);
                });

                string? pullDir = spec.PullOutputToCoordinator ? ResolveCoordinatorCopyOutputDirectory() : null;
                var auth = await _client.RunOperationAsync(
                    handle.Peer,
                    req,
                    effectiveIsoPath,
                    authCtx!,
                    remoteProgress,
                    handle.Token,
                    pullDir).ConfigureAwait(false);

                EnsurePeerPinnedOnFirstAuth(auth.ServerPeerId, auth.ServerDisplayName, auth.ServerCertFingerprint);
            }
        }
        catch (OperationCanceledException)
        {
            if (handle.IsActive)
            {
                batch.NotifyProgress(handle, new LanOperationProgressEvent(
                    handle.OperationId, handle.Peer.PeerId, handle.Peer.DisplayName, handle.Peer.Endpoint,
                    handle.Latest.DriveDisplayName, LanPeerOpState.Cancelled, 0, Message: "Cancelled."));
            }
        }
        catch (Exception ex)
        {
            if (handle.IsActive)
            {
                batch.NotifyProgress(handle, new LanOperationProgressEvent(
                    handle.OperationId, handle.Peer.PeerId, handle.Peer.DisplayName, handle.Peer.Endpoint,
                    handle.Latest.DriveDisplayName, LanPeerOpState.Failed, 0,
                    Message: "Operation failed.", ErrorMessage: ex.Message));
            }
        }
    }

    private LanClientAuthContext CreateClientAuthContext()
    {
        byte[]? keyCopy = GetClusterKeyCopy();
        if (keyCopy is null)
            throw new LanSecurityException("Cluster passphrase is not configured.");

        return new LanClientAuthContext(
            _identity,
            LocalDisplayName,
            keyCopy,
            _settings.Current.LanRestrictToPrivateSubnets,
            GetPinnedFingerprint);
    }

    private (bool Allowed, string? Reason) ValidateIncomingPeerTrust(string clientPeerId, string clientCertFingerprint)
    {
        var trusted = _settings.Current.LanTrustedPeers
            .FirstOrDefault(t => t.PeerId.Equals(clientPeerId, StringComparison.OrdinalIgnoreCase));

        if (trusted is not null)
        {
            if (!LanSecurity.FingerprintsEqual(trusted.CertFingerprint, clientCertFingerprint))
            {
                return (false, "Certificate fingerprint mismatch for previously trusted peer.");
            }
            return (true, null);
        }

        if (_settings.Current.LanRequireTrustedPeer)
        {
            return (false, "Host requires explicit peer approval. Trust this peer on the target PC first.");
        }

        return (true, null);
    }

    private string? GetPinnedFingerprint(string peerId)
    {
        var trusted = _settings.Current.LanTrustedPeers
            .FirstOrDefault(t => t.PeerId.Equals(peerId, StringComparison.OrdinalIgnoreCase));
        return trusted?.CertFingerprint;
    }

    private string ResolveCoordinatorCopyOutputDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_settings.Current.LanCopyOutputDirectory))
            return _settings.Current.LanCopyOutputDirectory;

        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(docs))
            return Path.Combine(docs, "CDBurner10", "LanCopies");

        return Path.Combine(Path.GetTempPath(), "CDBurner10", "LanCopies");
    }

    private void EnsurePeerPinnedOnFirstAuth(string peerId, string displayName, string certFingerprint)
    {
        if (string.IsNullOrWhiteSpace(peerId) || string.IsNullOrWhiteSpace(certFingerprint))
            return;

        var list = _settings.Current.LanTrustedPeers;
        if (!list.Any(t => t.PeerId.Equals(peerId, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(new LanTrustedPeerRecord(peerId, displayName, LanSecurity.NormalizeFingerprint(certFingerprint), DateTime.UtcNow));
            _settings.Save();
        }
    }

    private void OnDiscoveryPeerUpdated(object? sender, LanPeerInfo discovered)
    {
        var trustState = EvaluateDiscoveryTrust(discovered.PeerId, discovered.CertFingerprint);
        string? mismatchError = trustState == LanPeerTrustState.FingerprintMismatch
            ? "Warning: Advertised TLS certificate fingerprint differs from pinned trusted peer."
            : null;

        _peers.AddOrUpdate(
            discovered.PeerId,
            _ => discovered with { TrustState = trustState, LastError = mismatchError },
            (_, existing) => existing with
            {
                DisplayName = discovered.DisplayName,
                Address = discovered.Address,
                TcpPort = discovered.TcpPort,
                AppVersion = discovered.AppVersion,
                CertFingerprint = discovered.CertFingerprint,
                LastSeenUtc = discovered.LastSeenUtc,
                TrustState = trustState == LanPeerTrustState.FingerprintMismatch
                    ? LanPeerTrustState.FingerprintMismatch
                    : (existing.TrustState == LanPeerTrustState.Trusted && trustState == LanPeerTrustState.Trusted
                        ? LanPeerTrustState.Trusted
                        : trustState),
                LastError = mismatchError ?? existing.LastError
            });

        PeersChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnDiscoveryPeerExpired(object? sender, string peerId)
    {
        if (_peers.TryGetValue(peerId, out var peer) && !peer.IsManual)
        {
            _peers.TryRemove(peerId, out _);
            PeersChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private LanPeerTrustState EvaluateDiscoveryTrust(string peerId, string certFingerprint)
    {
        string? pinned = GetPinnedFingerprint(peerId);
        if (string.IsNullOrWhiteSpace(pinned))
            return LanPeerTrustState.Unknown;

        return LanSecurity.FingerprintsEqual(pinned, certFingerprint)
            ? LanPeerTrustState.Trusted
            : LanPeerTrustState.FingerprintMismatch;
    }

    private void LoadClusterKeyFromSettings()
    {
        string pass = GetSavedPassphrase();
        byte[]? derived = null;
        if (!string.IsNullOrWhiteSpace(pass) && pass.Length >= LanSecurity.MinPassphraseLength)
        {
            try { derived = LanSecurity.DeriveClusterKey(pass); } catch { }
        }

        lock (_stateLock)
        {
            if (_clusterKey is not null)
                CryptographicOperations.ZeroMemory(_clusterKey);
            _clusterKey = derived;
        }
    }

    private void LoadManualPeersFromSettings()
    {
        foreach (var manual in _settings.Current.LanManualPeers)
        {
            if (string.IsNullOrWhiteSpace(manual.Address) || manual.TcpPort is < 1024 or > 65535)
                continue;

            string key = $"manual:{manual.Address.Trim().ToLowerInvariant()}:{manual.TcpPort}";
            string label = string.IsNullOrWhiteSpace(manual.Label) ? manual.Address.Trim() : manual.Label.Trim();
            _peers.TryAdd(key, new LanPeerInfo(
                key,
                label,
                manual.Address.Trim(),
                manual.TcpPort,
                "unknown",
                string.Empty,
                DateTime.UtcNow,
                IsManual: true));
        }
    }

    private byte[]? GetClusterKeyCopy()
    {
        lock (_stateLock)
        {
            return _clusterKey is { Length: 32 } ? (byte[])_clusterKey.Clone() : null;
        }
    }

    private static string ResolveDisplayName(string? configured) =>
        string.IsNullOrWhiteSpace(configured) ? Environment.MachineName : configured.Trim();

    private static int ClampPort(int port, int fallback) =>
        port is >= 1024 and <= 65535 ? port : fallback;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _discovery.Dispose();
        _server.Dispose();
        _identity.Dispose();

        lock (_stateLock)
        {
            if (_clusterKey is not null)
            {
                CryptographicOperations.ZeroMemory(_clusterKey);
                _clusterKey = null;
            }
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
