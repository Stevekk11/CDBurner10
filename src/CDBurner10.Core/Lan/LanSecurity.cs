using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CDBurner10.Core.Lan;

public static partial class LanSecurity
{
    public const int MinPassphraseLength = 8;
    private const int Pbkdf2Iterations = 210_000;
    private const int KeyLengthBytes = 32;
    private const string DpapiPrefix = "dpapi:";
    private const string FallbackPrefix = "plain:";
    private static readonly byte[] KeyDerivationSalt = Encoding.UTF8.GetBytes("CDBurner10.LanClusterKey.v1");
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("CDBurner10.LanSecret.v1");
    private const string PairingAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // 32 unambiguous chars (5 bits each)

    [GeneratedRegex("^[0-9a-fA-F]{16,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex OperationIdRegex();

    [GeneratedRegex("^\\.[a-zA-Z0-9]{1,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeExtensionRegex();

    /// <summary>
    /// Generates a high-entropy 120-bit pairing code formatted in 6 readable 4-character groups.
    /// </summary>
    public static string GeneratePairingCode()
    {
        Span<byte> random = stackalloc byte[24];
        RandomNumberGenerator.Fill(random);
        var chars = new char[24 + 5];
        int outIdx = 0;
        for (int i = 0; i < 24; i++)
        {
            if (i > 0 && i % 4 == 0)
                chars[outIdx++] = '-';
            chars[outIdx++] = PairingAlphabet[random[i] & 0x1F];
        }
        CryptographicOperations.ZeroMemory(random);
        return new string(chars);
    }

    public static byte[] DeriveClusterKey(string passphrase)
    {
        if (string.IsNullOrWhiteSpace(passphrase))
            throw new ArgumentException("Cluster passphrase must not be empty.", nameof(passphrase));

        string normalized = passphrase.Trim();
        if (normalized.Length < MinPassphraseLength)
            throw new ArgumentException($"Cluster passphrase must be at least {MinPassphraseLength} characters long.", nameof(passphrase));

        byte[] passBytes = Encoding.UTF8.GetBytes(normalized);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(
                passBytes,
                KeyDerivationSalt,
                Pbkdf2Iterations,
                HashAlgorithmName.SHA256,
                KeyLengthBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passBytes);
        }
    }

    public static byte[] ComputeAuthProof(
        ReadOnlySpan<byte> clusterKey,
        string role,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> clientNonce,
        string clientPeerId,
        string serverPeerId,
        string clientCertFingerprint,
        string serverCertFingerprint)
    {
        if (clusterKey.Length != KeyLengthBytes)
            throw new ArgumentException("Cluster key must be 32 bytes.", nameof(clusterKey));
        if (serverNonce.Length != 32 || clientNonce.Length != 32)
            throw new ArgumentException("Auth nonces must be 32 bytes.");

        // Bind role, nonces, peer IDs, AND both TLS certificate fingerprints (channel binding against MITM).
        using var ms = new MemoryStream(256);
        WriteLengthPrefixed(ms, "CDB10-LAN-AUTH-v1");
        WriteLengthPrefixed(ms, role);
        WriteLengthPrefixed(ms, serverNonce);
        WriteLengthPrefixed(ms, clientNonce);
        WriteLengthPrefixed(ms, clientPeerId);
        WriteLengthPrefixed(ms, serverPeerId);
        WriteLengthPrefixed(ms, NormalizeFingerprint(clientCertFingerprint));
        WriteLengthPrefixed(ms, NormalizeFingerprint(serverCertFingerprint));

        return HMACSHA256.HashData(clusterKey, ms.GetBuffer().AsSpan(0, (int)ms.Length));
    }

    public static bool VerifyAuthProof(
        ReadOnlySpan<byte> clusterKey,
        string role,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> clientNonce,
        string clientPeerId,
        string serverPeerId,
        string clientCertFingerprint,
        string serverCertFingerprint,
        ReadOnlySpan<byte> providedProof)
    {
        if (providedProof.Length != 32)
            return false;

        byte[] expected = ComputeAuthProof(
            clusterKey,
            role,
            serverNonce,
            clientNonce,
            clientPeerId,
            serverPeerId,
            clientCertFingerprint,
            serverCertFingerprint);
        try
        {
            return CryptographicOperations.FixedTimeEquals(expected, providedProof);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expected);
        }
    }

    public static string ComputeDiscoveryTag(
        ReadOnlySpan<byte> clusterKey,
        string peerId,
        int tcpPort,
        string certFingerprint,
        long unixTimestampSeconds,
        string nonce)
    {
        using var ms = new MemoryStream(128);
        WriteLengthPrefixed(ms, "CDB10-LAN-DISC-v1");
        WriteLengthPrefixed(ms, peerId);
        WriteLengthPrefixed(ms, tcpPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        WriteLengthPrefixed(ms, NormalizeFingerprint(certFingerprint));
        WriteLengthPrefixed(ms, unixTimestampSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        WriteLengthPrefixed(ms, nonce);

        byte[] mac = HMACSHA256.HashData(clusterKey, ms.GetBuffer().AsSpan(0, (int)ms.Length));
        return Convert.ToHexString(mac);
    }

    public static bool VerifyDiscoveryTag(
        ReadOnlySpan<byte> clusterKey,
        string peerId,
        int tcpPort,
        string certFingerprint,
        long unixTimestampSeconds,
        string nonce,
        string? providedTagHex)
    {
        if (string.IsNullOrWhiteSpace(providedTagHex) || providedTagHex.Length != 64)
            return false;

        byte[] provided;
        try
        {
            provided = Convert.FromHexString(providedTagHex);
        }
        catch (FormatException)
        {
            return false;
        }

        string expectedHex = ComputeDiscoveryTag(clusterKey, peerId, tcpPort, certFingerprint, unixTimestampSeconds, nonce);
        byte[] expected = Convert.FromHexString(expectedHex);
        return CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    public static string GetCertFingerprint(X509Certificate2 cert)
    {
        return cert.GetCertHashString(HashAlgorithmName.SHA256).ToUpperInvariant();
    }

    public static string NormalizeFingerprint(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
            return string.Empty;
        return fingerprint.Replace(":", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal)
            .Trim()
            .ToUpperInvariant();
    }

    public static string FormatShortFingerprint(string? fingerprint)
    {
        string norm = NormalizeFingerprint(fingerprint);
        if (norm.Length < 16)
            return string.IsNullOrEmpty(norm) ? "—" : norm;

        // First 16 hex chars (64 bits) formatted as XXXX:XXXX:XXXX:XXXX for quick visual verification
        return $"{norm[0..4]}:{norm[4..8]}:{norm[8..12]}:{norm[12..16]}";
    }

    public static string FormatFullFingerprint(string? fingerprint)
    {
        string norm = NormalizeFingerprint(fingerprint);
        if (norm.Length == 0) return "—";
        var sb = new StringBuilder(norm.Length + norm.Length / 4);
        for (int i = 0; i < norm.Length; i++)
        {
            if (i > 0 && i % 4 == 0) sb.Append(':');
            sb.Append(norm[i]);
        }
        return sb.ToString();
    }

    public static bool FingerprintsEqual(string? left, string? right)
    {
        string a = NormalizeFingerprint(left);
        string b = NormalizeFingerprint(right);
        if (a.Length == 0 || a.Length != b.Length)
            return false;

        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));
    }

    /// <summary>
    /// Validates that an IP address belongs to a private LAN, link-local, or loopback subnet (rejecting public WAN IPs).
    /// </summary>
    public static bool IsPrivateOrLoopbackAddress(IPAddress? address)
    {
        if (address is null)
            return false;

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address))
            return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (!address.TryWriteBytes(b, out int written) || written != 4)
                return false;

            // 10.0.0.0/8
            if (b[0] == 10) return true;
            // 172.16.0.0/12
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            // 192.168.0.0/16
            if (b[0] == 192 && b[1] == 168) return true;
            // 169.254.0.0/16 (link-local APIPA)
            if (b[0] == 169 && b[1] == 254) return true;
            // 127.0.0.0/8 (loopback)
            if (b[0] == 127) return true;

            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal)
                return true;

            Span<byte> b = stackalloc byte[16];
            if (!address.TryWriteBytes(b, out int written) || written != 16)
                return false;

            // fc00::/7 (Unique Local Addresses - RFC 4193)
            if ((b[0] & 0xFE) == 0xFC)
                return true;

            return false;
        }

