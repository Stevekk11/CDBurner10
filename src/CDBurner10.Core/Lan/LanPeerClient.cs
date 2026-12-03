using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using CDBurner10.Core.Utilities;

namespace CDBurner10.Core.Lan;

public sealed record LanClientAuthContext(
    LanIdentityManager Identity,
    string LocalDisplayName,
    byte[] ClusterKey,
    bool RestrictToPrivateSubnets,
    Func<string, string?>? GetPinnedFingerprint = null);

public sealed record LanAuthenticatedPeerResult(
    string ServerPeerId,
    string ServerDisplayName,
    string ServerAppVersion,
    string ServerCertFingerprint);

/// <summary>
/// Secure TLS 1.3/1.2 client for authenticating with remote CDBurner10 LAN peers, querying drives,
/// streaming ISO payloads, and receiving live remote operation progress.
/// </summary>
public sealed class LanPeerClient
{
    public async Task<(LanPeerStatusSnapshot Snapshot, LanAuthenticatedPeerResult Auth)> QueryStatusAsync(
        LanPeerInfo peer,
        LanClientAuthContext authContext,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentNullException.ThrowIfNull(authContext);

        using var tcp = await ConnectTcpAsync(peer.Address, peer.TcpPort, authContext.RestrictToPrivateSubnets, ct)
            .ConfigureAwait(false);
        await using var ssl = await AuthenticateAsync(tcp, peer, authContext, ct).ConfigureAwait(false);

        var (stream, auth) = ssl;
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(LanConstants.ControlReadTimeoutMs);

        await LanProtocol.WriteEmptyFrameAsync(stream, LanMessageType.StatusRequest, reqCts.Token).ConfigureAwait(false);
        var frame = await LanProtocol.ReadFrameAsync(stream, LanConstants.MaxControlFrameBytes, reqCts.Token).ConfigureAwait(false);
        if (frame is null || frame.Value.Type != LanMessageType.StatusResponse)
            throw new IOException("Peer closed connection or returned unexpected response to status query.");

        var snapshot = LanProtocol.DeserializeJson<LanPeerStatusSnapshot>(frame.Value.Payload);
        return (snapshot, auth);
    }

