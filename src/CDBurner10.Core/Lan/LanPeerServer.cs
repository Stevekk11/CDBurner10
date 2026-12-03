using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using CDBurner10.Core.Native;
using CDBurner10.Core.Utilities;

namespace CDBurner10.Core.Lan;

public sealed record LanServerOptions(
    int TcpPort,
    string DisplayName,
    string AppVersion,
    byte[] ClusterKey,
    bool AllowRemoteOperations,
    bool RestrictToPrivateSubnets,
    bool RequireTrustedPeer,
    long MaxUploadSizeBytes,
    string StagingDirectory,
    Func<string, string, (bool Allowed, string? Reason)>? PeerTrustValidator = null);

public sealed record LanIncomingOperationEvent(
    string OperationId,
    string RemotePeerId,
    string RemotePeerName,
    LanOperationType OperationType,
    string Title,
    LanPeerOpState State,
    int Percent,
    string Message,
    string? ErrorMessage = null);

/// <summary>
/// Secure TLS 1.3/1.2 TCP server that handles authenticated LAN status queries and remote optical operations.
/// </summary>
public sealed class LanPeerServer : IDisposable
{
    private readonly LanIdentityManager _identity;
    private readonly ILanOperationExecutor _executor;
    private readonly LanAuthRateLimiter _rateLimiter;
    private readonly SemaphoreSlim _connectionSlots = new(LanConstants.MaxConcurrentConnections, LanConstants.MaxConcurrentConnections);
    private readonly SemaphoreSlim _activeOpGate = new(1, 1);
    private readonly object _lifecycleLock = new();
    private readonly object _activeOpLock = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private LanServerOptions? _options;
    private string? _activeOperationSummary;
    private CancellationTokenSource? _activeOperationCts;
    private bool _disposed;

    public bool IsRunning => _listener is not null && _cts is not null && !_cts.IsCancellationRequested;

    public int ListeningPort { get; private set; }

    public bool IsBusy
    {
        get { lock (_activeOpLock) return _activeOperationSummary is not null; }
    }

    public string? ActiveOperationSummary
    {
        get { lock (_activeOpLock) return _activeOperationSummary; }
    }

    public event EventHandler<LanIncomingOperationEvent>? IncomingOperationUpdated;

    public LanPeerServer(
        LanIdentityManager identity,
        ILanOperationExecutor executor,
        LanAuthRateLimiter? rateLimiter = null)
    {
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _rateLimiter = rateLimiter ?? new LanAuthRateLimiter();
    }

    public void Start(LanServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.ClusterKey is null || options.ClusterKey.Length != 32)
            throw new LanSecurityException("A valid cluster passphrase must be configured before starting the LAN server.");

        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopInternal();

            _options = options;
            _cts = new CancellationTokenSource();

            var listener = TcpListener.Create(options.TcpPort);
            listener.Start(backlog: 32);
            _listener = listener;
            ListeningPort = ((IPEndPoint)listener.LocalEndpoint).Port;

