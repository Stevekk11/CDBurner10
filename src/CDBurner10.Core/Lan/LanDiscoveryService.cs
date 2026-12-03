using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using CDBurner10.Core.Utilities;

namespace CDBurner10.Core.Lan;

public sealed record LanDiscoveryOptions(
    string LocalPeerId,
    string DisplayName,
    string AppVersion,
    int DiscoveryPort,
    int TcpPort,
    string CertFingerprint,
    bool AcceptsRemoteOperations,
    bool RestrictToPrivateSubnets = true,
    byte[]? ClusterKey = null,
    bool EnableLoopbackMulticast = false);

/// <summary>
/// Discovers other CDBurner10 instances on the same LAN using UDP multicast + broadcast fallback.
/// Only broadcasts minimal non-sensitive metadata; full drive status and operations occur strictly over authenticated TLS.
/// </summary>
public sealed class LanDiscoveryService : IDisposable
{
    private const int MaxDatagramBytes = 4096;
    private static readonly TimeSpan MaxTimestampSkew = TimeSpan.FromMinutes(5);

    private readonly object _lifecycleLock = new();
    private readonly ConcurrentDictionary<string, LanPeerInfo> _peers = new(StringComparer.OrdinalIgnoreCase);

    private LanDiscoveryOptions? _options;
    private UdpClient? _udpClient;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private Task? _beaconTask;
    private long _lastProbeReplyTicks;
    private bool _disposed;

    public bool IsRunning => _cts is not null && !_cts.IsCancellationRequested;

    public IReadOnlyList<LanPeerInfo> Peers => _peers.Values.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();

    public event EventHandler<LanPeerInfo>? PeerDiscoveredOrUpdated;
    public event EventHandler<string>? PeerExpired;