        return false;
    }

    /// <summary>
    /// Creates a sandboxed staging file path strictly contained inside <paramref name="baseStagingDirectory"/>.
    /// Rejects any invalid operation ID or path traversal attempt.
    /// </summary>
    public static string CreateSafeStagingFilePath(string baseStagingDirectory, string operationId, string extension = ".iso")
    {
        if (string.IsNullOrWhiteSpace(baseStagingDirectory))
            throw new ArgumentException("Staging directory must not be empty.", nameof(baseStagingDirectory));
        if (string.IsNullOrWhiteSpace(operationId) || !OperationIdRegex().IsMatch(operationId))
            throw new LanSecurityException("Invalid operation identifier.");
        if (string.IsNullOrWhiteSpace(extension) || !SafeExtensionRegex().IsMatch(extension))
            throw new LanSecurityException("Invalid staging file extension.");

        string fullBase = Path.GetFullPath(baseStagingDirectory);
        string opDir = Path.GetFullPath(Path.Combine(fullBase, operationId));
        string candidate = Path.GetFullPath(Path.Combine(opDir, $"payload{extension.ToLowerInvariant()}"));

        string baseWithSep = fullBase.EndsWith(Path.DirectorySeparatorChar)
            ? fullBase
            : fullBase + Path.DirectorySeparatorChar;

        if (!opDir.StartsWith(baseWithSep, StringComparison.OrdinalIgnoreCase) ||
            !candidate.StartsWith(baseWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new LanSecurityException("Path traversal detected while resolving staging path.");
        }

        return candidate;
    }

    /// <summary>
    /// Creates a sandboxed output file path strictly inside <paramref name="baseOutputDirectory"/> for remote CopyDiscToImage / DvdToMp4 operations.
    /// Remote peers can only supply an optional alphanumeric label prefix; all path traversal characters are stripped and verified.
    /// </summary>
    public static string CreateSafeCopyOutputPath(
        string baseOutputDirectory,
        string operationId,
        string? desiredPrefix,
        string? discLabel = null,
        string extension = ".iso")
    {
        if (string.IsNullOrWhiteSpace(baseOutputDirectory))
            throw new ArgumentException("Output directory must not be empty.", nameof(baseOutputDirectory));
        if (string.IsNullOrWhiteSpace(operationId) || !OperationIdRegex().IsMatch(operationId))
            throw new LanSecurityException("Invalid operation identifier.");
        if (string.IsNullOrWhiteSpace(extension) || !SafeExtensionRegex().IsMatch(extension))
            throw new LanSecurityException("Invalid output file extension.");

        string rawName = !string.IsNullOrWhiteSpace(desiredPrefix)
            ? desiredPrefix
            : (!string.IsNullOrWhiteSpace(discLabel) ? discLabel : "DiscCopy");

        // Strictly allow only safe filename characters (letters, digits, dash, underscore)
        var safeChars = rawName.Trim()
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_')
            .Take(40)
            .ToArray();
        string safePrefix = new string(safeChars).Trim('_');
        if (string.IsNullOrWhiteSpace(safePrefix))
            safePrefix = "DiscCopy";

        string shortOp = operationId.Length > 8 ? operationId[..8] : operationId;
        string fileName = $"{safePrefix}_{DateTime.Now:yyyyMMdd_HHmmss}_{shortOp}{extension.ToLowerInvariant()}";

        string fullBase = Path.GetFullPath(baseOutputDirectory);
        string candidate = Path.GetFullPath(Path.Combine(fullBase, fileName));
        string baseWithSep = fullBase.EndsWith(Path.DirectorySeparatorChar)
            ? fullBase
            : fullBase + Path.DirectorySeparatorChar;

        if (!candidate.StartsWith(baseWithSep, StringComparison.OrdinalIgnoreCase))
            throw new LanSecurityException("Path traversal detected while resolving copy output path.");

        return candidate;
    }

    private static readonly HashSet<string> AllowedFfmpegPresets = new(StringComparer.OrdinalIgnoreCase)
    {
        "ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow"
    };

    /// <summary>
    /// Strictly allowlists x264/ffmpeg encoder presets from remote peers to prevent argument injection.
    /// </summary>
    public static string SanitizeFileToken(string? raw, string fallback = "Item")
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var safeChars = raw.Trim()
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or ' ' ? c : '_')
            .Take(60)
            .ToArray();
        string cleaned = new string(safeChars).Trim('_', ' ', '.');
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    public static string SanitizeFfmpegPreset(string? preset)
    {
        if (!string.IsNullOrWhiteSpace(preset) && AllowedFfmpegPresets.Contains(preset.Trim()))
            return preset.Trim().ToLowerInvariant();
        return "medium";
    }

    public static async Task<string> ComputeFileSha256HexAsync(string filePath, CancellationToken ct = default)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 128 * 1024,
            useAsync: true);

        byte[] hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    public static string ProtectString(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
            return string.Empty;

        byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                byte[] encrypted = ProtectBytesWindows(plainBytes);
                return DpapiPrefix + Convert.ToBase64String(encrypted);
            }

            return FallbackPrefix + Convert.ToBase64String(plainBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public static string UnprotectString(string? protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue))
            return string.Empty;

        try
        {
            if (protectedValue.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            {
                if (!OperatingSystem.IsWindows())
                    return string.Empty;

                byte[] cipher = Convert.FromBase64String(protectedValue[DpapiPrefix.Length..]);
                byte[] plain = UnprotectBytesWindows(cipher);
                try
                {
                    return Encoding.UTF8.GetString(plain);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plain);
                }
            }

            if (protectedValue.StartsWith(FallbackPrefix, StringComparison.Ordinal))
            {
                byte[] plain = Convert.FromBase64String(protectedValue[FallbackPrefix.Length..]);
                try
                {
                    return Encoding.UTF8.GetString(plain);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plain);
                }
            }
        }
        catch
        {
            // Corrupted or different-user secret cannot be decrypted
        }

        return string.Empty;
    }

    internal static byte[] ProtectBytes(byte[] plaintext)
    {
        if (OperatingSystem.IsWindows())
            return ProtectBytesWindows(plaintext);

        return (byte[])plaintext.Clone();
    }

    internal static byte[] UnprotectBytes(byte[] protectedBytes)
    {
        if (OperatingSystem.IsWindows())
            return UnprotectBytesWindows(protectedBytes);

        return (byte[])protectedBytes.Clone();
    }

    private static void WriteLengthPrefixed(Stream s, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteLengthPrefixed(s, bytes);
    }

    private static void WriteLengthPrefixed(Stream s, ReadOnlySpan<byte> bytes)
    {
        Span<byte> len = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, bytes.Length);
        s.Write(len);
        s.Write(bytes);
    }

    #region Windows DPAPI Interop (Zero External Dependencies)

    private const uint CryptProtectUiForbidden = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[] ProtectBytesWindows(byte[] plaintext)
    {
        var inHandle = GCHandle.Alloc(plaintext, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(DpapiEntropy, GCHandleType.Pinned);
        var dataOut = default(DataBlob);
        try
        {
            var dataIn = new DataBlob { cbData = plaintext.Length, pbData = inHandle.AddrOfPinnedObject() };
            var entropy = new DataBlob { cbData = DpapiEntropy.Length, pbData = entropyHandle.AddrOfPinnedObject() };

            if (!CryptProtectData(ref dataIn, "CDBurner10 LAN Secret", ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out dataOut))
            {
                throw new CryptographicException($"CryptProtectData failed (Win32 error {Marshal.GetLastWin32Error()}).");
            }

            var result = new byte[dataOut.cbData];
            Marshal.Copy(dataOut.pbData, result, 0, dataOut.cbData);
            return result;
        }
        finally
        {
            if (dataOut.pbData != IntPtr.Zero)
                LocalFree(dataOut.pbData);
            inHandle.Free();
            entropyHandle.Free();
        }
    }

    private static byte[] UnprotectBytesWindows(byte[] ciphertext)
    {
        var inHandle = GCHandle.Alloc(ciphertext, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(DpapiEntropy, GCHandleType.Pinned);
        var dataOut = default(DataBlob);
        try
        {
            var dataIn = new DataBlob { cbData = ciphertext.Length, pbData = inHandle.AddrOfPinnedObject() };
            var entropy = new DataBlob { cbData = DpapiEntropy.Length, pbData = entropyHandle.AddrOfPinnedObject() };

            if (!CryptUnprotectData(ref dataIn, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out dataOut))
            {
                throw new CryptographicException($"CryptUnprotectData failed (Win32 error {Marshal.GetLastWin32Error()}).");
            }

            var result = new byte[dataOut.cbData];
            Marshal.Copy(dataOut.pbData, result, 0, dataOut.cbData);
            return result;
        }
        finally
        {
            if (dataOut.pbData != IntPtr.Zero)
                LocalFree(dataOut.pbData);
            inHandle.Free();
            entropyHandle.Free();
        }
    }

    #endregion
}

/// <summary>
/// Manages persistent per-installation LAN identity (PeerId + ECDSA P-256 self-signed TLS certificate).
/// </summary>
public sealed class LanIdentityManager : IDisposable
{
    private sealed record PersistedIdentity(
        string PeerId,
        string ProtectedPfxBase64,
        string ProtectedPfxPassword);

    private readonly string _identityFilePath;
    private readonly object _lock = new();
    private X509Certificate2? _certificate;
    private string _peerId = string.Empty;
    private string _fingerprint = string.Empty;

    public LanIdentityManager(string storageDirectory)
    {
        Directory.CreateDirectory(storageDirectory);
        _identityFilePath = Path.Combine(storageDirectory, "lan_identity.json");
        LoadOrCreate();
    }

    public string PeerId
    {
        get { lock (_lock) return _peerId; }
    }

    public string CertFingerprint
    {
        get { lock (_lock) return _fingerprint; }
    }

    public X509Certificate2 Certificate
    {
        get
        {
            lock (_lock)
                return _certificate ?? throw new ObjectDisposedException(nameof(LanIdentityManager));
        }
    }

    public void RegenerateIdentity()
    {
        lock (_lock)
        {
            _certificate?.Dispose();
            CreateAndPersist(Guid.NewGuid().ToString("N"));
        }
    }

    private void LoadOrCreate()
    {
        lock (_lock)
        {
            if (File.Exists(_identityFilePath))
            {
                try
                {
                    string json = File.ReadAllText(_identityFilePath);
                    var persisted = JsonSerializer.Deserialize<PersistedIdentity>(json);
                    if (persisted is not null &&
                        !string.IsNullOrWhiteSpace(persisted.PeerId) &&
                        !string.IsNullOrWhiteSpace(persisted.ProtectedPfxBase64))
                    {
                        byte[] protectedPfx = Convert.FromBase64String(persisted.ProtectedPfxBase64);
                        byte[] pfxBytes = LanSecurity.UnprotectBytes(protectedPfx);
                        string pfxPassword = LanSecurity.UnprotectString(persisted.ProtectedPfxPassword);
                        try
                        {
                            var flags = OperatingSystem.IsWindows()
                                ? X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable
                                : X509KeyStorageFlags.Exportable;

                            var cert = X509CertificateLoader.LoadPkcs12(pfxBytes, pfxPassword, flags);
                            if (cert.HasPrivateKey && cert.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(30))
                            {
                                _peerId = persisted.PeerId;
                                _certificate = cert;
                                _fingerprint = LanSecurity.GetCertFingerprint(cert);
                                return;
                            }
                            cert.Dispose();
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(pfxBytes);
                        }
                    }
                }
                catch
                {
                    // Corrupted or expired identity file: regenerate cleanly
                }
            }

            CreateAndPersist(Guid.NewGuid().ToString("N"));
        }
    }

    private void CreateAndPersist(string peerId)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var subject = new X500DistinguishedName($"CN=CDBurner10-{peerId}");
        var req = new CertificateRequest(subject, ecdsa, HashAlgorithmName.SHA256);

        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection
            {
                new Oid("1.3.6.1.5.5.7.3.1"), // Server Authentication
                new Oid("1.3.6.1.5.5.7.3.2")  // Client Authentication
            },
            critical: false));

        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName("localhost");
        string machine = Environment.MachineName;
        if (!string.IsNullOrWhiteSpace(machine) && machine.All(c => char.IsLetterOrDigit(c) || c is '-' or '.'))
        {
            sanBuilder.AddDnsName(machine);
        }
        req.CertificateExtensions.Add(sanBuilder.Build());

        var now = DateTimeOffset.UtcNow;
        using var ephemeralCert = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(5));

        string pfxPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        byte[] pfxBytes = ephemeralCert.Export(X509ContentType.Pkcs12, pfxPassword);
        try
        {
            var flags = OperatingSystem.IsWindows()
                ? X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable
                : X509KeyStorageFlags.Exportable;

            // Round-trip via PKCS#12 so Windows SChannel can access the private key reliably
            var loadedCert = X509CertificateLoader.LoadPkcs12(pfxBytes, pfxPassword, flags);

            byte[] protectedPfx = LanSecurity.ProtectBytes(pfxBytes);
            var persisted = new PersistedIdentity(
                peerId,
                Convert.ToBase64String(protectedPfx),
                LanSecurity.ProtectString(pfxPassword));

            string json = JsonSerializer.Serialize(persisted, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_identityFilePath, json);

            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(_identityFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch { }
            }

            _peerId = peerId;
            _certificate = loadedCert;
            _fingerprint = LanSecurity.GetCertFingerprint(loadedCert);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfxBytes);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _certificate?.Dispose();
            _certificate = null;
        }
    }
}