            var ct = _cts.Token;
            _acceptTask = Task.Run(() => AcceptLoopAsync(listener, ct), ct);
            DiagnosticLogger.Info("LAN", $"Secure TLS LAN server listening on port {ListeningPort} (RemoteOps={(options.AllowRemoteOperations ? "ON" : "OFF")}).");
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            StopInternal();
        }
    }

    public void CancelActiveOperation()
    {
        lock (_activeOpLock)
        {
            try { _activeOperationCts?.Cancel(); } catch { }
        }
    }

    private void StopInternal()
    {
        CancelActiveOperation();

        var cts = _cts;
        _cts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        var listener = _listener;
        _listener = null;
        ListeningPort = 0;
        if (listener is not null)
        {
            try { listener.Stop(); } catch { }
        }

        cts?.Dispose();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                DiagnosticLogger.Warn("LAN", $"Accept failed: {ex.Message}");
                continue;
            }

            if (!_connectionSlots.Wait(0))
            {
                DiagnosticLogger.Warn("LAN-Security", "Rejected incoming LAN connection: max concurrent connections reached.");
                client.Dispose();
                continue;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleClientAsync(client, ct).ConfigureAwait(false);
                }
                finally
                {
                    client.Dispose();
                    _connectionSlots.Release();
                }
            }, ct);
        }
    }

    private async Task HandleClientAsync(TcpClient tcpClient, CancellationToken serverCt)
    {
        var opts = _options;
        if (opts is null) return;

        var remoteIp = (tcpClient.Client.RemoteEndPoint as IPEndPoint)?.Address;
        if (remoteIp is null) return;

        if (opts.RestrictToPrivateSubnets && !LanSecurity.IsPrivateOrLoopbackAddress(remoteIp))
        {
            DiagnosticLogger.Warn("LAN-Security", $"Rejected non-LAN IP connection from {remoteIp}.");
            return;
        }

        if (_rateLimiter.IsBlocked(remoteIp, out var retryAfter))
        {
            DiagnosticLogger.Warn("LAN-Security", $"Blocked rate-limited IP {remoteIp} (retry in {retryAfter.TotalSeconds:0}s).");
            return;
        }

        tcpClient.NoDelay = true;
        string? capturedClientCertFp = null;

        await using var ssl = new SslStream(
            tcpClient.GetStream(),
            leaveInnerStreamOpen: false,
            userCertificateValidationCallback: (_, cert, _, _) =>
            {
                if (cert is null) return false;
                try
                {
                    using var x509 = new X509Certificate2(cert);
                    capturedClientCertFp = LanSecurity.GetCertFingerprint(x509);
                    return !string.IsNullOrEmpty(capturedClientCertFp);
                }
                catch
                {
                    return false;
                }
            });

        // 1. TLS 1.3 / 1.2 + Channel-Bound Mutual HMAC-SHA256 Auth under strict timeout
        string remotePeerId;
        string remotePeerName;
        using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt))
        {
            handshakeCts.CancelAfter(LanConstants.HandshakeTimeoutMs);
            try
            {
                await ssl.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _identity.Certificate,
                        ClientCertificateRequired = true,
                        EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    },
                    handshakeCts.Token).ConfigureAwait(false);

                if (string.IsNullOrEmpty(capturedClientCertFp))
                {
                    _rateLimiter.RecordFailure(remoteIp);
                    DiagnosticLogger.Warn("LAN-Security", $"Client {remoteIp} did not present a valid TLS certificate.");
                    return;
                }

                var authResult = await PerformServerAuthHandshakeAsync(ssl, opts, capturedClientCertFp, remoteIp, handshakeCts.Token)
                    .ConfigureAwait(false);
                if (!authResult.Authenticated)
                    return;

                remotePeerId = authResult.PeerId;
                remotePeerName = authResult.DisplayName;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !serverCt.IsCancellationRequested)
            {
                _rateLimiter.RecordFailure(remoteIp);
                DiagnosticLogger.Warn("LAN-Security", $"TLS/Auth handshake failed from {remoteIp}: {ex.Message}");
                return;
            }
        }

        DiagnosticLogger.Info("LAN", $"Authenticated peer '{remotePeerName}' ({remotePeerId}) from {remoteIp} via {ssl.SslProtocol}.");

        // 2. Authenticated Command Loop
        while (!serverCt.IsCancellationRequested)
        {
            LanFrame? frame;
            try
            {
                frame = await LanProtocol.ReadFrameAsync(ssl, LanConstants.MaxControlFrameBytes, serverCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (IOException)
            {
                break;
            }
            catch (Exception ex)
            {
                DiagnosticLogger.Warn("LAN", $"Session error with '{remotePeerName}': {ex.Message}");
                break;
            }

            if (frame is null)
                break;

            switch (frame.Value.Type)
            {
                case LanMessageType.Ping:
                    await LanProtocol.WriteEmptyFrameAsync(ssl, LanMessageType.Pong, serverCt).ConfigureAwait(false);
                    break;

                case LanMessageType.StatusRequest:
                    await HandleStatusRequestAsync(ssl, opts, serverCt).ConfigureAwait(false);
                    break;

                case LanMessageType.OperationStart:
                    await HandleOperationStartAsync(ssl, opts, frame.Value.Payload, remotePeerId, remotePeerName, serverCt)
                        .ConfigureAwait(false);
                    break;

                default:
                    DiagnosticLogger.Warn("LAN-Security", $"Unexpected message type {frame.Value.Type} from '{remotePeerName}'. Closing connection.");
                    return;
            }
        }
    }

    private async Task<(bool Authenticated, string PeerId, string DisplayName)> PerformServerAuthHandshakeAsync(
        SslStream ssl,
        LanServerOptions opts,
        string clientCertFp,
        IPAddress remoteIp,
        CancellationToken ct)
    {
        byte[] serverNonce = RandomNumberGenerator.GetBytes(32);
        var challenge = new LanAuthChallengePayload(
            LanConstants.ProtocolVersion,
            _identity.PeerId,
            opts.DisplayName,
            opts.AppVersion,
            _identity.CertFingerprint,
            Convert.ToBase64String(serverNonce));

        await LanProtocol.WriteJsonFrameAsync(ssl, LanMessageType.AuthChallenge, challenge, ct).ConfigureAwait(false);

        var respFrame = await LanProtocol.ReadFrameAsync(ssl, LanConstants.MaxControlFrameBytes, ct).ConfigureAwait(false);
        if (respFrame is null || respFrame.Value.Type != LanMessageType.AuthResponse)
        {
            _rateLimiter.RecordFailure(remoteIp);
            return (false, string.Empty, string.Empty);
        }

        var resp = LanProtocol.DeserializeJson<LanAuthResponsePayload>(respFrame.Value.Payload);
        if (resp.ProtocolVersion != LanConstants.ProtocolVersion ||
            string.IsNullOrWhiteSpace(resp.ClientPeerId) ||
            resp.ClientPeerId.Length > 64)
        {
            _rateLimiter.RecordFailure(remoteIp);
            await SendAuthRejectAsync(ssl, "Unsupported protocol version or invalid peer ID.", ct).ConfigureAwait(false);
            return (false, string.Empty, string.Empty);
        }

        // Ensure client's claimed cert fingerprint matches the actual TLS socket client certificate
        if (!LanSecurity.FingerprintsEqual(resp.ClientCertFingerprint, clientCertFp))
        {
            _rateLimiter.RecordFailure(remoteIp);
            DiagnosticLogger.Warn("LAN-Security", $"Client {remoteIp} certificate fingerprint claim mismatch.");
            await SendAuthRejectAsync(ssl, "Client certificate binding mismatch.", ct).ConfigureAwait(false);
            return (false, string.Empty, string.Empty);
        }

        byte[] clientNonce;
        byte[] clientProof;
        try
        {
            clientNonce = Convert.FromBase64String(resp.ClientNonceBase64);
            clientProof = Convert.FromBase64String(resp.ClientProofBase64);
        }
        catch (FormatException)
        {
            _rateLimiter.RecordFailure(remoteIp);
            await SendAuthRejectAsync(ssl, "Malformed authentication response.", ct).ConfigureAwait(false);
            return (false, string.Empty, string.Empty);
        }

        bool proofOk = clientNonce.Length == 32 && LanSecurity.VerifyAuthProof(
            opts.ClusterKey,
            "CLIENT",
            serverNonce,
            clientNonce,
            resp.ClientPeerId,
            _identity.PeerId,
            clientCertFp,
            _identity.CertFingerprint,
            clientProof);

        if (!proofOk)
        {
            _rateLimiter.RecordFailure(remoteIp);
            DiagnosticLogger.Warn("LAN-Security", $"Authentication failed (invalid cluster passphrase/proof) from {remoteIp} ({resp.ClientDisplayName}).");
            await SendAuthRejectAsync(ssl, "Authentication failed: invalid cluster passphrase.", ct).ConfigureAwait(false);
            return (false, string.Empty, string.Empty);
        }

        if (opts.PeerTrustValidator is not null)
        {
            var (allowed, reason) = opts.PeerTrustValidator(resp.ClientPeerId, clientCertFp);
            if (!allowed)
            {
                _rateLimiter.RecordFailure(remoteIp);
                DiagnosticLogger.Warn("LAN-Security", $"Peer '{resp.ClientDisplayName}' ({resp.ClientPeerId}) denied by trust policy: {reason}");
                await SendAuthRejectAsync(ssl, reason ?? "Peer is not trusted by this host.", ct).ConfigureAwait(false);
                return (false, string.Empty, string.Empty);
            }
        }

        _rateLimiter.RecordSuccess(remoteIp);

        byte[] serverProof = LanSecurity.ComputeAuthProof(
            opts.ClusterKey,
            "SERVER",
            serverNonce,
            clientNonce,
            resp.ClientPeerId,
            _identity.PeerId,
            clientCertFp,
            _identity.CertFingerprint);

        await LanProtocol.WriteJsonFrameAsync(
            ssl,
            LanMessageType.AuthResult,
            new LanAuthResultPayload(true, null, Convert.ToBase64String(serverProof)),
            ct).ConfigureAwait(false);

        string displayName = string.IsNullOrWhiteSpace(resp.ClientDisplayName) ? resp.ClientPeerId : resp.ClientDisplayName.Trim();
        return (true, resp.ClientPeerId, displayName);
    }

    private static Task SendAuthRejectAsync(Stream ssl, string reason, CancellationToken ct) =>
        LanProtocol.WriteJsonFrameAsync(ssl, LanMessageType.AuthResult, new LanAuthResultPayload(false, reason, null), ct);

    private async Task HandleStatusRequestAsync(SslStream ssl, LanServerOptions opts, CancellationToken ct)
    {
        IReadOnlyList<LanDriveSummary> drives;
        try
        {
            drives = await _executor.GetDrivesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("LAN", $"Drive query failed during StatusRequest: {ex.Message}");
            drives = Array.Empty<LanDriveSummary>();
        }

        var snapshot = new LanPeerStatusSnapshot(
            _identity.PeerId,
            opts.DisplayName,
            opts.AppVersion,
            _identity.CertFingerprint,
            IsBusy,
            ActiveOperationSummary,
            drives);

        await LanProtocol.WriteJsonFrameAsync(ssl, LanMessageType.StatusResponse, snapshot, ct).ConfigureAwait(false);
    }

    private async Task HandleOperationStartAsync(
        SslStream ssl,
        LanServerOptions opts,
        byte[] payload,
        string remotePeerId,
        string remotePeerName,
        CancellationToken serverCt)
    {
        var request = LanProtocol.DeserializeJson<LanOperationRequest>(payload);

        if (!opts.AllowRemoteOperations)
        {
            await LanProtocol.WriteJsonFrameAsync(
                ssl,
                LanMessageType.OperationAck,
                new LanOperationAckPayload(request.OperationId, false, "Remote operations are disabled on this PC.", null),
                serverCt).ConfigureAwait(false);
            return;
        }

        // Validate operation ID early before creating any staging paths
        string? stagedPath = null;
        try
        {
            if (request.OperationType == LanOperationType.BurnIso)
            {
                if (request.IsoPayloadSizeBytes <= 0 || request.IsoPayloadSizeBytes > opts.MaxUploadSizeBytes)
                {
                    await LanProtocol.WriteJsonFrameAsync(
                        ssl,
                        LanMessageType.OperationAck,
                        new LanOperationAckPayload(request.OperationId, false,
                            $"ISO payload size ({request.IsoPayloadSizeBytes:N0} bytes) exceeds allowed limit ({opts.MaxUploadSizeBytes:N0} bytes).",
                            null),
                        serverCt).ConfigureAwait(false);
                    return;
                }

                string expectedHash = LanSecurity.NormalizeFingerprint(request.IsoPayloadSha256);
                if (expectedHash.Length != 64 || !expectedHash.All(Uri.IsHexDigit))
                {
                    await LanProtocol.WriteJsonFrameAsync(
                        ssl,
                        LanMessageType.OperationAck,
                        new LanOperationAckPayload(request.OperationId, false, "Missing or invalid ISO SHA-256 digest.", null),
                        serverCt).ConfigureAwait(false);
                    return;
                }

                stagedPath = LanSecurity.CreateSafeStagingFilePath(opts.StagingDirectory, request.OperationId, ".iso");

                // Check available disk space in staging directory
                if (!HasSufficientFreeSpace(opts.StagingDirectory, request.IsoPayloadSizeBytes))
                {
                    await LanProtocol.WriteJsonFrameAsync(
                        ssl,
                        LanMessageType.OperationAck,
                        new LanOperationAckPayload(request.OperationId, false, "Insufficient free disk space in LAN staging directory.", null),
                        serverCt).ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (LanSecurityException ex)
        {
            await LanProtocol.WriteJsonFrameAsync(
                ssl,
                LanMessageType.OperationAck,
                new LanOperationAckPayload(request.OperationId, false, ex.Message, null),
                serverCt).ConfigureAwait(false);
            return;
        }

        if (!await _activeOpGate.WaitAsync(0, serverCt).ConfigureAwait(false))
        {
            await LanProtocol.WriteJsonFrameAsync(
                ssl,
                LanMessageType.OperationAck,
                new LanOperationAckPayload(request.OperationId, false, $"This PC is already busy running: {ActiveOperationSummary}", null),
                serverCt).ConfigureAwait(false);
            return;
        }

        string resolvedDriveName = string.Empty;
        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        using var writeLock = new SemaphoreSlim(1, 1);
        IDisposable? sleepGuard = null;

        try
        {
            try
            {
                resolvedDriveName = await _executor.ResolveDriveDisplayNameAsync(
                    request.TargetDriveLetter,
                    request.OperationType,
                    opCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await LanProtocol.WriteJsonFrameAsync(
                    ssl,
                    LanMessageType.OperationAck,
                    new LanOperationAckPayload(request.OperationId, false, ex.Message, null),
                    serverCt).ConfigureAwait(false);
                return;
            }

            string opTitle = string.IsNullOrWhiteSpace(request.DisplayTitle)
                ? request.OperationType.ToString()
                : request.DisplayTitle;

            lock (_activeOpLock)
            {
                _activeOperationSummary = $"{opTitle} (from {remotePeerName})";
                _activeOperationCts = opCts;
            }

            sleepGuard = SystemPowerHelper.PreventSleep($"LAN: {opTitle}");
            DiagnosticLogger.Info("LAN", $"Accepted remote operation {request.OperationId} ({request.OperationType}) from '{remotePeerName}' targeting '{resolvedDriveName}'.");

            await LanProtocol.WriteJsonFrameAsync(
                ssl,
                LanMessageType.OperationAck,
                new LanOperationAckPayload(request.OperationId, true, null, resolvedDriveName),
                serverCt).ConfigureAwait(false);

            RaiseIncoming(request, remotePeerId, remotePeerName, opTitle, LanPeerOpState.Preparing, 0, "Accepted remote operation");

            // Step A: Receive staged ISO payload with incremental SHA-256 verification if BurnIso
            if (request.OperationType == LanOperationType.BurnIso && stagedPath is not null)
            {
                RaiseIncoming(request, remotePeerId, remotePeerName, opTitle, LanPeerOpState.Transferring, 0, "Receiving ISO image...");
                await ReceiveStagedIsoAsync(ssl, stagedPath, request, resolvedDriveName, remotePeerId, remotePeerName, opTitle, opCts.Token)
                    .ConfigureAwait(false);
            }

            // Step B: Execute operation while listening concurrently for remote cancel frames
            using var cancelListenCts = CancellationTokenSource.CreateLinkedTokenSource(opCts.Token);
            var cancelListenerTask = Task.Run(async () =>
            {
                try
                {
                    while (!cancelListenCts.IsCancellationRequested)
                    {
                        var frame = await LanProtocol.ReadFrameAsync(ssl, LanConstants.MaxControlFrameBytes, cancelListenCts.Token)
                            .ConfigureAwait(false);
                        if (frame is null)
                        {
                            // Controller disconnected — cancel operation gracefully
                            opCts.Cancel();
                            break;
                        }
                        if (frame.Value.Type == LanMessageType.OperationCancel)
                        {
                            DiagnosticLogger.Info("LAN", $"Remote cancel received for operation {request.OperationId} from '{remotePeerName}'.");
                            opCts.Cancel();
                            break;
                        }
                    }
                }
                catch
                {
                    // Stream closed or cancel listener ended normally when operation completed
                }
            }, CancellationToken.None);

            var completedOutputPaths = new List<string>();
            var completedOutputSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var progress = new SynchronousProgress<LanExecutionUpdate>(update =>
            {
                if (!string.IsNullOrWhiteSpace(update.OutputFilePath) && completedOutputSet.Add(update.OutputFilePath))
                    completedOutputPaths.Add(update.OutputFilePath);

                if (update.OutputFilePaths is { Count: > 0 })
                {
                    foreach (string p in update.OutputFilePaths)
                    {
                        if (!string.IsNullOrWhiteSpace(p) && completedOutputSet.Add(p))
                            completedOutputPaths.Add(p);
                    }
                }

                string driveLabel = string.IsNullOrWhiteSpace(update.DriveDisplayName) ? resolvedDriveName : update.DriveDisplayName;
                RaiseIncoming(request, remotePeerId, remotePeerName, opTitle, update.State, update.Percent, update.Message);

                var progressPayload = new LanOperationProgressPayload(
                    request.OperationId,
                    update.State,
                    update.Percent,
                    update.BufferPercent,
                    Math.Max(0, update.TimeRemaining.TotalSeconds),
                    update.Message,
                    driveLabel);

                _ = SendFrameSerializedAsync(ssl, writeLock, LanMessageType.OperationProgress, progressPayload, CancellationToken.None);
            });

            try
            {
                await _executor.ExecuteAsync(request, stagedPath, progress, opCts.Token).ConfigureAwait(false);

                if (request.PullOutputToCoordinator)
                {
                    foreach (string outFile in completedOutputPaths)
                    {
                        if (!File.Exists(outFile)) continue;
                        await StreamOutputToCoordinatorAsync(
                            ssl,
                            writeLock,
                            request.OperationId,
                            outFile,
                            resolvedDriveName,
                            opCts.Token).ConfigureAwait(false);
                    }
                }

                await SendFrameSerializedAsync(
                    ssl,
                    writeLock,
                    LanMessageType.OperationFinished,
                    new LanOperationFinishedPayload(request.OperationId, LanPeerOpState.Completed, "Operation completed successfully.", null),
                    serverCt).ConfigureAwait(false);

                RaiseIncoming(request, remotePeerId, remotePeerName, opTitle, LanPeerOpState.Completed, 100, "Operation completed successfully.");
                DiagnosticLogger.Info("LAN", $"Remote operation {request.OperationId} completed successfully.");
            }
            catch (OperationCanceledException)
            {
                await SendFrameSerializedAsync(
                    ssl,
                    writeLock,
                    LanMessageType.OperationFinished,
                    new LanOperationFinishedPayload(request.OperationId, LanPeerOpState.Cancelled, "Operation cancelled.", null),
                    CancellationToken.None).ConfigureAwait(false);

                RaiseIncoming(request, remotePeerId, remotePeerName, opTitle, LanPeerOpState.Cancelled, 0, "Operation cancelled.");
                DiagnosticLogger.Info("LAN", $"Remote operation {request.OperationId} was cancelled.");
            }
            catch (Exception ex)
            {
                await SendFrameSerializedAsync(
                    ssl,
                    writeLock,
                    LanMessageType.OperationFinished,
                    new LanOperationFinishedPayload(request.OperationId, LanPeerOpState.Failed, "Operation failed.", ex.Message),
                    CancellationToken.None).ConfigureAwait(false);

                RaiseIncoming(request, remotePeerId, remotePeerName, opTitle, LanPeerOpState.Failed, 0, "Operation failed.", ex.Message);
                DiagnosticLogger.Error("LAN", $"Remote operation {request.OperationId} failed: {ex.Message}");
            }
            finally
            {
                cancelListenCts.Cancel();
                // Do not block waiting indefinitely if controller hasn't closed socket
                await Task.WhenAny(cancelListenerTask, Task.Delay(250)).ConfigureAwait(false);
            }
        }
        finally
        {
            sleepGuard?.Dispose();
            lock (_activeOpLock)
            {
                _activeOperationSummary = null;
                _activeOperationCts = null;
            }
            CleanupStagingFile(stagedPath);
            _activeOpGate.Release();
        }
    }

    private async Task ReceiveStagedIsoAsync(
        SslStream ssl,
        string stagedPath,
        LanOperationRequest request,
        string driveName,
        string remotePeerId,
        string remotePeerName,
        string opTitle,
        CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(stagedPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        long expectedSize = request.IsoPayloadSizeBytes;
        string expectedHash = LanSecurity.NormalizeFingerprint(request.IsoPayloadSha256);
        long received = 0;
        int lastPct = -1;

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var fs = new FileStream(
            stagedPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 128 * 1024,
            useAsync: true))
        {
            while (true)
            {
                var frame = await LanProtocol.ReadFrameAsync(ssl, LanConstants.MaxFileChunkFrameBytes, ct).ConfigureAwait(false);
                if (frame is null)
                    throw new EndOfStreamException("Connection closed before ISO file transfer completed.");

                if (frame.Value.Type == LanMessageType.OperationCancel)
                    throw new OperationCanceledException("Transfer cancelled by remote controller.");

                if (frame.Value.Type == LanMessageType.FileComplete)
                {
                    var complete = LanProtocol.DeserializeJson<LanFileCompletePayload>(frame.Value.Payload);
                    if (complete.TotalBytesSent != received || received != expectedSize)
                    {
                        throw new LanSecurityException($"ISO transfer size mismatch: expected {expectedSize:N0} bytes, received {received:N0} bytes.");
                    }
                    break;
                }

                if (frame.Value.Type != LanMessageType.FileChunk)
                    throw new LanSecurityException($"Unexpected frame {frame.Value.Type} during ISO file transfer.");

                var (offset, data) = LanProtocol.ParseFileChunk(frame.Value.Payload);
                if (offset != received)
                    throw new LanSecurityException($"Non-sequential chunk offset {offset} (expected {received}).");
                if (received + data.Length > expectedSize)
                    throw new LanSecurityException("Received ISO bytes exceed declared payload size.");

                if (!data.IsEmpty)
                {
                    await fs.WriteAsync(data, ct).ConfigureAwait(false);
                    hasher.AppendData(data.Span);
                    received += data.Length;

                    int pct = expectedSize > 0 ? (int)Math.Clamp(received * 100L / expectedSize, 0, 100) : 100;
                    if (pct != lastPct && (pct % 5 == 0 || pct == 100))
                    {
                        lastPct = pct;
                        RaiseIncoming(request, remotePeerId, remotePeerName, opTitle, LanPeerOpState.Transferring, pct,
                            $"Receiving ISO... {pct}%");
                    }
                }
            }

            await fs.FlushAsync(ct).ConfigureAwait(false);
        }

        string actualHash = Convert.ToHexString(hasher.GetHashAndReset());
        if (!LanSecurity.FingerprintsEqual(actualHash, expectedHash))
        {
            throw new LanSecurityException("ISO integrity check failed: SHA-256 digest mismatch.");
        }

        DiagnosticLogger.Info("LAN", $"Received & verified staged ISO ({received:N0} bytes, SHA-256 OK) for operation {request.OperationId}.");
    }

    private static async Task StreamOutputToCoordinatorAsync(
        SslStream ssl,
        SemaphoreSlim writeLock,
        string operationId,
        string filePath,
        string driveLabel,
        CancellationToken ct)
    {
        var fi = new FileInfo(filePath);
        long totalBytes = fi.Length;
        long sent = 0;
        byte[] buffer = new byte[LanConstants.FileChunkSizeBytes];
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        await using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length, useAsync: true))
        {
            int read;
            while ((read = await fs.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
                await writeLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await LanProtocol.WriteRawFrameAsync(ssl, LanMessageType.FileChunk, buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
                finally
                {
                    writeLock.Release();
                }

                sent += read;
                if (totalBytes > 0 && (sent == totalBytes || (sent / buffer.Length) % 16 == 0))
                {
                    int pct = Math.Clamp((int)(sent * 100L / totalBytes), 0, 99);
                    var prog = new LanOperationProgressPayload(
                        operationId,
                        LanPeerOpState.Transferring,
                        pct,
                        0,
                        0,
                        $"Sending '{fi.Name}' back to coordinator... {pct}%",
                        driveLabel);
                    await SendFrameSerializedAsync(ssl, writeLock, LanMessageType.OperationProgress, prog, ct).ConfigureAwait(false);
                }
            }
        }

        string shaHex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        await SendFrameSerializedAsync(
            ssl,
            writeLock,
            LanMessageType.FileComplete,
            new LanFileCompletePayload(operationId, sent, shaHex, fi.Name),
            ct).ConfigureAwait(false);
    }

    private static async Task SendFrameSerializedAsync<T>(
        SslStream ssl,
        SemaphoreSlim writeLock,
        LanMessageType type,
        T payload,
        CancellationToken ct)
    {
        try
        {
            await writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await LanProtocol.WriteJsonFrameAsync(ssl, type, payload, ct).ConfigureAwait(false);
            }
            finally
            {
                writeLock.Release();
            }
        }
        catch
        {
            // Ignore write errors if client disconnected
        }
    }

    private void RaiseIncoming(
        LanOperationRequest req,
        string remotePeerId,
        string remotePeerName,
        string title,
        LanPeerOpState state,
        int percent,
        string message,
        string? error = null)
    {
        IncomingOperationUpdated?.Invoke(this, new LanIncomingOperationEvent(
            req.OperationId,
            remotePeerId,
            remotePeerName,
            req.OperationType,
            title,
            state,
            percent,
            message,
            error));
    }

    private static bool HasSufficientFreeSpace(string directory, long requiredBytes)
    {
        try
        {
            Directory.CreateDirectory(directory);
            string? root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrWhiteSpace(root)) return true;
            var di = new DriveInfo(root);
            // Leave at least 100 MB safety headroom
            return di.AvailableFreeSpace > requiredBytes + (100L * 1024 * 1024);
        }
        catch
        {
            return true;
        }
    }

    private static void CleanupStagingFile(string? stagedPath)
    {
        if (string.IsNullOrWhiteSpace(stagedPath)) return;
        try
        {
            if (File.Exists(stagedPath)) File.Delete(stagedPath);
            string? dir = Path.GetDirectoryName(stagedPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _connectionSlots.Dispose();
        _activeOpGate.Dispose();
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