    public void Start(LanDiscoveryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopInternal();

            _options = options;
            _cts = new CancellationTokenSource();

            var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.ExclusiveAddressUse = false;
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, options.DiscoveryPort));
            udp.EnableBroadcast = true;
            udp.MulticastLoopback = options.EnableLoopbackMulticast;

            var mcastIp = IPAddress.Parse(LanConstants.MulticastGroupAddress);
            JoinMulticastOnLanInterfaces(udp, mcastIp, options.EnableLoopbackMulticast);

            _udpClient = udp;
            var ct = _cts.Token;
            _receiveTask = Task.Run(() => ReceiveLoopAsync(udp, ct), ct);
            _beaconTask = Task.Run(() => BeaconLoopAsync(ct), ct);

            DiagnosticLogger.Info("LAN", $"Discovery started on UDP port {options.DiscoveryPort} (multicast {LanConstants.MulticastGroupAddress}).");
        }
    }

    public void UpdateOptions(LanDiscoveryOptions options)
    {
        lock (_lifecycleLock)
        {
            if (_options is not null && _options.DiscoveryPort != options.DiscoveryPort && IsRunning)
            {
                Start(options);
                return;
            }
            _options = options;
        }
    }

    public async Task SendDiscoveryProbeAsync(CancellationToken ct = default)
    {
        await SendPacketAsync("DISCOVER", ct).ConfigureAwait(false);
        await SendPacketAsync("ANNOUNCE", ct).ConfigureAwait(false);
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            StopInternal();
        }
    }

    private void StopInternal()
    {
        var cts = _cts;
        _cts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        var udp = _udpClient;
        _udpClient = null;
        if (udp is not null)
        {
            try { udp.Close(); } catch { }
            try { udp.Dispose(); } catch { }
        }

        cts?.Dispose();
    }

    private static void JoinMulticastOnLanInterfaces(UdpClient udp, IPAddress multicastAddress, bool includeLoopback)
    {
        bool joinedAny = false;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (!includeLoopback && nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (!nic.SupportsMulticast) continue;

                var props = nic.GetIPProperties();
                foreach (var unicast in props.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    try
                    {
                        udp.JoinMulticastGroup(multicastAddress, unicast.Address);
                        joinedAny = true;
                    }
                    catch
                    {
                        // Interface may not support multicast group join
                    }
                }
            }
        }
        catch
        {
            // Fall back to default interface join below
        }

        if (!joinedAny)
        {
            try
            {
                udp.JoinMulticastGroup(multicastAddress);
            }
            catch
            {
                // Broadcast fallback still works even if multicast is unavailable
            }
        }
    }

    private async Task BeaconLoopAsync(CancellationToken ct)
    {
        // Initial announce & probe immediately on startup
        try
        {
            await SendDiscoveryProbeAsync(ct).ConfigureAwait(false);
        }
        catch { }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(LanConstants.DiscoveryIntervalMs, ct).ConfigureAwait(false);
                await SendPacketAsync("ANNOUNCE", ct).ConfigureAwait(false);
                PruneExpiredPeers();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                DiagnosticLogger.Verbose("LAN", $"Discovery beacon tick error: {ex.Message}");
            }
        }
    }

    private async Task ReceiveLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                ProcessDatagram(result.Buffer, result.RemoteEndPoint);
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
                DiagnosticLogger.Verbose("LAN", $"Discovery receive error: {ex.Message}");
            }
        }
    }

    private void ProcessDatagram(byte[] buffer, IPEndPoint remoteEndPoint)
    {
        var opts = _options;
        if (opts is null || buffer.Length == 0 || buffer.Length > MaxDatagramBytes)
            return;

        if (opts.RestrictToPrivateSubnets && !LanSecurity.IsPrivateOrLoopbackAddress(remoteEndPoint.Address))
            return;

        LanDiscoveryPacket? packet;
        try
        {
            packet = JsonSerializer.Deserialize<LanDiscoveryPacket>(buffer, LanProtocol.JsonOptions);
        }
        catch
        {
            return;
        }

        if (packet is null || !ValidateDiscoveryPacket(packet, opts.LocalPeerId))
            return;

        string addr = (remoteEndPoint.Address.IsIPv4MappedToIPv6
            ? remoteEndPoint.Address.MapToIPv4()
            : remoteEndPoint.Address).ToString();

        string cleanName = SanitizeDisplayName(packet.DisplayName, addr);
        string cleanFp = LanSecurity.NormalizeFingerprint(packet.CertFingerprint);

        bool tagMatches = opts.ClusterKey is { Length: 32 } key &&
                          LanSecurity.VerifyDiscoveryTag(
                              key,
                              packet.PeerId,
                              packet.TcpPort,
                              cleanFp,
                              packet.TimestampUnixSeconds,
                              packet.Nonce,
                              packet.ClusterTagHex);

        var updated = _peers.AddOrUpdate(
            packet.PeerId,
            _ => new LanPeerInfo(
                packet.PeerId,
                cleanName,
                addr,
                packet.TcpPort,
                SanitizeVersion(packet.AppVersion),
                cleanFp,
                DateTime.UtcNow,
                IsManual: false,
                IsLocal: false,
                TrustState: tagMatches ? LanPeerTrustState.Unknown : LanPeerTrustState.Unknown),
            (_, existing) => existing with
            {
                DisplayName = cleanName,
                Address = addr,
                TcpPort = packet.TcpPort,
                AppVersion = SanitizeVersion(packet.AppVersion),
                CertFingerprint = cleanFp,
                LastSeenUtc = DateTime.UtcNow
            });

        PeerDiscoveredOrUpdated?.Invoke(this, updated);

        if (packet.Kind.Equals("DISCOVER", StringComparison.OrdinalIgnoreCase))
        {
            // Rate-limit probe responses to prevent UDP amplification
            long nowTicks = DateTime.UtcNow.Ticks;
            long prevTicks = Interlocked.Read(ref _lastProbeReplyTicks);
            if (nowTicks - prevTicks >= TimeSpan.TicksPerSecond &&
                Interlocked.CompareExchange(ref _lastProbeReplyTicks, nowTicks, prevTicks) == prevTicks)
            {
                _ = SendPacketAsync("ANNOUNCE", _cts?.Token ?? CancellationToken.None);
            }
        }
    }

    private async Task SendPacketAsync(string kind, CancellationToken ct)
    {
        var opts = _options;
        var udp = _udpClient;
        if (opts is null || udp is null)
            return;

        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        string? clusterTag = opts.ClusterKey is { Length: 32 } key
            ? LanSecurity.ComputeDiscoveryTag(key, opts.LocalPeerId, opts.TcpPort, opts.CertFingerprint, nowUnix, nonce)
            : null;

        var packet = new LanDiscoveryPacket(
            LanConstants.ProtocolVersion,
            kind,
            opts.LocalPeerId,
            SanitizeDisplayName(opts.DisplayName, Environment.MachineName),
            opts.AppVersion,
            opts.TcpPort,
            opts.CertFingerprint,
            opts.AcceptsRemoteOperations,
            nowUnix,
            nonce,
            clusterTag);

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(packet, LanProtocol.JsonOptions);
        if (payload.Length > MaxDatagramBytes)
            return;

        var mcastEndpoint = new IPEndPoint(IPAddress.Parse(LanConstants.MulticastGroupAddress), opts.DiscoveryPort);
        try
        {
            await udp.SendAsync(payload, mcastEndpoint, ct).ConfigureAwait(false);
        }
        catch { }

        if (!opts.EnableLoopbackMulticast)
        {
            // Best-effort subnet broadcast fallback in case switch drops multicast
            var bcastEndpoint = new IPEndPoint(IPAddress.Broadcast, opts.DiscoveryPort);
            try
            {
                await udp.SendAsync(payload, bcastEndpoint, ct).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private void PruneExpiredPeers()
    {
        var cutoff = DateTime.UtcNow.AddSeconds(-LanConstants.PeerExpirySeconds);
        foreach (var kv in _peers)
        {
            if (kv.Value.LastSeenUtc < cutoff && _peers.TryRemove(kv.Key, out _))
            {
                PeerExpired?.Invoke(this, kv.Key);
            }
        }
    }

    private static bool ValidateDiscoveryPacket(LanDiscoveryPacket packet, string localPeerId)
    {
        if (packet.ProtocolVersion != LanConstants.ProtocolVersion) return false;
        if (string.IsNullOrWhiteSpace(packet.PeerId) || packet.PeerId.Length > 64) return false;
        if (packet.PeerId.Equals(localPeerId, StringComparison.OrdinalIgnoreCase)) return false;
        if (packet.TcpPort is < 1024 or > 65535) return false;
        if (string.IsNullOrWhiteSpace(packet.Nonce) || packet.Nonce.Length > 64) return false;

        string fp = LanSecurity.NormalizeFingerprint(packet.CertFingerprint);
        if (fp.Length != 64 || !fp.All(Uri.IsHexDigit)) return false;

        var packetTime = DateTimeOffset.FromUnixTimeSeconds(packet.TimestampUnixSeconds);
        if ((DateTimeOffset.UtcNow - packetTime).Duration() > MaxTimestampSkew)
            return false;

        return true;
    }

    private static string SanitizeDisplayName(string? name, string fallback)
    {
        string raw = string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();
        var clean = new string(raw.Where(c => !char.IsControl(c)).Take(64).ToArray()).Trim();
        return string.IsNullOrEmpty(clean) ? "CDBurner10 Peer" : clean;
    }

    private static string SanitizeVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return "unknown";
        return new string(version.Trim().Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_').Take(24).ToArray());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