    public async Task<LanAuthenticatedPeerResult> RunOperationAsync(
        LanPeerInfo peer,
        LanOperationRequest request,
        string? localIsoFilePath,
        LanClientAuthContext authContext,
        IProgress<LanOperationProgressEvent> progress,
        CancellationToken ct = default,
        string? pullOutputDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(authContext);
        ArgumentNullException.ThrowIfNull(progress);

        string driveLabel = string.IsNullOrWhiteSpace(request.TargetDriveLetter)
            ? "Default Writer"
            : $"{request.TargetDriveLetter}:";

        void Report(
            LanPeerOpState state,
            int pct,
            string msg,
            int bufferPct = 0,
            TimeSpan remaining = default,
            string? error = null,
            long bytesTransferred = 0,
            long totalBytes = 0)
        {
            progress.Report(new LanOperationProgressEvent(
                request.OperationId,
                peer.PeerId,
                peer.DisplayName,
                peer.Endpoint,
                driveLabel,
                state,
                Math.Clamp(pct, 0, 100),
                Math.Clamp(bufferPct, 0, 100),
                remaining,
                msg,
                error,
                bytesTransferred,
                totalBytes));
        }

        Report(LanPeerOpState.Connecting, 0, $"Connecting to {peer.Endpoint}...");
        using var tcp = await ConnectTcpAsync(peer.Address, peer.TcpPort, authContext.RestrictToPrivateSubnets, ct)
            .ConfigureAwait(false);

        Report(LanPeerOpState.Authenticating, 0, "Verifying TLS & cluster authentication...");
        await using var session = await AuthenticateAsync(tcp, peer, authContext, ct).ConfigureAwait(false);
        var ssl = session.Stream;
        var auth = session.Auth;

        Report(LanPeerOpState.Preparing, 0, "Requesting remote operation...");
        await LanProtocol.WriteJsonFrameAsync(ssl, LanMessageType.OperationStart, request, ct).ConfigureAwait(false);

        using (var ackCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            ackCts.CancelAfter(LanConstants.ControlReadTimeoutMs);
            var ackFrame = await LanProtocol.ReadFrameAsync(ssl, LanConstants.MaxControlFrameBytes, ackCts.Token)
                .ConfigureAwait(false);
            if (ackFrame is null || ackFrame.Value.Type != LanMessageType.OperationAck)
                throw new IOException("Peer did not acknowledge operation start.");

            var ack = LanProtocol.DeserializeJson<LanOperationAckPayload>(ackFrame.Value.Payload);
            if (!ack.Accepted)
                throw new InvalidOperationException(ack.RejectionReason ?? "Peer rejected operation request.");

            if (!string.IsNullOrWhiteSpace(ack.ResolvedDriveDisplayName))
                driveLabel = ack.ResolvedDriveDisplayName;
        }

        // Register immediate cancel forwarding over TLS
        using var cancelWriteLock = new SemaphoreSlim(1, 1);
        int cancelSent = 0;
        async Task SendRemoteCancelAsync()
        {
            if (Interlocked.Exchange(ref cancelSent, 1) != 0)
                return;

            try
            {
                await cancelWriteLock.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                try
                {
                    using var sendCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await LanProtocol.WriteJsonFrameAsync(
                        ssl,
                        LanMessageType.OperationCancel,
                        new LanOperationCancelPayload(request.OperationId, "Cancelled by controller"),
                        sendCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    cancelWriteLock.Release();
                }
            }
            catch
            {
                // Best-effort cancel message
            }
        }

        // Stream ISO payload over TLS if BurnIso
        if (request.OperationType == LanOperationType.BurnIso)
        {
            if (string.IsNullOrWhiteSpace(localIsoFilePath) || !File.Exists(localIsoFilePath))
                throw new FileNotFoundException("Local ISO file not found.", localIsoFilePath);

            try
            {
                await StreamIsoToPeerAsync(ssl, cancelWriteLock, localIsoFilePath, request, Report, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await SendRemoteCancelAsync().ConfigureAwait(false);
                Report(LanPeerOpState.Cancelled, 0, "Transfer cancelled.");
                throw;
            }
        }

        // Stream live progress (and optional pulled output file) until remote OperationFinished
        using var ctReg = ct.Register(() => _ = SendRemoteCancelAsync());
        int maxIncomingFrame = Math.Max(LanConstants.MaxControlFrameBytes, LanConstants.FileChunkSizeBytes + 4096);
        FileStream? pullStream = null;
        string? pullTempPath = null;
        string? pulledFinalName = null;
        int pulledFileCount = 0;
        IncrementalHash? pullHasher = null;
        long pullBytesReceived = 0;

        try
        {
            while (true)
            {
                LanFrame? frame;
                try
                {
                    frame = await LanProtocol.ReadFrameAsync(ssl, maxIncomingFrame, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ct.IsCancellationRequested)
                {
                    Report(LanPeerOpState.Cancelled, 0, "Operation cancelled.");
                    throw new OperationCanceledException("LAN operation cancelled.", ex, ct);
                }

                if (frame is null)
                {
                    if (ct.IsCancellationRequested)
                    {
                        Report(LanPeerOpState.Cancelled, 0, "Operation cancelled.");
                        throw new OperationCanceledException(ct);
                    }
                    throw new EndOfStreamException($"Lost connection to '{peer.DisplayName}' before operation finished.");
                }

                switch (frame.Value.Type)
                {
                    case LanMessageType.FileChunk:
                        if (!string.IsNullOrWhiteSpace(pullOutputDirectory))
                        {
                            if (pullStream is null)
                            {
                                Directory.CreateDirectory(pullOutputDirectory);
                                pullTempPath = Path.Combine(pullOutputDirectory, $"pull_{request.OperationId}_{Guid.NewGuid():N}.tmp");
                                pullStream = new FileStream(pullTempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                                pullHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                            }

                            var payload = frame.Value.Payload;
                            await pullStream.WriteAsync(payload, CancellationToken.None).ConfigureAwait(false);
                            pullHasher!.AppendData(payload);
                            pullBytesReceived += payload.Length;
                        }
                        break;

                    case LanMessageType.FileComplete:
                        if (pullStream is not null && pullTempPath is not null && pullHasher is not null && !string.IsNullOrWhiteSpace(pullOutputDirectory))
                        {
                            var complete = LanProtocol.DeserializeJson<LanFileCompletePayload>(frame.Value.Payload);
                            await pullStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                            await pullStream.DisposeAsync().ConfigureAwait(false);
                            pullStream = null;

                            string actualSha = Convert.ToHexString(pullHasher.GetHashAndReset()).ToLowerInvariant();
                            pullHasher.Dispose();
                            pullHasher = null;

                            if (!string.Equals(actualSha, complete.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException("Pulled file SHA-256 verification failed.");

                            string peerPrefix = LanSecurity.SanitizeFileToken(peer.DisplayName, "Peer");
                            string rawName = Path.GetFileName(string.IsNullOrWhiteSpace(complete.FileName) ? $"{request.OperationId}.bin" : complete.FileName);
                            string finalPath = Path.Combine(pullOutputDirectory, $"{peerPrefix}_{rawName}");
                            File.Move(pullTempPath, finalPath, overwrite: true);
                            pullTempPath = null;
                            pulledFinalName = Path.GetFileName(finalPath);
                            pulledFileCount++;
                        }
                        break;

                    case LanMessageType.OperationProgress:
                        var prog = LanProtocol.DeserializeJson<LanOperationProgressPayload>(frame.Value.Payload);
                        if (!string.IsNullOrWhiteSpace(prog.DriveDisplayName))
                            driveLabel = prog.DriveDisplayName;

                        Report(
                            prog.State,
                            prog.Percent,
                            string.IsNullOrWhiteSpace(prog.Message) ? $"{prog.State} ({prog.Percent}%)" : prog.Message,
                            prog.BufferPercent,
                            TimeSpan.FromSeconds(Math.Max(0, prog.TimeRemainingSeconds)));
                        break;

                    case LanMessageType.OperationFinished:
                        var fin = LanProtocol.DeserializeJson<LanOperationFinishedPayload>(frame.Value.Payload);
                        if (fin.FinalState == LanPeerOpState.Completed)
                        {
                            string doneMsg = pulledFileCount > 1
                                ? $"Saved {pulledFileCount} file(s) ({FileSizeFormatter.Format(pullBytesReceived)}) to this PC."
                                : !string.IsNullOrWhiteSpace(pulledFinalName)
                                    ? $"Saved '{pulledFinalName}' ({FileSizeFormatter.Format(pullBytesReceived)}) to this PC."
                                    : (string.IsNullOrWhiteSpace(fin.Message) ? "Completed successfully." : fin.Message);
                            Report(LanPeerOpState.Completed, 100, doneMsg);
                            return auth;
                        }
                        if (fin.FinalState == LanPeerOpState.Cancelled)
                        {
                            Report(LanPeerOpState.Cancelled, 0,
                                string.IsNullOrWhiteSpace(fin.Message) ? "Cancelled." : fin.Message);
                            throw new OperationCanceledException(fin.Message);
                        }

                        string errMsg = string.IsNullOrWhiteSpace(fin.ErrorMessage)
                            ? (string.IsNullOrWhiteSpace(fin.Message) ? "Remote operation failed." : fin.Message)
                            : fin.ErrorMessage;
                        Report(LanPeerOpState.Failed, 0, "Operation failed.", error: errMsg);
                        throw new InvalidOperationException(errMsg);

                    case LanMessageType.Pong:
                        break;

                    default:
                        throw new LanSecurityException($"Unexpected frame type {frame.Value.Type} received from peer.");
                }
            }
        }
        finally
        {
            if (pullStream is not null)
            {
                try { await pullStream.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            pullHasher?.Dispose();
            if (!string.IsNullOrWhiteSpace(pullTempPath))
            {
                try { if (File.Exists(pullTempPath)) File.Delete(pullTempPath); } catch { }
            }
        }
    }

    private static async Task StreamIsoToPeerAsync(
        SslStream ssl,
        SemaphoreSlim writeLock,
        string localIsoFilePath,
        LanOperationRequest request,
        Action<LanPeerOpState, int, string, int, TimeSpan, string?, long, long> report,
        CancellationToken ct)
    {
        long totalBytes = request.IsoPayloadSizeBytes;
        long sent = 0;
        int lastPct = -1;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        report(LanPeerOpState.Transferring, 0, "Transferring ISO image over TLS...", 0, TimeSpan.Zero, null, 0, totalBytes);

        byte[] buffer = new byte[LanConstants.FileChunkSizeBytes];
        await using var fs = new FileStream(
            localIsoFilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: LanConstants.FileChunkSizeBytes,
            useAsync: true);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = await fs.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
                break;

            await writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await LanProtocol.WriteFileChunkFrameAsync(ssl, sent, buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            finally
            {
                writeLock.Release();
            }

            sent += read;
            int pct = totalBytes > 0 ? (int)Math.Clamp(sent * 100L / totalBytes, 0, 100) : 100;
            if (pct != lastPct)
            {
                lastPct = pct;
                TimeSpan eta = TimeSpan.Zero;
                if (sent > 0 && sw.Elapsed.TotalSeconds >= 0.5)
                {
                    double bytesPerSec = sent / sw.Elapsed.TotalSeconds;
                    if (bytesPerSec > 0)
                        eta = TimeSpan.FromSeconds(Math.Max(0, (totalBytes - sent) / bytesPerSec));
                }

                report(
                    LanPeerOpState.Transferring,
                    pct,
                    $"Transferring ISO... {FileSizeFormatter.Format(sent)} / {FileSizeFormatter.Format(totalBytes)} ({pct}%)",
                    0,
                    eta,
                    null,
                    sent,
                    totalBytes);
            }
        }

        await writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ssl.FlushAsync(ct).ConfigureAwait(false);
            await LanProtocol.WriteJsonFrameAsync(
                ssl,
                LanMessageType.FileComplete,
                new LanFileCompletePayload(request.OperationId, sent, request.IsoPayloadSha256),
                ct).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }

        report(LanPeerOpState.Preparing, 0, "ISO verified on peer — preparing optical drive...", 0, TimeSpan.Zero, null, sent, totalBytes);
    }

    private static async Task<TcpClient> ConnectTcpAsync(
        string host,
        int port,
        bool restrictToPrivateSubnets,
        CancellationToken ct)
    {
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var parsed))
        {
            addresses = [parsed];
        }
        else
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            if (addresses.Length == 0)
                throw new SocketException((int)SocketError.HostNotFound);
        }

        IPAddress targetIp = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                             ?? addresses[0];

        if (restrictToPrivateSubnets && !LanSecurity.IsPrivateOrLoopbackAddress(targetIp))
        {
            throw new LanSecurityException($"Refusing to connect to non-LAN address '{targetIp}'. Disable 'Restrict to Private LAN Subnets' in LAN security settings only if intentional.");
        }

        var tcp = new TcpClient(targetIp.AddressFamily) { NoDelay = true };
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(LanConstants.HandshakeTimeoutMs);
            await tcp.ConnectAsync(targetIp, port, connectCts.Token).ConfigureAwait(false);
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private sealed class AuthenticatedSslSession(SslStream stream, LanAuthenticatedPeerResult auth) : IAsyncDisposable
    {
        public SslStream Stream { get; } = stream;
        public LanAuthenticatedPeerResult Auth { get; } = auth;

        public void Deconstruct(out SslStream stream, out LanAuthenticatedPeerResult auth)
        {
            stream = Stream;
            auth = Auth;
        }

        public ValueTask DisposeAsync() => Stream.DisposeAsync();
    }

    private static async Task<AuthenticatedSslSession> AuthenticateAsync(
        TcpClient tcp,
        LanPeerInfo peer,
        LanClientAuthContext ctx,
        CancellationToken ct)
    {
        if (ctx.ClusterKey is null || ctx.ClusterKey.Length != 32)
            throw new LanSecurityException("Cluster passphrase must be configured before connecting to LAN peers.");

        string? actualServerCertFp = null;

        var ssl = new SslStream(
            tcp.GetStream(),
            leaveInnerStreamOpen: false,
            userCertificateValidationCallback: (_, cert, _, _) =>
            {
                if (cert is null) return false;
                try
                {
                    using var x509 = new X509Certificate2(cert);
                    actualServerCertFp = LanSecurity.GetCertFingerprint(x509);
                    return !string.IsNullOrEmpty(actualServerCertFp);
                }
                catch
                {
                    return false;
                }
            });

        try
        {
            using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hsCts.CancelAfter(LanConstants.HandshakeTimeoutMs);

            var clientCerts = new X509Certificate2Collection { ctx.Identity.Certificate };
            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = peer.Address,
                    ClientCertificates = clientCerts,
                    EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                },
                hsCts.Token).ConfigureAwait(false);

            if (string.IsNullOrEmpty(actualServerCertFp))
                throw new LanSecurityException("Remote peer did not present a valid TLS certificate.");

            // Read Server AuthChallenge
            var challengeFrame = await LanProtocol.ReadFrameAsync(ssl, LanConstants.MaxControlFrameBytes, hsCts.Token)
                .ConfigureAwait(false);
            if (challengeFrame is null || challengeFrame.Value.Type != LanMessageType.AuthChallenge)
                throw new LanSecurityException("Remote peer failed to send authentication challenge.");

            var challenge = LanProtocol.DeserializeJson<LanAuthChallengePayload>(challengeFrame.Value.Payload);
            if (challenge.ProtocolVersion != LanConstants.ProtocolVersion)
                throw new LanSecurityException($"Protocol version mismatch (local v{LanConstants.ProtocolVersion}, remote v{challenge.ProtocolVersion}).");

            // Ensure challenge cert fingerprint matches actual TLS socket certificate
            if (!LanSecurity.FingerprintsEqual(challenge.ServerCertFingerprint, actualServerCertFp))
                throw new LanCertificateMismatchException(challenge.ServerPeerId, challenge.ServerCertFingerprint, actualServerCertFp);

            // Enforce pinned certificate fingerprint (TOFU / TrustedPeers)
            string? pinnedFp = ctx.GetPinnedFingerprint?.Invoke(challenge.ServerPeerId);
            if (!string.IsNullOrWhiteSpace(pinnedFp) && !LanSecurity.FingerprintsEqual(pinnedFp, actualServerCertFp))
                throw new LanCertificateMismatchException(challenge.ServerPeerId, pinnedFp, actualServerCertFp);

            // If discovery advertised a fingerprint for this peer, ensure TLS cert matches it too
            if (!string.IsNullOrWhiteSpace(peer.CertFingerprint) && !LanSecurity.FingerprintsEqual(peer.CertFingerprint, actualServerCertFp))
                throw new LanCertificateMismatchException(challenge.ServerPeerId, peer.CertFingerprint, actualServerCertFp);

            byte[] serverNonce = Convert.FromBase64String(challenge.ServerNonceBase64);
            if (serverNonce.Length != 32)
                throw new LanSecurityException("Invalid server nonce length.");

            byte[] clientNonce = RandomNumberGenerator.GetBytes(32);
            byte[] clientProof = LanSecurity.ComputeAuthProof(
                ctx.ClusterKey,
                "CLIENT",
                serverNonce,
                clientNonce,
                ctx.Identity.PeerId,
                challenge.ServerPeerId,
                ctx.Identity.CertFingerprint,
                actualServerCertFp);

            var response = new LanAuthResponsePayload(
                LanConstants.ProtocolVersion,
                ctx.Identity.PeerId,
                ctx.LocalDisplayName,
                ctx.Identity.CertFingerprint,
                Convert.ToBase64String(clientNonce),
                Convert.ToBase64String(clientProof));

            await LanProtocol.WriteJsonFrameAsync(ssl, LanMessageType.AuthResponse, response, hsCts.Token)
                .ConfigureAwait(false);

            var resultFrame = await LanProtocol.ReadFrameAsync(ssl, LanConstants.MaxControlFrameBytes, hsCts.Token)
                .ConfigureAwait(false);
            if (resultFrame is null || resultFrame.Value.Type != LanMessageType.AuthResult)
                throw new LanSecurityException("Remote peer did not return authentication result.");

            var authRes = LanProtocol.DeserializeJson<LanAuthResultPayload>(resultFrame.Value.Payload);
            if (!authRes.Accepted)
                throw new LanSecurityException(authRes.RejectionReason ?? "Authentication rejected by remote peer.");

            if (string.IsNullOrWhiteSpace(authRes.ServerProofBase64))
                throw new LanSecurityException("Remote peer omitted mutual authentication proof.");

            byte[] serverProof = Convert.FromBase64String(authRes.ServerProofBase64);
            bool serverVerified = LanSecurity.VerifyAuthProof(
                ctx.ClusterKey,
                "SERVER",
                serverNonce,
                clientNonce,
                ctx.Identity.PeerId,
                challenge.ServerPeerId,
                ctx.Identity.CertFingerprint,
                actualServerCertFp,
                serverProof);

            if (!serverVerified)
                throw new LanSecurityException("Mutual authentication failed: invalid server proof (possible impersonation/MITM).");

            return new AuthenticatedSslSession(
                ssl,
                new LanAuthenticatedPeerResult(
                    challenge.ServerPeerId,
                    challenge.ServerDisplayName,
                    challenge.ServerAppVersion,
                    actualServerCertFp));
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