/// <summary>
/// Per-IP brute-force protection for LAN authentication handshakes.
/// </summary>
public sealed class LanAuthRateLimiter
{
    private sealed class AttemptRecord
    {
        public int FailureCount;
        public DateTime WindowStartUtc;
        public DateTime BlockedUntilUtc;
        public int LockoutEscalation;
    }

    private const int MaxTrackedIps = 1024;
    private readonly int _maxFailures;
    private readonly TimeSpan _window;
    private readonly TimeSpan _baseLockout;
    private readonly ConcurrentDictionary<string, AttemptRecord> _records = new(StringComparer.Ordinal);

    public LanAuthRateLimiter(
        int maxFailures = 5,
        TimeSpan? window = null,
        TimeSpan? baseLockout = null)
    {
        _maxFailures = Math.Max(1, maxFailures);
        _window = window ?? TimeSpan.FromMinutes(5);
        _baseLockout = baseLockout ?? TimeSpan.FromMinutes(2);
    }

    public bool IsBlocked(IPAddress remoteAddress, out TimeSpan retryAfter)
    {
        string key = NormalizeKey(remoteAddress);
        if (_records.TryGetValue(key, out var rec))
        {
            lock (rec)
            {
                var now = DateTime.UtcNow;
                if (rec.BlockedUntilUtc > now)
                {
                    retryAfter = rec.BlockedUntilUtc - now;
                    return true;
                }
            }
        }

        retryAfter = TimeSpan.Zero;
        return false;
    }

    public void RecordFailure(IPAddress remoteAddress)
    {
        if (_records.Count >= MaxTrackedIps)
            PruneOldEntries();

        string key = NormalizeKey(remoteAddress);
        var rec = _records.GetOrAdd(key, _ => new AttemptRecord { WindowStartUtc = DateTime.UtcNow });
        lock (rec)
        {
            var now = DateTime.UtcNow;
            if (now - rec.WindowStartUtc > _window)
            {
                rec.WindowStartUtc = now;
                rec.FailureCount = 0;
            }

            rec.FailureCount++;
            if (rec.FailureCount >= _maxFailures)
            {
                rec.LockoutEscalation = Math.Min(rec.LockoutEscalation + 1, 4);
                var lockout = TimeSpan.FromTicks(_baseLockout.Ticks * (1L << (rec.LockoutEscalation - 1)));
                if (lockout > TimeSpan.FromMinutes(15))
                    lockout = TimeSpan.FromMinutes(15);
                rec.BlockedUntilUtc = now + lockout;
                rec.FailureCount = 0;
            }
        }
    }

    public void RecordSuccess(IPAddress remoteAddress)
    {
        _records.TryRemove(NormalizeKey(remoteAddress), out _);
    }

    private void PruneOldEntries()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _records)
        {
            bool stale;
            lock (kv.Value)
            {
                stale = kv.Value.BlockedUntilUtc <= now && (now - kv.Value.WindowStartUtc) > _window;
            }
            if (stale)
                _records.TryRemove(kv.Key, out _);
        }
    }

    private static string NormalizeKey(IPAddress ip) =>
        (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
}
