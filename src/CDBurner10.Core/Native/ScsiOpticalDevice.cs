using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Ripping;
using CDBurner10.Core.Settings;
using CDBurner10.Core.Utilities;
using Microsoft.Win32.SafeHandles;

namespace CDBurner10.Core.Native;

public enum RiplockState
{
    Unknown = 0,
    Active = 1,
    Unlocked = 2
}

/// <summary>
/// Thrown when an Audio CD SAO/DAO burn is rejected by the optical drive before any
/// Track 1 audio sectors are written (e.g. drive open, Mode Page 0x05, cue sheet, or
/// lead-in refusal), indicating the disc has not been written yet.
/// </summary>
public sealed class DaoPreWriteRejectedException : IOException
{
    public byte SenseKey { get; }
    public byte Asc { get; }
    public byte Ascq { get; }

    public DaoPreWriteRejectedException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }

    public DaoPreWriteRejectedException(string message, byte senseKey, byte asc, byte ascq, Exception? inner = null)
        : base(message, inner)
    {
        SenseKey = senseKey;
        Asc = asc;
        Ascq = ascq;
    }
}

/// <summary>
/// Pure-C# Win32 SPTI (IOCTL_SCSI_PASS_THROUGH_DIRECT) + Storage IOCTL interface for optical drives.
/// Works identically on x86, x64, and ARM64 Windows with zero external native DLLs.
/// Handles MMC-3/5 queries (drive capabilities, profiles, speeds, disc/session/track TOC,
/// DVD region &amp; CSS protection), tray control, linear sector grabbing, verification,
/// and Session-at-Once (SAO/DAO) Audio CD burning with CD-Text.
/// </summary>
internal static class ScsiOpticalDevice
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;

    private const uint IOCTL_SCSI_PASS_THROUGH_DIRECT = 0x0004D014;
    private const uint IOCTL_STORAGE_CHECK_VERIFY2 = 0x002D0800;
    private const uint IOCTL_STORAGE_MEDIA_REMOVAL = 0x002D4804;
    private const uint IOCTL_STORAGE_EJECT_MEDIA = 0x002D4808;
    private const uint IOCTL_STORAGE_LOAD_MEDIA = 0x002D480C;
    private const uint IOCTL_DISK_GET_LENGTH_INFO = 0x0007405C;
    private const uint IOCTL_CDROM_READ_TOC_EX = 0x00024054;
    private const uint IOCTL_CDROM_EXCLUSIVE_ACCESS = 0x0002C05C; // CTL_CODE(IOCTL_CDROM_BASE, 0x0017, METHOD_BUFFERED, FILE_READ_ACCESS | FILE_WRITE_ACCESS)
    private const uint FSCTL_LOCK_VOLUME = 0x00090018;            // CTL_CODE(FILE_DEVICE_FILE_SYSTEM, 6, METHOD_BUFFERED, FILE_ANY_ACCESS)
    private const uint FSCTL_UNLOCK_VOLUME = 0x0009001C;          // CTL_CODE(FILE_DEVICE_FILE_SYSTEM, 7, METHOD_BUFFERED, FILE_ANY_ACCESS)

    private const uint ExclusiveAccessLockDevice = 1;
    private const uint ExclusiveAccessUnlockDevice = 2;
    private const uint CdromNoMediaNotifications = 0x00000002;
    private const int CdromExclusiveCallerLength = 64;

    private const byte SCSI_IOCTL_DATA_OUT = 0;
    private const byte SCSI_IOCTL_DATA_IN = 1;
    private const byte SCSI_IOCTL_DATA_UNSPECIFIED = 2;

    public const int DataSectorSize = 2048;
    public const int AudioSectorSize = 2352;
    public const int SingleLayerDvdMaximumReadSpeedKBps = 12 * 1385; // 16,620 KB/s (12x DVD)
    private const long SingleLayerDvdMaxSectors = 2_300_000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SCSI_PASS_THROUGH_DIRECT
    {
        public ushort Length;
        public byte ScsiStatus;
        public byte PathId;
        public byte TargetId;
        public byte Lun;
        public byte CdbLength;
        public byte SenseInfoLength;
        public byte DataIn;
        public uint DataTransferLength;
        public uint TimeOutValue;
        public IntPtr DataBuffer;
        public uint SenseInfoOffset;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] Cdb;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SCSI_PASS_THROUGH_DIRECT_WITH_SENSE
    {
        public SCSI_PASS_THROUGH_DIRECT Sptd;
        public uint Filler;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] SenseBuf;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PREVENT_MEDIA_REMOVAL
    {
        [MarshalAs(UnmanagedType.U1)]
        public bool PreventMediaRemoval;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    private static string NormalizeDevicePath(string driveLetter)
    {
        char letter = char.ToUpperInvariant(driveLetter.Trim().TrimEnd(':', '\\')[0]);
        return $@"\\.\{letter}:";
    }

    public static SafeFileHandle OpenDrive(string driveLetter, bool writeAccess = true, bool requireWrite = false)
    {
        string path = NormalizeDevicePath(driveLetter);
        uint access = (writeAccess || requireWrite) ? (GENERIC_READ | GENERIC_WRITE) : GENERIC_READ;
        var handle = CreateFileW(path, access, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle.IsInvalid && writeAccess && !requireWrite)
        {
            handle.Dispose();
            handle = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        }
        return handle;
    }

    internal static (byte SenseKey, byte Asc, byte Ascq) ParseSenseKeyAscAscq(ReadOnlySpan<byte> sense)
    {
        if (sense.Length < 4)
            return (0, 0, 0);

        byte responseCode = (byte)(sense[0] & 0x7F);
        // Descriptor-format sense data (SPC-3+): response codes 0x72 (current) / 0x73 (deferred)
        if (responseCode is 0x72 or 0x73)
        {
            return ((byte)(sense[1] & 0x0F), sense[2], sense[3]);
        }

        // Fixed-format sense data: response codes 0x70 (current) / 0x71 (deferred)
        if ((responseCode is 0x70 or 0x71) && sense.Length >= 14)
        {
            return ((byte)(sense[2] & 0x0F), sense[12], sense[13]);
        }

        return (0, 0, 0);
    }

    internal static string FormatScsiFailure(byte sk, byte asc, byte ascq, byte scsiStatus, int win32Error)
    {
        if (win32Error != 0)
            return $"Win32 error {win32Error} (0x{win32Error:X})";
        if (sk != 0 || asc != 0 || ascq != 0)
            return $"Sense {sk:X2}/{asc:X2}/{ascq:X2}";
        if (scsiStatus != 0)
            return $"SCSI Status 0x{scsiStatus:X2} (no sense data)";
        return "Sense 00/00/00";
    }

    private static bool IsInProgressSense(byte senseKey, byte asc, byte ascq) =>
        senseKey == 0x02 && asc == 0x04 && ascq is 0x01 or 0x04 or 0x07 or 0x08;

    internal static bool IsRetryableWriteError(byte senseKey, byte asc, byte ascq, byte scsiStatus) =>
        scsiStatus is 0x08 or 0x28 || IsInProgressSense(senseKey, asc, ascq);

    public static bool SendScsiCommand(
        SafeFileHandle handle,
        byte[] cdb,
        byte[]? dataBuffer,
        byte dataDirection,
        uint timeoutSeconds,
        out byte senseKey,
        out byte asc,
        out byte ascq) =>
        SendScsiCommand(handle, cdb, dataBuffer, dataDirection, timeoutSeconds, out senseKey, out asc, out ascq, out _, out _, out _);

    public static bool SendScsiCommand(
        SafeFileHandle handle,
        byte[] cdb,
        byte[]? dataBuffer,
        byte dataDirection,
        uint timeoutSeconds,
        out byte senseKey,
        out byte asc,
        out byte ascq,
        out byte[] senseBytes) =>
        SendScsiCommand(handle, cdb, dataBuffer, dataDirection, timeoutSeconds, out senseKey, out asc, out ascq, out senseBytes, out _, out _);

    public static bool SendScsiCommand(
        SafeFileHandle handle,
        byte[] cdb,
        byte[]? dataBuffer,
        byte dataDirection,
        uint timeoutSeconds,
        out byte senseKey,
        out byte asc,
        out byte ascq,
        out byte[] senseBytes,
        out byte scsiStatus,
        out int win32Error)
    {
        senseKey = 0;
        asc = 0;
        ascq = 0;
        senseBytes = [];
        scsiStatus = 0;
        win32Error = 0;

        GCHandle pinnedData = default;
        try
        {
            IntPtr dataPtr = IntPtr.Zero;
            uint dataLen = 0;
            if (dataBuffer is not null && dataBuffer.Length > 0)
            {
                pinnedData = GCHandle.Alloc(dataBuffer, GCHandleType.Pinned);
                dataPtr = pinnedData.AddrOfPinnedObject();
                dataLen = (uint)dataBuffer.Length;
            }

            var req = new SCSI_PASS_THROUGH_DIRECT_WITH_SENSE
            {
                Sptd = new SCSI_PASS_THROUGH_DIRECT
                {
                    Length = (ushort)Marshal.SizeOf<SCSI_PASS_THROUGH_DIRECT>(),
                    CdbLength = (byte)Math.Min(16, cdb.Length),
                    SenseInfoLength = 32,
                    DataIn = dataDirection,
                    DataTransferLength = dataLen,
                    TimeOutValue = timeoutSeconds,
                    DataBuffer = dataPtr,
                    SenseInfoOffset = (uint)Marshal.OffsetOf<SCSI_PASS_THROUGH_DIRECT_WITH_SENSE>(nameof(SCSI_PASS_THROUGH_DIRECT_WITH_SENSE.SenseBuf)),
                    Cdb = new byte[16]
                },
                SenseBuf = new byte[32]
            };
            Array.Copy(cdb, req.Sptd.Cdb, req.Sptd.CdbLength);

            int structSize = Marshal.SizeOf<SCSI_PASS_THROUGH_DIRECT_WITH_SENSE>();
            IntPtr reqPtr = Marshal.AllocHGlobal(structSize);
            try
            {
                Marshal.StructureToPtr(req, reqPtr, false);
                bool ok = DeviceIoControl(
                    handle,
                    IOCTL_SCSI_PASS_THROUGH_DIRECT,
                    reqPtr,
                    (uint)structSize,
                    reqPtr,
                    (uint)structSize,
                    out _,
                    IntPtr.Zero);

                if (!ok)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                var resp = Marshal.PtrToStructure<SCSI_PASS_THROUGH_DIRECT_WITH_SENSE>(reqPtr);
                scsiStatus = resp.Sptd.ScsiStatus;
                if (scsiStatus != 0)
                {
                    senseBytes = resp.SenseBuf ?? [];
                    (senseKey, asc, ascq) = ParseSenseKeyAscAscq(senseBytes);
                    return false;
                }
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(reqPtr);
            }
        }
        finally
        {
            if (pinnedData.IsAllocated) pinnedData.Free();
        }
    }

    private static void SetTrayLock(SafeFileHandle handle, bool locked)
    {
        try
        {
            if (handle.IsInvalid) return;
            var pmr = new PREVENT_MEDIA_REMOVAL { PreventMediaRemoval = locked };
            int size = Marshal.SizeOf<PREVENT_MEDIA_REMOVAL>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(pmr, ptr, false);
                DeviceIoControl(handle, IOCTL_STORAGE_MEDIA_REMOVAL, ptr, (uint)size, IntPtr.Zero, 0, out _, IntPtr.Zero);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch { }
    }

    public static void SetTrayLock(string driveLetter, bool locked)
    {
        try
        {
            using var handle = OpenDrive(driveLetter, writeAccess: true);
            if (handle.IsInvalid) return;
            SetTrayLock(handle, locked);
        }
        catch { }
    }

    private static IDisposable AcquireExclusiveDriveAccess(SafeFileHandle handle, string driveLetter)
    {
        bool volumeLocked = false;
        bool cdromExclusive = false;

        try
        {
            volumeLocked = DeviceIoControl(
                handle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            if (!volumeLocked)
            {
                int volErr = Marshal.GetLastWin32Error();
                DiagnosticLogger.Verbose("SCSI",
                    $"FSCTL_LOCK_VOLUME on {driveLetter}: returned Win32 error {volErr}; attempting CDROM exclusive access.");
            }

            // CDROM_EXCLUSIVE_LOCK: uint RequestType, uint Flags, byte CallerName[64]
            var lockBuf = new byte[8 + CdromExclusiveCallerLength];
            BinaryPrimitives.WriteUInt32LittleEndian(lockBuf.AsSpan(0, 4), ExclusiveAccessLockDevice);
            BinaryPrimitives.WriteUInt32LittleEndian(lockBuf.AsSpan(4, 4), CdromNoMediaNotifications);
            Encoding.ASCII.GetBytes("CDBurner10", lockBuf.AsSpan(8, 10));

            GCHandle hLock = GCHandle.Alloc(lockBuf, GCHandleType.Pinned);
            try
            {
                cdromExclusive = DeviceIoControl(
                    handle,
                    IOCTL_CDROM_EXCLUSIVE_ACCESS,
                    hLock.AddrOfPinnedObject(),
                    (uint)lockBuf.Length,
                    IntPtr.Zero,
                    0,
                    out _,
                    IntPtr.Zero);
                if (!cdromExclusive)
                {
                    int exErr = Marshal.GetLastWin32Error();
                    DiagnosticLogger.Warn("SCSI",
                        $"IOCTL_CDROM_EXCLUSIVE_ACCESS lock on {driveLetter}: was refused (Win32 error {exErr}); continuing burn without OS exclusive lock.");
                }
            }
            finally
            {
                hLock.Free();
            }
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("SCSI",
                $"Failed to acquire exclusive access on {driveLetter}: ({ex.Message}); continuing burn.");
        }

        if (!volumeLocked && !cdromExclusive)
            return NullDisposable.Instance;

        return new ExclusiveDriveAccessScope(handle, volumeLocked, cdromExclusive);
    }

    private sealed class ExclusiveDriveAccessScope(SafeFileHandle handle, bool volumeLocked, bool cdromExclusive) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                if (cdromExclusive && !handle.IsInvalid && !handle.IsClosed)
                {
                    var unlockBuf = new byte[8];
                    BinaryPrimitives.WriteUInt32LittleEndian(unlockBuf.AsSpan(0, 4), ExclusiveAccessUnlockDevice);
                    GCHandle hUnlock = GCHandle.Alloc(unlockBuf, GCHandleType.Pinned);
                    try
                    {
                        DeviceIoControl(
                            handle,
                            IOCTL_CDROM_EXCLUSIVE_ACCESS,
                            hUnlock.AddrOfPinnedObject(),
                            (uint)unlockBuf.Length,
                            IntPtr.Zero,
                            0,
                            out _,
                            IntPtr.Zero);
                    }
                    finally
                    {
                        hUnlock.Free();
                    }
                }
            }
            catch { }

            try
            {
                if (volumeLocked && !handle.IsInvalid && !handle.IsClosed)
                {
                    DeviceIoControl(
                        handle, FSCTL_UNLOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                }
            }
            catch { }
        }
    }

    public static void EjectTray(string driveLetter)
    {
        using var handle = OpenDrive(driveLetter, writeAccess: true);
        if (handle.IsInvalid) return;
        DeviceIoControl(handle, IOCTL_STORAGE_EJECT_MEDIA, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    public static void LoadTray(string driveLetter)
    {
        using var handle = OpenDrive(driveLetter, writeAccess: true);
        if (handle.IsInvalid) return;
        DeviceIoControl(handle, IOCTL_STORAGE_LOAD_MEDIA, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    // =========================================================================
    // Drive Capabilities (MODE SENSE 10 page 0x2A + GET CONFIGURATION profiles)
    // =========================================================================

    public sealed record DriveCapabilities(
        int MaxReadSpeedKBps,
        int MaxWriteSpeedKBps,
        bool SupportsTestWrite,
        bool SupportsBufferUnderrunProtection,
        OpticalDiscType SupportedMediaRead,
        OpticalDiscType SupportedMediaWrite);

    public static DriveCapabilities QueryDriveCapabilities(string driveLetter)
    {
        int maxRead = 0;
        int maxWrite = 0;
        bool testWrite = false;
        bool bufe = false;
        OpticalDiscType readMask = OpticalDiscType.None;
        OpticalDiscType writeMask = OpticalDiscType.None;

        try
        {
            using var handle = OpenDrive(driveLetter, writeAccess: true);
            if (handle.IsInvalid)
                return new DriveCapabilities(0, 0, false, false, OpticalDiscType.None, OpticalDiscType.None);

            // 1. MODE SENSE (10) — Page 0x2A (CD/DVD Capabilities and Mechanical Status)
            var modeBuf = new byte[128];
            byte[] modeCdb = [0x5A, 0x00, 0x2A, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)modeBuf.Length, 0x00];
            if (SendScsiCommand(handle, modeCdb, modeBuf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
            {
                int blockDescLen = BinaryPrimitives.ReadUInt16BigEndian(modeBuf.AsSpan(6, 2));
                int pageOffset = 8 + blockDescLen;
                if (pageOffset + 22 <= modeBuf.Length && (modeBuf[pageOffset] & 0x3F) == 0x2A)
                {
                    byte b2 = modeBuf[pageOffset + 2];
                    byte b3 = modeBuf[pageOffset + 3];
                    byte b4 = modeBuf[pageOffset + 4];

                    readMask |= OpticalDiscType.CdRom;
                    if ((b2 & 0x01) != 0) readMask |= OpticalDiscType.CdR;
                    if ((b2 & 0x02) != 0) readMask |= OpticalDiscType.CdRw;
                    if ((b2 & 0x08) != 0) readMask |= OpticalDiscType.DvdRom;
                    if ((b2 & 0x10) != 0) readMask |= OpticalDiscType.DvdR;
                    if ((b2 & 0x20) != 0) readMask |= OpticalDiscType.DvdRam;

                    if ((b3 & 0x01) != 0) writeMask |= OpticalDiscType.CdR;
                    if ((b3 & 0x02) != 0) writeMask |= OpticalDiscType.CdRw;
                    if ((b3 & 0x04) != 0) testWrite = true;
                    if ((b3 & 0x10) != 0) writeMask |= OpticalDiscType.DvdR;
                    if ((b3 & 0x20) != 0) writeMask |= OpticalDiscType.DvdRam;

                    bufe = (b4 & 0x80) != 0;

                    maxRead = BinaryPrimitives.ReadUInt16BigEndian(modeBuf.AsSpan(pageOffset + 8, 2));
                    if (pageOffset + 20 <= modeBuf.Length)
                    {
                        maxWrite = BinaryPrimitives.ReadUInt16BigEndian(modeBuf.AsSpan(pageOffset + 18, 2));
                    }
                    if (maxWrite == 0 && pageOffset + 30 <= modeBuf.Length)
                    {
                        maxWrite = BinaryPrimitives.ReadUInt16BigEndian(modeBuf.AsSpan(pageOffset + 28, 2));
                    }
                }
            }

            // 2. GET CONFIGURATION (0x46) — Feature 0x0000 (Profile List)
            var profBuf = new byte[256];
            byte[] profCdb = [0x46, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00];
            if (SendScsiCommand(handle, profCdb, profBuf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
            {
                int dataLen = Math.Min(profBuf.Length, (int)BinaryPrimitives.ReadUInt32BigEndian(profBuf.AsSpan(0, 4)) + 4);
                if (dataLen >= 12)
                {
                    int addLen = profBuf[11];
                    int end = Math.Min(dataLen, 12 + addLen);
                    for (int pos = 12; pos + 4 <= end; pos += 4)
                    {
                        ushort profile = BinaryPrimitives.ReadUInt16BigEndian(profBuf.AsSpan(pos, 2));
                        ApplyProfileCapabilities(profile, ref readMask, ref writeMask);
                    }
                }
            }
        }
        catch { }

        return new DriveCapabilities(maxRead, maxWrite, testWrite, bufe, readMask, writeMask);
    }

    private static void ApplyProfileCapabilities(ushort profile, ref OpticalDiscType readMask, ref OpticalDiscType writeMask)
    {
        switch (profile)
        {
            case 0x0008: readMask |= OpticalDiscType.CdRom; break;
            case 0x0009: readMask |= OpticalDiscType.CdR; writeMask |= OpticalDiscType.CdR; break;
            case 0x000A: readMask |= OpticalDiscType.CdRw; writeMask |= OpticalDiscType.CdRw; break;
            case 0x0010: readMask |= OpticalDiscType.DvdRom; break;
            case 0x0011: readMask |= OpticalDiscType.DvdR; writeMask |= OpticalDiscType.DvdR; break;
            case 0x0012: readMask |= OpticalDiscType.DvdRam; writeMask |= OpticalDiscType.DvdRam; break;
            case 0x0013:
            case 0x0014: readMask |= OpticalDiscType.DvdRw; writeMask |= OpticalDiscType.DvdRw; break;
            case 0x0015:
            case 0x0016: readMask |= OpticalDiscType.DvdRDl; writeMask |= OpticalDiscType.DvdRDl; break;
            case 0x001A: readMask |= OpticalDiscType.DvdPlusRw; writeMask |= OpticalDiscType.DvdPlusRw; break;
            case 0x001B: readMask |= OpticalDiscType.DvdPlusR; writeMask |= OpticalDiscType.DvdPlusR; break;
            case 0x002B: readMask |= OpticalDiscType.DvdPlusRDl; writeMask |= OpticalDiscType.DvdPlusRDl; break;
            case 0x0040: readMask |= OpticalDiscType.BdRom; break;
            case 0x0041:
            case 0x0042: readMask |= OpticalDiscType.BdR | OpticalDiscType.BdRDl; writeMask |= OpticalDiscType.BdR | OpticalDiscType.BdRDl; break;
            case 0x0043: readMask |= OpticalDiscType.BdRe; writeMask |= OpticalDiscType.BdRe; break;
            case 0x0050: readMask |= OpticalDiscType.HdDvdRom; break;
            case 0x0051: readMask |= OpticalDiscType.HdDvdR; writeMask |= OpticalDiscType.HdDvdR; break;
            case 0x0052: readMask |= OpticalDiscType.HdDvdRw; writeMask |= OpticalDiscType.HdDvdRw; break;
        }
    }

    // =========================================================================
    // Disc Info, Sessions/Tracks, DVD Region & CSS Protection
    // =========================================================================

    public static bool IsUnitReady(string driveLetter)
    {
        try
        {
            using var handle = OpenDrive(driveLetter, writeAccess: true);
            if (!handle.IsInvalid)
            {
                byte[] cdb = [0x00, 0x00, 0x00, 0x00, 0x00, 0x00]; // TEST UNIT READY
                if (SendScsiCommand(handle, cdb, null, SCSI_IOCTL_DATA_UNSPECIFIED, 5, out _, out _, out _))
                    return true;

                // Non-admin fallback: IOCTL_STORAGE_CHECK_VERIFY2 (works with GENERIC_READ)
                if (DeviceIoControl(handle, IOCTL_STORAGE_CHECK_VERIFY2, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                    return true;
            }

            var di = new DriveInfo($"{char.ToUpperInvariant(driveLetter.Trim()[0])}:\\");
            return di.IsReady;
        }
        catch
        {
            return false;
        }
    }

    public static long QueryDeviceLengthBytes(string driveLetter)
    {
        try
        {
            using var handle = OpenDrive(driveLetter, writeAccess: false);
            if (handle.IsInvalid) return 0;
            IntPtr outPtr = Marshal.AllocHGlobal(sizeof(long));
            try
            {
                if (DeviceIoControl(handle, IOCTL_DISK_GET_LENGTH_INFO, IntPtr.Zero, 0, outPtr, sizeof(long), out uint returned, IntPtr.Zero) && returned >= sizeof(long))
                {
                    return Marshal.ReadInt64(outPtr);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(outPtr);
            }
        }
        catch { }
        return 0;
    }

    public static List<SessionModel> QuerySessionsViaReadTocEx(string driveLetter)
    {
        var sessions = new List<SessionModel>();
        try
        {
            using var handle = OpenDrive(driveLetter, writeAccess: false);
            if (handle.IsInvalid) return sessions;

            // CDROM_READ_TOC_EX: Format = 0x00 (TOC, LBA), SessionTrack = 1
            byte[] inBuf = [0x00, 0x01, 0x00, 0x00];
            var outBuf = new byte[4 + 100 * 8];
            GCHandle hIn = GCHandle.Alloc(inBuf, GCHandleType.Pinned);
            GCHandle hOut = GCHandle.Alloc(outBuf, GCHandleType.Pinned);
            try
            {
                if (!DeviceIoControl(handle, IOCTL_CDROM_READ_TOC_EX, hIn.AddrOfPinnedObject(), (uint)inBuf.Length,
                        hOut.AddrOfPinnedObject(), (uint)outBuf.Length, out uint bytesReturned, IntPtr.Zero) || bytesReturned < 12)
                {
                    return sessions;
                }
            }
            finally
            {
                hIn.Free();
                hOut.Free();
            }

            int dataLen = ((outBuf[0] << 8) | outBuf[1]) + 2;
            int limit = Math.Min(outBuf.Length, dataLen);
            var rawTracks = new List<(int TrackNum, bool IsAudio, int StartLba)>();
            for (int off = 4; off + 8 <= limit; off += 8)
            {
                byte control = (byte)(outBuf[off + 1] & 0x0F);
                int trNum = outBuf[off + 2];
                int lba = (outBuf[off + 4] << 24) | (outBuf[off + 5] << 16) | (outBuf[off + 6] << 8) | outBuf[off + 7];
                bool isAudio = (control & 0x04) == 0;
                rawTracks.Add((trNum, isAudio, lba));
            }

            var tracks = new List<TrackModel>();
            for (int i = 0; i < rawTracks.Count - 1; i++)
            {
                var cur = rawTracks[i];
                if (cur.TrackNum == 0xAA) break;
                int blocks = Math.Max(0, rawTracks[i + 1].StartLba - cur.StartLba);
                int blockSize = cur.IsAudio ? AudioSectorSize : DataSectorSize;
                long sizeBytes = (long)blocks * blockSize;
                var dur = cur.IsAudio ? TimeSpan.FromSeconds(blocks / 75.0) : TimeSpan.Zero;
                tracks.Add(new TrackModel(cur.TrackNum, cur.IsAudio, blocks, blockSize, sizeBytes, dur, cur.StartLba));
            }

            if (tracks.Count > 0)
            {
                sessions.Add(new SessionModel(1, tracks));
            }
        }
        catch { }
        return sessions;
    }

    public static (DiscProtectionSystem Protection, int RegionMask) QueryDvdCopyrightInfo(string driveLetter)
    {
        try
        {
            using var handle = OpenDrive(driveLetter, writeAccess: true);
            if (handle.IsInvalid) return (DiscProtectionSystem.None, 0);

            var buf = new byte[8];
            // READ DVD STRUCTURE (0xAD), Format 0x01 = Copyright Info
            byte[] cdb = [0xAD, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x08, 0x00, 0x00];
            if (SendScsiCommand(handle, cdb, buf, SCSI_IOCTL_DATA_IN, 5, out _, out _, out _))
            {
                // Byte 4 = Copyright Protection System Type (1 = CSS/CPPM), Byte 5 = Region Management Info
                var protection = buf[4] == 1 ? DiscProtectionSystem.Css : DiscProtectionSystem.None;
                int regionMask = buf[5];
                return (protection, regionMask);
            }
        }
        catch { }

        return (DiscProtectionSystem.None, 0);
    }

    public static OpticalDiscType MapProfileCode(ushort profile) => profile switch
    {
        0x0008 => OpticalDiscType.CdRom,
        0x0009 => OpticalDiscType.CdR,
        0x000A => OpticalDiscType.CdRw,
        0x0010 => OpticalDiscType.DvdRom,
        0x0011 => OpticalDiscType.DvdR,
        0x0012 => OpticalDiscType.DvdRam,
        0x0013 or 0x0014 => OpticalDiscType.DvdRw,
        0x0015 or 0x0016 => OpticalDiscType.DvdRDl,
        0x001A => OpticalDiscType.DvdPlusRw,
        0x001B => OpticalDiscType.DvdPlusR,
        0x002B => OpticalDiscType.DvdPlusRDl,
        0x0040 => OpticalDiscType.BdRom,
        0x0041 or 0x0042 => OpticalDiscType.BdR,
        0x0043 => OpticalDiscType.BdRe,
        0x0050 => OpticalDiscType.HdDvdRom,
        0x0051 => OpticalDiscType.HdDvdR,
        0x0052 => OpticalDiscType.HdDvdRw,
        _ => OpticalDiscType.None
    };

    public static OpticalDiscType QueryCurrentMediaProfile(string driveLetter)
    {
        try
        {
            using var handle = OpenDrive(driveLetter, writeAccess: true);
            if (handle.IsInvalid) return OpticalDiscType.None;

            var buf = new byte[8];
            byte[] cdb = [0x46, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x08, 0x00];
            if (SendScsiCommand(handle, cdb, buf, SCSI_IOCTL_DATA_IN, 5, out _, out _, out _))
            {
                ushort currentProfile = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(6, 2));
                return MapProfileCode(currentProfile);
            }
        }
        catch { }
        return OpticalDiscType.None;
    }

    public sealed record RawDiscLayout(
        bool IsBlank,
        bool IsErasable,
        bool IsFinalized,
        IReadOnlyList<SessionModel> Sessions,
        long UsedBytes,
        long FreeBytes,
        long TotalBytes);

    public static RawDiscLayout QueryDiscLayout(string driveLetter)
    {
        var sessions = new List<SessionModel>();
        bool isBlank = false;
        bool isErasable = false;
        bool isFinalized = false;
        long usedSectors = 0;
        long freeSectors = 0;

        try
        {
            using var handle = OpenDrive(driveLetter, writeAccess: true);
            if (handle.IsInvalid)
                return new RawDiscLayout(false, false, false, sessions, 0, 0, 0);

            // READ DISC INFORMATION (0x51)
            var discBuf = new byte[34];
            byte[] discCdb = [0x51, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)discBuf.Length, 0x00];
            if (SendScsiCommand(handle, discCdb, discBuf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
            {
                int discStatus = discBuf[2] & 0x03; // 0=Empty, 1=Incomplete/Appendable, 2=Complete
                isBlank = discStatus == 0;
                isFinalized = discStatus == 2;
                isErasable = (discBuf[2] & 0x10) != 0;

                int firstTrack = discBuf[3];
                int numSessions = discBuf[4] | (discBuf[9] << 8);
                int firstTrackLastSession = discBuf[5] | (discBuf[10] << 8);
                int lastTrackLastSession = discBuf[6] | (discBuf[11] << 8);

                var tracksBySession = new SortedDictionary<int, List<TrackModel>>();

                if (firstTrack > 0 && lastTrackLastSession >= firstTrack && lastTrackLastSession <= 99)
                {
                    for (int t = firstTrack; t <= lastTrackLastSession; t++)
                    {
                        var tiBuf = new byte[36];
                        // READ TRACK INFORMATION (0x52), Address/Number Type = 1 (Logical Track Number)
                        byte[] tiCdb = [0x52, 0x01, 0x00, 0x00, (byte)(t >> 8), (byte)(t & 0xFF), 0x00, 0x00, (byte)tiBuf.Length, 0x00];
                        if (!SendScsiCommand(handle, tiCdb, tiBuf, SCSI_IOCTL_DATA_IN, 5, out _, out _, out _))
                            continue;

                        int sessionNum = tiBuf[3] | (tiBuf[33] << 8);
                        if (sessionNum <= 0) sessionNum = 1;
                        byte trackMode = (byte)(tiBuf[5] & 0x0F);
                        bool isAudio = (trackMode & 0x04) == 0;
                        bool isBlankTrack = (tiBuf[6] & 0x40) != 0;
                        int startLba = (int)BinaryPrimitives.ReadUInt32BigEndian(tiBuf.AsSpan(8, 4));
                        int freeBlocks = (int)BinaryPrimitives.ReadUInt32BigEndian(tiBuf.AsSpan(16, 4));
                        int trackSize = (int)BinaryPrimitives.ReadUInt32BigEndian(tiBuf.AsSpan(24, 4));

                        if (isBlankTrack)
                        {
                            freeSectors += Math.Max(0, freeBlocks);
                            continue;
                        }

                        int blockSize = isAudio ? AudioSectorSize : DataSectorSize;
                        long sizeBytes = (long)trackSize * blockSize;
                        var duration = isAudio ? TimeSpan.FromSeconds(trackSize / 75.0) : TimeSpan.Zero;

                        if (!tracksBySession.TryGetValue(sessionNum, out var list))
                        {
                            list = [];
                            tracksBySession[sessionNum] = list;
                        }
                        list.Add(new TrackModel(t, isAudio, trackSize, blockSize, sizeBytes, duration, startLba));
                        usedSectors += Math.Max(0, trackSize);
                        if (freeBlocks > 0) freeSectors += freeBlocks;
                    }
                }

                foreach (var kv in tracksBySession)
                {
                    sessions.Add(new SessionModel(kv.Key, kv.Value));
                }

                // If Read Capacity reports a larger total (e.g. DVD-ROM / CD-ROM), use it
                if (usedSectors == 0 && !isBlank)
                {
                    var capBuf = new byte[8];
                    byte[] capCdb = [0x25, 0, 0, 0, 0, 0, 0, 0, 0, 0]; // READ CAPACITY (10)
                    if (SendScsiCommand(handle, capCdb, capBuf, SCSI_IOCTL_DATA_IN, 5, out _, out _, out _))
                    {
                        long lastLba = BinaryPrimitives.ReadUInt32BigEndian(capBuf.AsSpan(0, 4));
                        if (lastLba > 0 && lastLba < 0x10000000)
                        {
                            usedSectors = lastLba + 1;
                        }
                    }
                }
            }
        }
        catch { }

        long usedBytes = sessions.Count > 0 ? sessions.Sum(s => s.TotalSizeBytes) : usedSectors * DataSectorSize;
        long freeBytes = freeSectors * DataSectorSize;
        long totalBytes = (usedSectors + freeSectors) * DataSectorSize;
        if (totalBytes < usedBytes) totalBytes = usedBytes;

        return new RawDiscLayout(isBlank, isErasable, isFinalized, sessions, usedBytes, freeBytes, totalBytes);
    }

    public static int QueryMaxReadSpeedKBps(string driveLetter)
    {
        try
        {
            using var handle = OpenDrive(driveLetter, writeAccess: true);
            if (handle.IsInvalid) return 0;
            return QueryMaxReadSpeedKBps(handle);
        }
        catch
        {
            return 0;
        }
    }

    private static int QueryMaxReadSpeedKBps(SafeFileHandle handle)
    {
        int best = 0;
        try
        {
            // 1. GET PERFORMANCE (0xAC), DataType = 0x10 (Nominal Read Performance)
            var perfBuf = new byte[8 + 16 * 16];
            byte[] perfCdb = [0xAC, 0x10, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 16, 0x00, 0x00];
            if (SendScsiCommand(handle, perfCdb, perfBuf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
            {
                int dataLen = Math.Min(perfBuf.Length, (int)BinaryPrimitives.ReadUInt32BigEndian(perfBuf.AsSpan(0, 4)) + 4);
                for (int p = 8; p + 16 <= dataLen; p += 16)
                {
                    int endPerf = (int)BinaryPrimitives.ReadUInt32BigEndian(perfBuf.AsSpan(p + 12, 4));
                    if (endPerf > best && endPerf < 200_000) best = endPerf;
                }
            }

            // 2. MODE SENSE (10) — Page 0x2A fallback
            var modeBuf = new byte[128];
            byte[] modeCdb = [0x5A, 0x00, 0x2A, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)modeBuf.Length, 0x00];
            if (SendScsiCommand(handle, modeCdb, modeBuf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
            {
                int blockDescLen = BinaryPrimitives.ReadUInt16BigEndian(modeBuf.AsSpan(6, 2));
                int pageOffset = 8 + blockDescLen;
                if (pageOffset + 10 <= modeBuf.Length && (modeBuf[pageOffset] & 0x3F) == 0x2A)
                {
                    int maxRead = BinaryPrimitives.ReadUInt16BigEndian(modeBuf.AsSpan(pageOffset + 8, 2));
                    if (maxRead > best) best = maxRead;
                }
            }
        }
        catch { }
        return best;
    }

    internal static bool IsSingleLayerDvdProfile(ushort profile) =>
        profile is 0x0010 or 0x0011 or 0x0012 or 0x0013 or 0x0014 or 0x001A or 0x001B;

    internal static bool IsFinalizedSingleLayerDvdMedia(
        ushort currentProfile,
        ReadOnlySpan<byte> physicalFormat00,
        ReadOnlySpan<byte> discInfo51,
        long totalSectors = 0)
    {
        if (!IsSingleLayerDvdProfile(currentProfile))
            return false;

        // Exclude blank and unfinalized/appendable DVDs (only Complete disc + Complete last session qualify).
        if (discInfo51.Length >= 3 && BinaryPrimitives.ReadUInt16BigEndian(discInfo51.Slice(0, 2)) >= 1)
        {
            int discStatus = discInfo51[2] & 0x03;
            int lastSessionStatus = (discInfo51[2] >> 2) & 0x03;
            if (discStatus != 2 || lastSessionStatus != 3)
                return false;
        }
        else if (currentProfile != 0x0010)
        {
            // Writable DVD profiles must explicitly confirm finalized status via READ DISC INFORMATION.
            return false;
        }

        if (physicalFormat00.Length >= 7)
        {
            int numLayers = ((physicalFormat00[6] >> 5) & 0x03) + 1;
            return numLayers == 1;
        }

        if (currentProfile == 0x0010)
            return totalSectors is > 0 and <= SingleLayerDvdMaxSectors;

        return true;
    }

    internal static bool IsFinalizedSingleLayerDvd(SafeFileHandle handle)
    {
        try
        {
            var cfgBuf = new byte[8];
            byte[] cfgCdb = [0x46, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x08, 0x00];
            if (!SendScsiCommand(handle, cfgCdb, cfgBuf, SCSI_IOCTL_DATA_IN, 5, out _, out _, out _))
                return false;

            ushort currentProfile = BinaryPrimitives.ReadUInt16BigEndian(cfgBuf.AsSpan(6, 2));
            if (!IsSingleLayerDvdProfile(currentProfile))
                return false;

            var discBuf = new byte[34];
            byte[] discCdb = [0x51, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)discBuf.Length, 0x00];
            ReadOnlySpan<byte> discSpan = SendScsiCommand(handle, discCdb, discBuf, SCSI_IOCTL_DATA_IN, 5, out _, out _, out _)
                ? discBuf
                : ReadOnlySpan<byte>.Empty;

            var pfiBuf = new byte[24];
            byte[] pfiCdb = [0xAD, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)pfiBuf.Length, 0x00, 0x00];
            ReadOnlySpan<byte> pfiSpan = SendScsiCommand(handle, pfiCdb, pfiBuf, SCSI_IOCTL_DATA_IN, 5, out _, out _, out _)
                ? pfiBuf
                : ReadOnlySpan<byte>.Empty;

            long totalSectors = 0;
            if (pfiSpan.IsEmpty && currentProfile == 0x0010)
            {
                var capBuf = new byte[8];
                byte[] capCdb = [0x25, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
                if (SendScsiCommand(handle, capCdb, capBuf, SCSI_IOCTL_DATA_IN, 5, out _, out _, out _))
                    totalSectors = BinaryPrimitives.ReadUInt32BigEndian(capBuf.AsSpan(0, 4)) + 1L;
            }

            return IsFinalizedSingleLayerDvdMedia(currentProfile, pfiSpan, discSpan, totalSectors);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsFinalizedSingleLayerDvd(string? driveLetter)
    {
        if (string.IsNullOrWhiteSpace(driveLetter))
            return false;

        try
        {
            using var handle = OpenDrive(driveLetter, writeAccess: true);
            return !handle.IsInvalid && IsFinalizedSingleLayerDvd(handle);
        }
        catch
        {
            return false;
        }
    }

    internal static int ResolveEffectiveReadSpeedKBps(
        int requestedReadSpeedKBps,
        int driveMaxReadKBps,
        bool isFinalizedSingleLayerDvd,
        bool excludeSingleLayerDvdCap = false)
    {
        if (excludeSingleLayerDvdCap || !isFinalizedSingleLayerDvd)
            return requestedReadSpeedKBps;

        if (requestedReadSpeedKBps <= 0)
        {
            // Cap Maximum (0) to 12x (16,620 KB/s) on finalized single-layer DVDs unless the drive's
            // hardware max is already <= 12x; prevents HL-DT-ST 16x RPM from tripping a 6x fallback.
            return driveMaxReadKBps > 0 && driveMaxReadKBps <= SingleLayerDvdMaximumReadSpeedKBps
                ? 0
                : SingleLayerDvdMaximumReadSpeedKBps;
        }

        return Math.Min(requestedReadSpeedKBps, SingleLayerDvdMaximumReadSpeedKBps);
    }

    private static int ResolveEffectiveReadSpeedForDrive(
        SafeFileHandle handle,
        int requestedReadSpeedKBps,
        bool excludeSingleLayerDvdCap)
    {
        if (excludeSingleLayerDvdCap ||
            (requestedReadSpeedKBps > 0 && requestedReadSpeedKBps <= SingleLayerDvdMaximumReadSpeedKBps))
        {
            return requestedReadSpeedKBps;
        }

        if (!IsFinalizedSingleLayerDvd(handle))
            return requestedReadSpeedKBps;

        int driveMaxKBps = requestedReadSpeedKBps <= 0 ? QueryMaxReadSpeedKBps(handle) : 0;
        int effectiveKBps = ResolveEffectiveReadSpeedKBps(
            requestedReadSpeedKBps,
            driveMaxKBps,
            isFinalizedSingleLayerDvd: true,
            excludeSingleLayerDvdCap: false);

        if (effectiveKBps > 0 && effectiveKBps != requestedReadSpeedKBps)
        {
            DiagnosticLogger.Info("SCSI",
                $"Finalized single-layer DVD detected — capping Maximum read speed to 12x ({effectiveKBps:N0} KB/s).");
        }

        return effectiveKBps;
    }

    public static void SetReadWriteSpeed(SafeFileHandle handle, int readKBps, int writeKBps)
    {
        // 1. SET STREAMING (0xB6): clear prior caps with RDD=1 when Maximum (readKBps <= 0),
        //    or set explicit read rate in KB/s for modern SATA drives that ignore 0xBB.
        var streamDesc = new byte[28];
        if (readKBps <= 0 && writeKBps <= 0)
        {
            streamDesc[0] = 0x04; // RDD (Restore Drive Defaults)
        }
        else
        {
            uint rRate = readKBps <= 0 ? 0x000186A0u : (uint)Math.Clamp(readKBps, 176, 100_000);
            uint wRate = writeKBps <= 0 ? 0x000186A0u : (uint)Math.Clamp(writeKBps, 176, 100_000);
            BinaryPrimitives.WriteUInt32BigEndian(streamDesc.AsSpan(8, 4), 0x003FFFFFu); // End LBA
            BinaryPrimitives.WriteUInt32BigEndian(streamDesc.AsSpan(12, 4), rRate);
            BinaryPrimitives.WriteUInt32BigEndian(streamDesc.AsSpan(16, 4), 1000); // 1000 ms
            BinaryPrimitives.WriteUInt32BigEndian(streamDesc.AsSpan(20, 4), wRate);
            BinaryPrimitives.WriteUInt32BigEndian(streamDesc.AsSpan(24, 4), 1000); // 1000 ms
        }
        byte[] streamCdb = [0xB6, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 28, 0x00];
        bool okB6 = SendScsiCommand(handle, streamCdb, streamDesc, SCSI_IOCTL_DATA_OUT, 10, out byte skB6, out byte ascB6, out byte ascqB6);

        // 2. Legacy SET CD SPEED (0xBB)
        ushort readVal = readKBps <= 0 ? (ushort)0xFFFF : (ushort)Math.Clamp(readKBps, 1, 0xFFFE);
        ushort writeVal = writeKBps <= 0 ? (ushort)0xFFFF : (ushort)Math.Clamp(writeKBps, 1, 0xFFFE);
        byte[] cdb =
        [
            0xBB, 0x00,
            (byte)(readVal >> 8), (byte)(readVal & 0xFF),
            (byte)(writeVal >> 8), (byte)(writeVal & 0xFF),
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00
        ];
        bool okBB = SendScsiCommand(handle, cdb, null, SCSI_IOCTL_DATA_UNSPECIFIED, 10, out byte skBB, out byte ascBB, out byte ascqBB);
        DiagnosticLogger.Verbose("SCSI",
            $"SetReadWriteSpeed(read={readKBps}, write={writeKBps}) -> 0xB6:{(okB6 ? "OK" : $"{skB6:X2}/{ascB6:X2}/{ascqB6:X2}")}, 0xBB:{(okBB ? "OK" : $"{skBB:X2}/{ascBB:X2}/{ascqBB:X2}")}");
    }

    internal static bool IsHlDtStVendor(ReadOnlySpan<byte> inquiryData)
    {
        if (inquiryData.Length < 16)
            return false;

        string vendor = Encoding.ASCII.GetString(inquiryData.Slice(8, 8)).Trim();
        return vendor.StartsWith("HL-DT-ST", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryLocateModePage(
        ReadOnlySpan<byte> modeSense10Buf,
        byte expectedPageCode,
        out int pageOff,
        out int payloadLen)
    {
        pageOff = 0;
        payloadLen = 0;
        if (modeSense10Buf.Length < 10)
            return false;

        int modeDataLen = BinaryPrimitives.ReadUInt16BigEndian(modeSense10Buf.Slice(0, 2));
        int validLen = Math.Min(modeSense10Buf.Length, modeDataLen + 2);
        int blockDescLen = BinaryPrimitives.ReadUInt16BigEndian(modeSense10Buf.Slice(6, 2));
        pageOff = 8 + blockDescLen;
        if (pageOff + 2 > validLen)
            return false;

        if ((modeSense10Buf[pageOff] & 0x3F) != expectedPageCode)
            return false;

        payloadLen = modeSense10Buf[pageOff + 1];
        return pageOff + 2 + payloadLen <= validLen;
    }

    internal static byte[]? BuildRiplockModeSelectBuffer(
        ReadOnlySpan<byte> currentModeSense10,
        ReadOnlySpan<byte> changeableModeSense10,
        bool unlock,
        out bool alreadyInDesiredState)
    {
        alreadyInDesiredState = false;
        if (!TryLocateModePage(currentModeSense10, 0x30, out int curPageOff, out int curPayloadLen) || curPayloadLen < 4)
            return null;
        if (!TryLocateModePage(changeableModeSense10, 0x30, out int maskPageOff, out int maskPayloadLen) || maskPayloadLen < 4)
            return null;

        // HL-DT-ST speed/acoustic control lives in payload byte 3 (0x01 = unlock Riplock, 0x00 = default).
        if ((changeableModeSense10[maskPageOff + 2 + 3] & 0x01) == 0)
            return null;

        byte curByte3 = currentModeSense10[curPageOff + 2 + 3];
        bool curUnlocked = (curByte3 & 0x01) != 0;
        alreadyInDesiredState = curUnlocked == unlock;

        int totalPageLen = 2 + curPayloadLen;
        var selectBuf = new byte[8 + totalPageLen];
        currentModeSense10.Slice(curPageOff, totalPageLen).CopyTo(selectBuf.AsSpan(8));
        selectBuf[8] &= 0x3F; // Clear PS (Parameters Saveable) bit for MODE SELECT (10)
        selectBuf[8 + 2 + 3] = (byte)((curByte3 & ~0x01) | (unlock ? 0x01 : 0x00));
        return selectBuf;
    }

    private static bool TryReadHlDtStModePage30(SafeFileHandle handle, out byte[] curBuf, out byte[] maskBuf)
    {
        curBuf = [];
        maskBuf = [];

        var inqBuf = new byte[36];
        byte[] inqCdb = [0x12, 0x00, 0x00, 0x00, (byte)inqBuf.Length, 0x00];
        if (!SendScsiCommand(handle, inqCdb, inqBuf, SCSI_IOCTL_DATA_IN, 6, out _, out _, out _))
            return false;
        if (!IsHlDtStVendor(inqBuf))
            return false;

        curBuf = new byte[64];
        byte[] curCdb = [0x5A, 0x00, 0x30, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)curBuf.Length, 0x00];
        if (!SendScsiCommand(handle, curCdb, curBuf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
            return false;

        maskBuf = new byte[64];
        byte[] maskCdb = [0x5A, 0x00, 0x70, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)maskBuf.Length, 0x00];
        return SendScsiCommand(handle, maskCdb, maskBuf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _);
    }

    internal static bool TrySetHlDtStRiplockUnlock(SafeFileHandle handle, bool unlock)
    {
        try
        {
            if (!TryReadHlDtStModePage30(handle, out byte[] curBuf, out byte[] maskBuf))
                return false;

            byte[]? selectBuf = BuildRiplockModeSelectBuffer(curBuf, maskBuf, unlock, out _);
            if (selectBuf is null)
                return false;

            int totalLen = selectBuf.Length;
            byte[] selectCdb = [0x55, 0x10, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)(totalLen >> 8), (byte)(totalLen & 0xFF), 0x00];
            bool ok = SendScsiCommand(handle, selectCdb, selectBuf, SCSI_IOCTL_DATA_OUT, 10, out byte sk, out byte asc, out byte ascq);
            DiagnosticLogger.Info("SCSI", ok
                ? $"HL-DT-ST Mode Page 0x30 Riplock {(unlock ? "unlocked (byte3=0x01)" : "restored (byte3=0x00)")}."
                : $"HL-DT-ST Mode Page 0x30 Riplock update failed ({sk:X2}/{asc:X2}/{ascq:X2}).");
            return ok;
        }
        catch
        {
            return false;
        }
    }

    internal static RiplockState ParseRiplockState(
        ReadOnlySpan<byte> currentModeSense10,
        ReadOnlySpan<byte> changeableModeSense10)
    {
        if (!TryLocateModePage(currentModeSense10, 0x30, out int curPageOff, out int curPayloadLen) || curPayloadLen < 4)
            return RiplockState.Unknown;
        if (!TryLocateModePage(changeableModeSense10, 0x30, out int maskPageOff, out int maskPayloadLen) || maskPayloadLen < 4)
            return RiplockState.Unknown;
        if ((changeableModeSense10[maskPageOff + 2 + 3] & 0x01) == 0)
            return RiplockState.Unknown;

        return (currentModeSense10[curPageOff + 2 + 3] & 0x01) != 0
            ? RiplockState.Unlocked
            : RiplockState.Active;
    }

    public static RiplockState QueryRiplockState(string? driveLetter)
    {
        if (string.IsNullOrWhiteSpace(driveLetter))
            return RiplockState.Unknown;

        try
        {
            using var handle = OpenDrive(driveLetter, writeAccess: true);
            if (handle.IsInvalid)
                return RiplockState.Unknown;

            return TryReadHlDtStModePage30(handle, out byte[] curBuf, out byte[] maskBuf)
                ? ParseRiplockState(curBuf, maskBuf)
                : RiplockState.Unknown;
        }
        catch
        {
            return RiplockState.Unknown;
        }
    }

    public static bool TrySetRiplockUnlock(string? driveLetter, bool unlock)
    {
        if (string.IsNullOrWhiteSpace(driveLetter))
            return false;

        try
        {
            using var handle = OpenDrive(driveLetter, writeAccess: true);
            if (handle.IsInvalid) return false;
            return TrySetHlDtStRiplockUnlock(handle, unlock);
        }
        catch
        {
            return false;
        }
    }

    public static bool TrySetReadSpeed(
        string? driveLetter,
        int readSpeedKBps,
        bool excludeSingleLayerDvdCap = false)
    {
        if (string.IsNullOrWhiteSpace(driveLetter))
            return false;

        try
        {
            using var handle = OpenDrive(driveLetter, writeAccess: true);
            if (handle.IsInvalid) return false;
            if (SettingsService.Default.Current.UnlockDvdRiplock)
                TrySetHlDtStRiplockUnlock(handle, unlock: true);
            int effectiveSpeedKBps = ResolveEffectiveReadSpeedForDrive(
                handle,
                readSpeedKBps,
                excludeSingleLayerDvdCap);
            SetReadWriteSpeed(handle, effectiveSpeedKBps, 0);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // =========================================================================
    // Linear Data Sector Reading (Grab ISO / Track) & Post-Burn Verification
    // =========================================================================

    /// <summary>
    /// Converts a user-configured retry count (0..N) into total read attempts (1 initial read + retries).
    /// </summary>
    public static int GetMaxReadAttempts(int retries) => 1 + Math.Max(0, retries);

    /// <summary>
    /// Parses a MODE SENSE (10) response for Mode Page 0x01 (Read/Write Error Recovery Parameters)
    /// and builds both the exact restore buffer and a modified MODE SELECT (10) buffer that disables
    /// hardware error correction / retries according to <paramref name="variant"/>:
    /// 0 = TB (0x20) | DCR (0x01) + ReadRetryCount = 0;
    /// 1 = TB (0x20) + ReadRetryCount = 0;
    /// 2 = ReadRetryCount = 0 only.
    /// </summary>
    internal static byte[]? BuildDisabledEcModeSelectBuffer(
        ReadOnlySpan<byte> modeSense10Buf,
        int variant,
        out byte[]? savedOriginalModeSelect)
    {
        savedOriginalModeSelect = null;
        if (modeSense10Buf.Length < 12)
            return null;

        int modeDataLen = BinaryPrimitives.ReadUInt16BigEndian(modeSense10Buf.Slice(0, 2));
        int validLen = Math.Min(modeSense10Buf.Length, modeDataLen + 2);
        if (validLen < 12)
            return null;

        int blockDescLen = BinaryPrimitives.ReadUInt16BigEndian(modeSense10Buf.Slice(6, 2));
        int pageOff = 8 + blockDescLen;
        if (pageOff + 4 > validLen)
            return null;

        if ((modeSense10Buf[pageOff] & 0x3F) != 0x01)
            return null;

        int pageLen = modeSense10Buf[pageOff + 1] + 2;
        if (pageLen < 4 || pageOff + pageLen > validLen)
            return null;

        int totalSelectLen = 8 + pageLen;
        var originalSelect = new byte[totalSelectLen];
        modeSense10Buf.Slice(pageOff, pageLen).CopyTo(originalSelect.AsSpan(8));
        originalSelect[8] &= 0x3F; // Clear PS (Parameters Saveable) bit for MODE SELECT (10)
        savedOriginalModeSelect = originalSelect;

        var modified = (byte[])originalSelect.Clone();
        byte origFlags = modified[8 + 2];
        // Preserve AWRE (0x80), clear ARRE (0x40) during raw recovery, and apply requested EC flags:
        modified[8 + 2] = variant switch
        {
            0 => (byte)((origFlags & 0x80) | 0x20 | 0x01), // TB | DCR
            1 => (byte)((origFlags & 0x80) | 0x20),        // TB only
            _ => (byte)(origFlags & ~0x40)                 // Keep drive EC flags, clear ARRE
        };
        modified[8 + 3] = 0x00; // Read Retry Count = 0
        return modified;
    }

    private static bool TryDisableHardwareErrorCorrection(SafeFileHandle handle, out byte[]? savedModeSelect)
    {
        savedModeSelect = null;
        var senseBuf = new byte[64];
        byte[] senseCdb = [0x5A, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)senseBuf.Length, 0x00];
        if (!SendScsiCommand(handle, senseCdb, senseBuf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
            return false;

        for (int variant = 0; variant <= 2; variant++)
        {
            byte[]? selectBuf = BuildDisabledEcModeSelectBuffer(senseBuf, variant, out var original);
            if (selectBuf is null || original is null)
                return false;

            int totalLen = selectBuf.Length;
            byte[] selectCdb = [0x55, 0x10, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)(totalLen >> 8), (byte)(totalLen & 0xFF), 0x00];
            if (SendScsiCommand(handle, selectCdb, selectBuf, SCSI_IOCTL_DATA_OUT, 10, out _, out _, out _))
            {
                savedModeSelect = original;
                return true;
            }
        }

        return false;
    }

    private static void RestoreHardwareErrorCorrection(SafeFileHandle handle, byte[]? savedModeSelect)
    {
        if (savedModeSelect is null || savedModeSelect.Length < 12)
            return;

        try
        {
            int totalLen = savedModeSelect.Length;
            byte[] selectCdb = [0x55, 0x10, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)(totalLen >> 8), (byte)(totalLen & 0xFF), 0x00];
            SendScsiCommand(handle, selectCdb, savedModeSelect, SCSI_IOCTL_DATA_OUT, 10, out _, out _, out _);
        }
        catch
        {
            // Best-effort restore on close.
        }
    }

    public static IDisposable EnterHardwareErrorCorrectionScope(string? driveLetter, bool disableHardwareEc)
    {
        if (!disableHardwareEc || string.IsNullOrWhiteSpace(driveLetter))
            return NullDisposable.Instance;

        try
        {
            var handle = OpenDrive(driveLetter, writeAccess: true);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                return NullDisposable.Instance;
            }

            if (!TryDisableHardwareErrorCorrection(handle, out var savedPage01))
            {
                handle.Dispose();
                return NullDisposable.Instance;
            }

            return new HardwareEcScope(handle, savedPage01);
        }
        catch
        {
            return NullDisposable.Instance;
        }
    }

    private sealed class NullDisposable : IDisposable
    {
        public static readonly NullDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class HardwareEcScope(SafeFileHandle handle, byte[]? savedPage01) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                RestoreHardwareErrorCorrection(handle, savedPage01);
            }
            finally
            {
                handle.Dispose();
            }
        }
    }

    public static BadSectorTracker GrabDataSectorsToFile(
        string driveLetter,
        string outputPath,
        long startLba,
        long sectorCount,
        int readSpeedKBps,
        int retries,
        bool ignoreBadBlocks,
        IProgress<BurnProgress>? progress,
        CancellationToken ct,
        bool disableHardwareEc = false,
        bool excludeSingleLayerDvdCap = false)
    {
        using var handle = OpenDrive(driveLetter, writeAccess: true);
        if (handle.IsInvalid)
            throw new IOException($"Could not open optical drive {driveLetter}: for reading.");

        if (SettingsService.Default.Current.UnlockDvdRiplock)
            TrySetHlDtStRiplockUnlock(handle, unlock: true);
        int effectiveSpeedKBps = ResolveEffectiveReadSpeedForDrive(
            handle,
            readSpeedKBps,
            excludeSingleLayerDvdCap);
        SetReadWriteSpeed(handle, effectiveSpeedKBps, 0);

        var capBuf = new byte[8];
        byte[] capCdb = [0x25, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        if (SendScsiCommand(handle, capCdb, capBuf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
        {
            long capacitySectors = BinaryPrimitives.ReadUInt32BigEndian(capBuf.AsSpan(0, 4)) + 1L - startLba;
            if (capacitySectors > 0)
            {
                if (sectorCount <= 0 || capacitySectors < sectorCount)
                    sectorCount = capacitySectors;
            }
        }
        if (sectorCount <= 0)
            throw new InvalidOperationException("Unable to determine disc sector count.");

        byte[]? savedPage01 = null;
        if (disableHardwareEc)
            TryDisableHardwareErrorCorrection(handle, out savedPage01);

        const int chunkSectors = 32; // 64 KB per SCSI READ(10)
        int singleSectorAttempts = GetMaxReadAttempts(retries);
        var buffer = new byte[chunkSectors * DataSectorSize];
        var singleSector = new byte[DataSectorSize];
        var tracker = new BadSectorTracker();
        var sw = Stopwatch.StartNew();

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        bool completed = false;
        try
        {
            using var fileStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan);
            using var output = new BufferedRipStream(fileStream, BufferedRipStream.DefaultFileBufferCapacityBytes, 0.75, leaveOpen: true, ct: ct);
            long readSoFar = 0;
            int lastPct = -1;
            int lastReportedErrors = 0;
            int lastReportedBufferPct = -1;
            long lastBufferReportMs = 0;
            long lastFallbackReportMs = 0;
            int consecutiveBadSectors = 0;
            bool reachedEndOfDisc = false;

            while (readSoFar < sectorCount && !reachedEndOfDisc)
            {
                ct.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(chunkSectors, sectorCount - readSoFar);
                long lba = startLba + readSoFar;

                // Try 1 fast multi-sector read; if any sector in the chunk fails, step through
                // individual sectors using the exact configured retry count (1 + retries).
                bool ok = TryReadSectors10(handle, (uint)lba, (ushort)toRead, buffer, maxAttempts: 1, ct, out _);
                if (ok)
                {
                    output.Write(buffer, 0, toRead * DataSectorSize);
                    readSoFar += toRead;
                    consecutiveBadSectors = 0;
                }
                else
                {
                    for (int s = 0; s < toRead; s++)
                    {
                        ct.ThrowIfCancellationRequested();
                        long sectorLba = startLba + readSoFar;
                        bool fastSkipMode = ignoreBadBlocks && consecutiveBadSectors >= 16;
                        int attempts = fastSkipMode ? 1 : singleSectorAttempts;

                        if (TryReadSectors10(handle, (uint)sectorLba, 1, singleSector, attempts, ct, out bool outOfRange))
                        {
                            output.Write(singleSector, 0, DataSectorSize);
                            readSoFar++;
                            consecutiveBadSectors = 0;
                        }
                        else
                        {
                            if (outOfRange && readSoFar > 0)
                            {
                                // Drive reported Illegal Request / LBA Out of Range after reading valid data:
                                // we have reached the actual readable end of the disc.
                                reachedEndOfDisc = true;
                                break;
                            }

                            if (!ignoreBadBlocks)
                                throw new IOException($"Unreadable sector at LBA {sectorLba} after {singleSectorAttempts} attempt(s).");

                            int step = fastSkipMode ? Math.Min(16, toRead - s) : 1;
                            Array.Clear(buffer, 0, step * DataSectorSize);
                            output.Write(buffer, 0, step * DataSectorSize);
                            tracker.RecordBadRange(sectorLba, sectorLba + step - 1);
                            readSoFar += step;
                            consecutiveBadSectors += step;
                            s += step - 1;
                        }

                        long nowMs = sw.ElapsedMilliseconds;
                        int fbBufPct = output.BufferPercent;
                        if (nowMs - lastFallbackReportMs >= 500 || tracker.BadSectorCount != lastReportedErrors)
                        {
                            lastFallbackReportMs = nowMs;
                            lastReportedErrors = tracker.BadSectorCount;
                            lastReportedBufferPct = fbBufPct;
                            lastBufferReportMs = nowMs;
                            int curPct = (int)Math.Clamp(readSoFar * 100L / sectorCount, 0, 100);
                            lastPct = curPct;
                            string errSuffix = tracker.BadSectorCount > 0
                                ? $" (Read errors: {tracker.BadSectorCount})"
                                : string.Empty;
                            double fbSpeedKBps = sw.Elapsed.TotalSeconds >= 0.5 && readSoFar > 0
                                ? (readSoFar * 2048.0 / 1024.0) / sw.Elapsed.TotalSeconds
                                : 0;
                            progress?.Report(new BurnProgress(
                                BurnPhase.Grabbing,
                                curPct,
                                BufferPercent: fbBufPct,
                                Message: $"Reading disc... {curPct}% (sector {startLba + readSoFar:N0}){errSuffix}",
                                ReadErrors: tracker.BadSectorCount,
                                ReadSpeedKBps: fbSpeedKBps));
                        }
                    }
                }

                int pct = (int)Math.Clamp(readSoFar * 100L / sectorCount, 0, 100);
                int bufPct = output.BufferPercent;
                long elapsedMs = sw.ElapsedMilliseconds;
                bool bufferPulse = bufPct != lastReportedBufferPct && elapsedMs - lastBufferReportMs >= 250;
                if (pct != lastPct || tracker.BadSectorCount != lastReportedErrors || bufferPulse)
                {
                    lastPct = pct;
                    lastReportedErrors = tracker.BadSectorCount;
                    lastReportedBufferPct = bufPct;
                    lastBufferReportMs = elapsedMs;
                    TimeSpan eta = readSoFar > 0 && sw.Elapsed.TotalSeconds > 0.2
                        ? TimeSpan.FromSeconds((sectorCount - readSoFar) / (readSoFar / sw.Elapsed.TotalSeconds))
                        : TimeSpan.Zero;
                    double liveReadSpeedKBps = sw.Elapsed.TotalSeconds >= 0.5 && readSoFar > 0
                        ? (readSoFar * 2048.0 / 1024.0) / sw.Elapsed.TotalSeconds
                        : 0;
                    string errSuffix = tracker.BadSectorCount > 0
                        ? $" (Read errors: {tracker.BadSectorCount})"
                        : string.Empty;
                    progress?.Report(new BurnProgress(
                        BurnPhase.Grabbing,
                        pct,
                        BufferPercent: bufPct,
                        TimeRemaining: eta,
                        Message: $"Reading disc... {pct}%{errSuffix}",
                        ReadErrors: tracker.BadSectorCount,
                        ReadSpeedKBps: liveReadSpeedKBps));
                }
            }

            output.Complete();
            completed = true;
            return tracker;
        }
        finally
        {
            RestoreHardwareErrorCorrection(handle, savedPage01);
            if (!completed)
            {
                try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            }
        }
    }

    public static void VerifyStreamAgainstDisc(
        string driveLetter,
        IStream expectedStream,
        long startLba,
        long totalBytes,
        IProgress<BurnProgress>? progress,
        CancellationToken ct)
    {
        using var handle = OpenDrive(driveLetter, writeAccess: true);
        if (handle.IsInvalid)
            throw new IOException($"Could not open drive {driveLetter}: for verification.");

        long totalSectors = (totalBytes + DataSectorSize - 1) / DataSectorSize;
        if (totalSectors <= 0) return;

        const int chunkSectors = 32;
        var discBuf = new byte[chunkSectors * DataSectorSize];
        var expectedBuf = new byte[chunkSectors * DataSectorSize];
        IntPtr readPtr = Marshal.AllocHGlobal(sizeof(int));
        var sw = Stopwatch.StartNew();

        try
        {
            expectedStream.Seek(0, 0, IntPtr.Zero);
            long verifiedSectors = 0;
            int lastPct = -1;

            while (verifiedSectors < totalSectors)
            {
                ct.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(chunkSectors, totalSectors - verifiedSectors);
                int byteLen = toRead * DataSectorSize;

                expectedStream.Read(expectedBuf, byteLen, readPtr);
                int expRead = Marshal.ReadInt32(readPtr);
                if (expRead <= 0) break;

                if (!TryReadSectors10(handle, (uint)(startLba + verifiedSectors), (ushort)toRead, discBuf, 3))
                    throw new IOException($"Verification failed: unable to read sector {startLba + verifiedSectors} from disc.");

                if (!discBuf.AsSpan(0, expRead).SequenceEqual(expectedBuf.AsSpan(0, expRead)))
                    throw new IOException($"Verification mismatch detected around sector {startLba + verifiedSectors}.");

                verifiedSectors += toRead;
                int pct = (int)Math.Clamp(verifiedSectors * 100L / totalSectors, 0, 100);
                if (pct != lastPct)
                {
                    lastPct = pct;
                    TimeSpan eta = verifiedSectors > 0 && sw.Elapsed.TotalSeconds > 0.2
                        ? TimeSpan.FromSeconds((totalSectors - verifiedSectors) / (verifiedSectors / sw.Elapsed.TotalSeconds))
                        : TimeSpan.Zero;
                    progress?.Report(new BurnProgress(BurnPhase.Verifying, pct, 0, eta, Message: $"Verifying... {pct}%"));
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(readPtr);
        }
    }

    private static bool TryReadSectors10(SafeFileHandle handle, uint lba, ushort count, byte[] buffer, int maxAttempts) =>
        TryReadSectors10(handle, lba, count, buffer, maxAttempts, CancellationToken.None, out _);

    private static bool TryReadSectors10(
        SafeFileHandle handle,
        uint lba,
        ushort count,
        byte[] buffer,
        int maxAttempts,
        CancellationToken ct,
        out bool lbaOutOfRange)
    {
        lbaOutOfRange = false;
        byte[] cdb =
        [
            0x28, 0x00,
            (byte)(lba >> 24), (byte)(lba >> 16), (byte)(lba >> 8), (byte)(lba & 0xFF),
            0x00,
            (byte)(count >> 8), (byte)(count & 0xFF),
            0x00
        ];

        int attempts = Math.Max(1, maxAttempts);
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (SendScsiCommand(handle, cdb, buffer, SCSI_IOCTL_DATA_IN, 30, out byte sk, out byte asc, out _))
                return true;

            // Sense Key 0x05 (Illegal Request) + ASC 0x21 (Logical Block Address Out of Range):
            // Retrying will never succeed because the LBA is past the end of the medium.
            if (sk == 0x05 && asc == 0x21)
            {
                lbaOutOfRange = true;
                return false;
            }

            if (attempt + 1 < attempts)
                Thread.Sleep(25);
        }
        return false;
    }

    // =========================================================================
    // Pure-C# MMC-3/5 Audio CD SAO/DAO-96 Burning with CD-Text & Custom Gaps
    // =========================================================================

    public sealed record DaoAudioTrack(
        string WavPath,
        string Title,
        string Artist,
        int PreGapSectors);

    private const int SubChannelSectorSize = 96;
    internal const int MaxRedBookTracks = 99;
    internal const int MaxRedBookSectors = 450_000; // 100:00:00 exclusive (max valid MSF is 99:59:74 = 449,999)
    internal const int MinTrackSectors = 300;       // Red Book minimum 4 seconds per track
    internal const int StandardPreGapSectors = 150; // Red Book 2-second Track 1 pre-gap

    internal static int ScaleMode1SpeedToCdDaKBps(int mode1SpeedKBps)
    {
        if (mode1SpeedKBps <= 0)
            return 0;

        double scaled = mode1SpeedKBps * ((double)AudioSectorSize / DataSectorSize);
        return (int)Math.Clamp(Math.Round(scaled, MidpointRounding.AwayFromZero), 1, ushort.MaxValue);
    }

    internal static int ComputeTrackSectorsChecked(long pcmByteLength)
    {
        if (pcmByteLength < 0)
            throw new ArgumentOutOfRangeException(nameof(pcmByteLength), "PCM length cannot be negative.");

        checked
        {
            long rawSectors = (pcmByteLength + (AudioSectorSize - 1)) / AudioSectorSize;
            if (rawSectors > int.MaxValue || rawSectors >= MaxRedBookSectors)
            {
                throw new InvalidOperationException(
                    $"Audio track exceeds Red Book CD capacity ({rawSectors:N0} sectors; maximum {MaxRedBookSectors - 1:N0}).");
            }

            return Math.Max(MinTrackSectors, (int)rawSectors);
        }
    }

    private static void ValidateAudioTrackCount(int count, string modeLabel)
    {
        if (count < 1)
            throw new InvalidOperationException($"No audio tracks provided for {modeLabel} burn.");
        if (count > MaxRedBookTracks)
            throw new InvalidOperationException($"Red Book Audio CD supports at most {MaxRedBookTracks} tracks (got {count}).");
    }

    private static void ValidateTotalRedBookSectors(long totalSectors, string contextLabel)
    {
        if (totalSectors >= MaxRedBookSectors)
        {
            throw new InvalidOperationException(
                $"Audio CD layout exceeds Red Book maximum of 99:59:74 ({totalSectors:N0} sectors; must be < {MaxRedBookSectors:N0}) in {contextLabel}.");
        }
    }

    internal static bool ShouldRetryLeadInWithStandardCue(bool wroteAnyLeadInBatch, byte senseKey, int win32Error) =>
        !wroteAnyLeadInBatch && win32Error == 0 && senseKey == 0x05;

    private sealed class ScsiWriteException(
        string message,
        byte senseKey,
        byte asc,
        byte ascq,
        byte scsiStatus,
        int win32Error) : IOException(message)
    {
        public byte SenseKey { get; } = senseKey;
        public byte Asc { get; } = asc;
        public byte Ascq { get; } = ascq;
        public byte ScsiStatus { get; } = scsiStatus;
        public int Win32Error { get; } = win32Error;
    }

    public static void BurnAudioDao(
        string driveLetter,
        IReadOnlyList<DaoAudioTrack> tracks,
        string discTitle,
        string discArtist,
        bool enableCdText,
        bool testBurn,
        int writeSpeedKBps,
        IProgress<BurnProgress>? progress,
        CancellationToken ct)
    {
        ValidateAudioTrackCount(tracks.Count, "DAO");

        // Read WAV header offsets and PCM sector counts
        var trackStreams = new List<(string Path, long DataOffset, long DataLength, int Sectors, int PreGap)>(tracks.Count);
        long totalAudioSectors = 0;
        for (int i = 0; i < tracks.Count; i++)
        {
            var t = tracks[i];
            var (offset, length) = ReadWavPcmBounds(t.WavPath);
            int sectors = ComputeTrackSectorsChecked(length);
            int preGap = i == 0
                ? Math.Max(StandardPreGapSectors, t.PreGapSectors)
                : Math.Max(0, t.PreGapSectors);
            trackStreams.Add((t.WavPath, offset, length, sectors, preGap));
            checked
            {
                totalAudioSectors += sectors + preGap;
            }
        }

        ValidateTotalRedBookSectors(totalAudioSectors, "BurnAudioDao");

        byte[] cdTextPacks = enableCdText ? BuildCdTextPacks(discTitle, discArtist, tracks) : [];
        byte[][] cdTextSubChannels = cdTextPacks.Length > 0 ? BuildCdTextSubChannels(cdTextPacks) : [];

        using var handle = OpenDrive(driveLetter, writeAccess: true, requireWrite: true);
        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            throw new DaoPreWriteRejectedException(
                $"Could not open drive {driveLetter}: with write access for Audio DAO burning (Win32 error {err} / 0x{err:X}).");
        }

        using var exclusiveScope = AcquireExclusiveDriveAccess(handle, driveLetter);
        SetTrayLock(handle, true);
        try
        {
            // Convert Mode-1 (2048B) KB/s from DriveModel into CD-DA (2352B) KB/s for MMC 0xB6/0xBB;
            // pass (0, 0) when Maximum is requested so SET STREAMING clears prior caps via RDD=1.
            SetReadWriteSpeed(handle, 0, ScaleMode1SpeedToCdDaKBps(writeSpeedKBps));

            // 1. Configure Mode Page 0x05 (Write Parameters) for SAO (WriteType = 0x02)
            ConfigureSaoWriteParameters(handle, testBurn);

            // 2. Build & SEND CUE SHEET (0x5D) — with CD-Text lead-in R-W subchannels when enabled
            var cueTracks = trackStreams.Select(t => (t.Sectors, t.PreGap)).ToList();
            bool writeCdTextLeadIn = false;
            int leadInLen = 4500;

            if (cdTextSubChannels.Length > 0)
            {
                var (leadInMin, leadInSec, leadInFrame, parsedLeadInLen) = ReadLeadInInfo(handle);
                bool hasValidLeadInMsf = !(leadInMin == 0 && leadInSec == 0 && leadInFrame == 0);

                // Variant 1: DataForm 0x41 with validated ATIP lead-in start MSF from READ DISC INFORMATION
                if (hasValidLeadInMsf)
                {
                    byte[] cdTextCueWithTime = BuildSaoCueSheet(cueTracks, includeCdText: true, (leadInMin, leadInSec, leadInFrame));
                    if (TrySendCueSheet(handle, cdTextCueWithTime, out _, out _, out _, out _, out _))
                    {
                        writeCdTextLeadIn = true;
                        leadInLen = parsedLeadInLen;
                    }
                }

                if (!writeCdTextLeadIn)
                {
                    // Variant 2: DataForm 0x41 with 00:00:00 lead-in time (use standard 4500-sector lead-in, not ATIP parsedLeadInLen)
                    byte[] cdTextCueZeroTime = BuildSaoCueSheet(cueTracks, includeCdText: true, leadInStartMsf: null);
                    if (TrySendCueSheet(handle, cdTextCueZeroTime, out byte skCt, out byte ascCt, out byte ascqCt, out byte stCt, out int errCt))
                    {
                        writeCdTextLeadIn = true;
                        leadInLen = 4500;
                    }
                    else
                    {
                        DiagnosticLogger.Warn(
                            "BurnAudioDao",
                            $"Drive rejected CD-Text SAO Cue Sheet ({FormatScsiFailure(skCt, ascCt, ascqCt, stCt, errCt)}); continuing DAO burn without CD-Text.");
                        progress?.Report(new BurnProgress(
                            BurnPhase.Preparing,
                            0,
                            Message: "Drive does not support CD-Text in SAO mode; burning Audio CD without CD-Text..."));
                    }
                }
            }

            if (!writeCdTextLeadIn)
            {
                byte[] cueSheet = BuildSaoCueSheet(cueTracks, includeCdText: false, leadInStartMsf: null);
                if (!TrySendCueSheet(handle, cueSheet, out byte sk, out byte asc, out byte ascq, out byte st, out int err))
                {
                    throw new DaoPreWriteRejectedException(
                        $"Drive rejected SAO Cue Sheet ({FormatScsiFailure(sk, asc, ascq, st, err)}).",
                        sk, asc, ascq);
                }
            }

            // 3. Write CD-Text Lead-In R-W subchannel frames before LBA -150
            if (writeCdTextLeadIn)
            {
                progress?.Report(new BurnProgress(BurnPhase.Preparing, 0, Message: "Writing CD-Text lead-in..."));
                bool wroteAnyLeadInBatch = false;
                try
                {
                    WriteCdTextLeadIn(handle, cdTextSubChannels, leadInLen, ct, out wroteAnyLeadInBatch);
                }
                catch (ScsiWriteException ex) when (
                    !ct.IsCancellationRequested &&
                    ShouldRetryLeadInWithStandardCue(wroteAnyLeadInBatch, ex.SenseKey, ex.Win32Error))
                {
                    // Drive explicitly rejected WRITE(10) for lead-in R-W subchannels (Illegal Request 05/xx)
                    // before any sector was written; retry cleanly with a non-CD-Text (DataForm 0x01) cue sheet.
                    DiagnosticLogger.Warn(
                        "BurnAudioDao",
                        $"CD-Text lead-in write rejected before Track 1 ({ex.Message}); retrying DAO burn without CD-Text (DataForm 0x01).");
                    progress?.Report(new BurnProgress(
                        BurnPhase.Preparing,
                        0,
                        Message: "Drive rejected CD-Text lead-in; retrying Audio CD without CD-Text..."));

                    byte[] fallbackCueSheet = BuildSaoCueSheet(cueTracks, includeCdText: false, leadInStartMsf: null);
                    if (!TrySendCueSheet(handle, fallbackCueSheet, out byte skFb, out byte ascFb, out byte ascqFb, out byte stFb, out int errFb))
                    {
                        ConfigureSaoWriteParameters(handle, testBurn);
                        if (!TrySendCueSheet(handle, fallbackCueSheet, out skFb, out ascFb, out ascqFb, out stFb, out errFb))
                        {
                            throw new DaoPreWriteRejectedException(
                                $"Drive rejected non-CD-Text fallback SAO Cue Sheet ({FormatScsiFailure(skFb, ascFb, ascqFb, stFb, errFb)}).",
                                skFb, ascFb, ascqFb, ex);
                        }
                    }
                }
            }

            // 4. Stream PCM sectors starting at LBA -150 (lead-in/pregap of track 1)
            const int chunkSectors = 26; // ~61 KB per WRITE(10)
            var writeBuf = new byte[chunkSectors * AudioSectorSize];
            var silenceSector = new byte[AudioSectorSize];
            int currentLba = -150;
            long writtenSectors = 0;
            var sw = Stopwatch.StartNew();

            // Write Track 1 pre-gap silence (at least 150 mandatory Red Book sectors), matching BuildSaoCueSheet
            int track1PreGap = trackStreams[0].PreGap;
            WriteSilenceSectors(handle, ref currentLba, track1PreGap, silenceSector, writeBuf, ct);
            writtenSectors += track1PreGap;

            for (int i = 0; i < trackStreams.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var ts = trackStreams[i];

                // Inter-track pre-gap (Track 2+)
                if (i > 0 && ts.PreGap > 0)
                {
                    WriteSilenceSectors(handle, ref currentLba, ts.PreGap, silenceSector, writeBuf, ct);
                    writtenSectors += ts.PreGap;
                }

                using var fs = new FileStream(ts.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                fs.Seek(ts.DataOffset, SeekOrigin.Begin);

                int remainingTrackSectors = ts.Sectors;
                long remainingPcmBytes = ts.DataLength;

                while (remainingTrackSectors > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int batch = Math.Min(chunkSectors, remainingTrackSectors);
                    int batchBytes = batch * AudioSectorSize;
                    Array.Clear(writeBuf, 0, batchBytes);

                    int toReadFromFile = (int)Math.Min(batchBytes, remainingPcmBytes);
                    int filled = 0;
                    while (filled < toReadFromFile)
                    {
                        int r = fs.Read(writeBuf, filled, toReadFromFile - filled);
                        if (r <= 0) break;
                        filled += r;
                    }
                    remainingPcmBytes -= filled;

                    WriteAudioSectors10(handle, currentLba, batch, writeBuf, ct);
                    currentLba += batch;
                    remainingTrackSectors -= batch;
                    writtenSectors += batch;

                    int pct = (int)Math.Clamp(writtenSectors * 100L / Math.Max(1, totalAudioSectors), 0, 100);
                    TimeSpan eta = writtenSectors > 0 && sw.Elapsed.TotalSeconds > 0.5
                        ? TimeSpan.FromSeconds((totalAudioSectors - writtenSectors) / (writtenSectors / sw.Elapsed.TotalSeconds))
                        : TimeSpan.Zero;

                    progress?.Report(new BurnProgress(
                        BurnPhase.Burning,
                        pct,
                        100,
                        eta,
                        i + 1,
                        trackStreams.Count,
                        $"Burning audio track {i + 1}/{trackStreams.Count} (DAO)... {pct}%"));
                }
            }

            // 5. SYNCHRONIZE CACHE (0x35) to finalize Lead-Out — verify result and wait until drive is ready
            progress?.Report(new BurnProgress(BurnPhase.ClosingSession, 99, 100, Message: "Closing audio disc (Lead-Out)..."));
            SynchronizeCacheChecked(handle, "DAO lead-out", timeoutSeconds: 180, maxReadyWaitSeconds: 180, ct);
        }
        finally
        {
            SetTrayLock(handle, false);
        }
    }

    private static bool TrySendCueSheet(
        SafeFileHandle handle,
        byte[] cueSheet,
        out byte sk,
        out byte asc,
        out byte ascq,
        out byte scsiStatus,
        out int win32Error)
    {
        byte[] cueCdb =
        [
            0x5D, 0x00, 0x00, 0x00, 0x00, 0x00,
            (byte)((cueSheet.Length >> 16) & 0xFF),
            (byte)((cueSheet.Length >> 8) & 0xFF),
            (byte)(cueSheet.Length & 0xFF),
            0x00
        ];
        return SendScsiCommand(handle, cueCdb, cueSheet, SCSI_IOCTL_DATA_OUT, 60, out sk, out asc, out ascq, out _, out scsiStatus, out win32Error);
    }

    private static (byte Min, byte Sec, byte Frame, int LeadInLengthSectors) ReadLeadInInfo(SafeFileHandle handle)
    {
        var data = new byte[34];
        byte[] cdb = [0x51, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)data.Length, 0x00];
        if (!SendScsiCommand(handle, cdb, data, SCSI_IOCTL_DATA_IN, 15, out _, out _, out _))
        {
            return (0, 0, 0, 4500);
        }
        return ParseLeadInFromDiscInfo(data);
    }

    internal static (byte Min, byte Sec, byte Frame, int LeadInLengthSectors) ParseLeadInFromDiscInfo(ReadOnlySpan<byte> discInfo)
    {
        if (discInfo.Length < 20)
            return (0, 0, 0, 4500);

        // MMC-3+ READ DISC INFORMATION bytes 16..19 = Last Session Lead-in Start Time (byte 16 must be 0x00 for CD MSF)
        if (discInfo[16] != 0)
            return (0, 0, 0, 4500);

        byte min = discInfo[17];
        byte sec = discInfo[18];
        byte frame = discInfo[19];

        if ((min == 0xFF && sec == 0xFF && frame == 0xFF) ||
            (min == 0 && sec == 0 && frame == 0) ||
            sec >= 60 ||
            frame >= 75)
        {
            return (0, 0, 0, 4500);
        }

        int leadInStartFrames = (min * 60 + sec) * 75 + frame;
        const int eightyMinFrames = 80 * 60 * 75;
        const int hundredMinFrames = 100 * 60 * 75; // 450,000

        if (leadInStartFrames < eightyMinFrames || leadInStartFrames >= hundredMinFrames)
            return (0, 0, 0, 4500);

        return (min, sec, frame, hundredMinFrames - leadInStartFrames);
    }

    private static void WriteCdTextLeadIn(
        SafeFileHandle handle,
        byte[][] cdTextSubChannels,
        int leadInLen,
        CancellationToken ct,
        out bool wroteAnyBatch)
    {
        wroteAnyBatch = false;
        const int maxFramesPerCmd = 512; // 512 * 96 = 49,152 bytes (< 64 KB SPTI transfer limit)
        var transferBuf = new byte[maxFramesPerCmd * SubChannelSectorSize];
        int lba = -150 - leadInLen;
        int remaining = leadInLen;
        int subIdx = 0;

        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int batch = Math.Min(maxFramesPerCmd, remaining);
            int txBytes = batch * SubChannelSectorSize;

            for (int i = 0; i < batch; i++)
            {
                Array.Copy(cdTextSubChannels[subIdx], 0, transferBuf, i * SubChannelSectorSize, SubChannelSectorSize);
                subIdx++;
                if (subIdx >= cdTextSubChannels.Length)
                    subIdx = 0;
            }

            WriteSectors10WithRetry(handle, lba, batch, transferBuf, txBytes, "CD-Text lead-in", ct);
            wroteAnyBatch = true;
            lba += batch;
            remaining -= batch;
        }
    }

    internal static byte[]? BuildAudioWriteParametersModeSelectBuffer(
        ReadOnlySpan<byte> modeSense10Buf,
        bool isSao,
        bool finalizeDisc,
        bool testBurn,
        bool bufe,
        out string? error)
    {
        error = null;
        if (modeSense10Buf.Length < 10)
        {
            error = "Invalid Write Parameters mode page (0x05) returned by drive.";
            return null;
        }

        int modeDataLen = BinaryPrimitives.ReadUInt16BigEndian(modeSense10Buf.Slice(0, 2));
        int validLen = modeDataLen > 0 ? Math.Min(modeSense10Buf.Length, modeDataLen + 2) : modeSense10Buf.Length;
        int blockDescLen = BinaryPrimitives.ReadUInt16BigEndian(modeSense10Buf.Slice(6, 2));
        int pageOff = 8 + blockDescLen;
        if (pageOff + 10 > modeSense10Buf.Length || pageOff + 10 > validLen || (modeSense10Buf[pageOff] & 0x3F) != 0x05)
        {
            error = "Invalid Write Parameters mode page (0x05) returned by drive.";
            return null;
        }

        int pageLen = modeSense10Buf[pageOff + 1] + 2;
        if (pageLen < 10 || pageOff + pageLen > modeSense10Buf.Length || pageOff + pageLen > validLen)
        {
            error = "Truncated Write Parameters mode page (0x05) returned by drive.";
            return null;
        }

        int totalLen = 8 + pageLen;
        var modeSelectBuf = new byte[totalLen];
        modeSense10Buf.Slice(pageOff, pageLen).CopyTo(modeSelectBuf.AsSpan(8));
        modeSelectBuf[8] &= 0x3F; // Clear PS bit
        // Byte +2: BUFE (0x40) | TestWrite (0x10) | WriteType (0x02 = SAO, 0x01 = TAO)
        modeSelectBuf[8 + 2] = (byte)((bufe ? 0x40 : 0x00) | (testBurn ? 0x10 : 0x00) | (isSao ? 0x02 : 0x01));
        // Byte +3: Multi-Session (0x00 = finalized, 0xC0 = next session allowed for TAO) | TrackMode = 0x00 (2-ch audio)
        modeSelectBuf[8 + 3] = isSao ? (byte)0x00 : (byte)(finalizeDisc ? 0x00 : 0xC0);
        // Byte +4: DataBlockType = 0 (Raw 2352-byte audio)
        modeSelectBuf[8 + 4] = 0x00;
        // Byte +5: Clear LinkSize
        modeSelectBuf[8 + 5] = 0x00;
        // Byte +8: SessionFormat = 0x00 (CD-DA)
        modeSelectBuf[8 + 8] = 0x00;
        // Bytes +14..15: Audio Pause Length (150 frames = 2s for TAO; 0 for SAO where cue sheet defines gaps)
        if (pageLen >= 16)
        {
            BinaryPrimitives.WriteUInt16BigEndian(modeSelectBuf.AsSpan(8 + 14, 2), (ushort)(isSao ? 0 : StandardPreGapSectors));
        }

        return modeSelectBuf;
    }

    private static bool QuerySupportsTestWrite(SafeFileHandle handle)
    {
        var modeBuf = new byte[128];
        byte[] modeCdb = [0x5A, 0x00, 0x2A, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)modeBuf.Length, 0x00];
        if (!SendScsiCommand(handle, modeCdb, modeBuf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
            return false;

        int modeDataLen = BinaryPrimitives.ReadUInt16BigEndian(modeBuf.AsSpan(0, 2));
        int validLen = modeDataLen > 0 ? Math.Min(modeBuf.Length, modeDataLen + 2) : modeBuf.Length;
        int blockDescLen = BinaryPrimitives.ReadUInt16BigEndian(modeBuf.AsSpan(6, 2));
        int pageOffset = 8 + blockDescLen;
        if (pageOffset + 4 > validLen || (modeBuf[pageOffset] & 0x3F) != 0x2A)
            return false;

        return (modeBuf[pageOffset + 3] & 0x04) != 0;
    }

    private static void ConfigureAudioWriteParameters(SafeFileHandle handle, bool isSao, bool finalizeDisc, bool testBurn)
    {
        if (testBurn && !QuerySupportsTestWrite(handle))
        {
            throw new NotSupportedException(
                "This optical drive does not report Test Write (simulation) support; aborting to avoid burning a real disc.");
        }

        // Read existing Mode Page 0x05 first
        var buf = new byte[64];
        byte[] senseCdb = [0x5A, 0x00, 0x05, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)buf.Length, 0x00];
        if (!SendScsiCommand(handle, senseCdb, buf, SCSI_IOCTL_DATA_IN, 10, out byte skR, out byte ascR, out byte ascqR, out _, out byte stR, out int errR))
        {
            string msg = $"Drive does not support MMC Write Parameters mode page (0x05) ({FormatScsiFailure(skR, ascR, ascqR, stR, errR)}).";
            throw isSao ? new DaoPreWriteRejectedException(msg, skR, ascR, ascqR) : new IOException(msg);
        }

        byte[]? modeSelectBuf = BuildAudioWriteParametersModeSelectBuffer(buf, isSao, finalizeDisc, testBurn, bufe: true, out string? error);
        if (modeSelectBuf is null)
        {
            string msg = error ?? "Invalid Write Parameters mode page (0x05) returned by drive.";
            throw isSao ? new DaoPreWriteRejectedException(msg) : new IOException(msg);
        }

        int totalLen = modeSelectBuf.Length;
        byte[] selectCdb = [0x55, 0x10, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)(totalLen >> 8), (byte)(totalLen & 0xFF), 0x00];
        if (!SendScsiCommand(handle, selectCdb, modeSelectBuf, SCSI_IOCTL_DATA_OUT, 15, out byte sk, out byte asc, out byte ascq, out _, out byte st, out int err))
        {
            if (err == 0 && sk == 0x05 && asc == 0x26)
            {
                // Retry once with BUFE=0 if drive rejects buffer-underrun-free flag
                modeSelectBuf[8 + 2] = (byte)(modeSelectBuf[8 + 2] & ~0x40);
                if (SendScsiCommand(handle, selectCdb, modeSelectBuf, SCSI_IOCTL_DATA_OUT, 15, out sk, out asc, out ascq, out _, out st, out err))
                {
                    DiagnosticLogger.Warn("SCSI",
                        $"Drive rejected BUFE=1 on {(isSao ? "SAO" : "TAO")} Mode Page 0x05; succeeded with BUFE=0.");
                    return;
                }
            }

            string msg = $"Failed to set {(isSao ? "SAO" : "TAO")} write parameters ({FormatScsiFailure(sk, asc, ascq, st, err)}).";
            throw isSao ? new DaoPreWriteRejectedException(msg, sk, asc, ascq) : new IOException(msg);
        }
    }

    private static void ConfigureSaoWriteParameters(SafeFileHandle handle, bool testBurn) =>
        ConfigureAudioWriteParameters(handle, isSao: true, finalizeDisc: true, testBurn: testBurn);

    internal static byte[] BuildSaoCueSheet(
        IReadOnlyList<(int Sectors, int PreGap)> tracks,
        bool includeCdText = false,
        (byte Min, byte Sec, byte Frame)? leadInStartMsf = null)
    {
        ValidateAudioTrackCount(tracks.Count, "SAO cue sheet");

        var entries = new List<byte>(8 * (tracks.Count * 2 + 2));

        // 1. Lead-in entry (TNO=0x00, Index=0x00)
        // DataForm 0x41 = CD-DA Lead-In with R-W subchannel data (CD-Text) supplied by host;
        // DataForm 0x01 = CD-DA Lead-In generated by drive (no CD-Text).
        byte leadInDataForm = includeCdText ? (byte)0x41 : (byte)0x01;
        if (includeCdText && leadInStartMsf.HasValue)
        {
            entries.AddRange([0x01, 0x00, 0x00, leadInDataForm, 0x00, leadInStartMsf.Value.Min, leadInStartMsf.Value.Sec, leadInStartMsf.Value.Frame]);
        }
        else
        {
            entries.AddRange(MakeCueEntry(0x01, 0x00, 0x00, leadInDataForm, 0x00, 0));
        }

        long absSector = 0; // Track 1 Index 0 starts at 00:00:00 (00:02:00 after standard 150-sector pregap)
        for (int i = 0; i < tracks.Count; i++)
        {
            if (tracks[i].Sectors < 0)
                throw new ArgumentOutOfRangeException(nameof(tracks), $"Track {i + 1} sector count cannot be negative.");

            byte tno = (byte)(i + 1);
            int preGap = i == 0
                ? Math.Max(StandardPreGapSectors, tracks[i].PreGap)
                : Math.Max(0, tracks[i].PreGap);

            if (i == 0 || preGap > 0)
            {
                // Index 00 (Pre-gap)
                ValidateTotalRedBookSectors(absSector, "BuildSaoCueSheet");
                entries.AddRange(MakeCueEntry(0x01, tno, 0x00, 0x00, 0x00, checked((int)absSector)));
                absSector = checked(absSector + preGap);
            }

            // Index 01 (Track audio start)
            ValidateTotalRedBookSectors(absSector, "BuildSaoCueSheet");
            entries.AddRange(MakeCueEntry(0x01, tno, 0x01, 0x00, 0x00, checked((int)absSector)));
            absSector = checked(absSector + tracks[i].Sectors);
        }

        // Lead-out entry (TNO=0xAA, Index=0x01, DataForm = 0x01)
        ValidateTotalRedBookSectors(absSector, "BuildSaoCueSheet");
        entries.AddRange(MakeCueEntry(0x01, 0xAA, 0x01, 0x01, 0x00, checked((int)absSector)));
        return entries.ToArray();
    }

    private static byte[] MakeCueEntry(byte ctlAdr, byte tno, byte index, byte dataForm, byte scms, int absSectors)
    {
        int totalFrames = absSectors;
        byte frames = (byte)(totalFrames % 75);
        int totalSec = totalFrames / 75;
        byte sec = (byte)(totalSec % 60);
        byte min = (byte)(totalSec / 60);
        return [ctlAdr, tno, index, dataForm, scms, min, sec, frames];
    }

    internal static byte[] BuildCdTextPacks(string discTitle, string discArtist, IReadOnlyList<DaoAudioTrack> tracks)
    {
        if (tracks.Count == 0)
            return [];

        bool hasTitles = !string.IsNullOrWhiteSpace(discTitle) || tracks.Any(t => !string.IsNullOrWhiteSpace(t.Title));
        bool hasArtists = !string.IsNullOrWhiteSpace(discArtist) || tracks.Any(t => !string.IsNullOrWhiteSpace(t.Artist));
        if (!hasTitles && !hasArtists)
            return [];

        // A single CD-Text block holds at most 256 packs (sequence 0..255); reserve 3 packs for mandatory 0x8F Size Info.
        const int maxTextPacks = 253;
        var packs = new List<byte>();

        var cappedTracks = tracks.Count > MaxRedBookTracks ? tracks.Take(MaxRedBookTracks).ToList() : tracks;
        var titleTexts = cappedTracks.Select(t => t.Title).ToList();
        var artistTexts = cappedTracks.Select(t => t.Artist).ToList();

        int titleBudget = 0;
        if (hasTitles && hasArtists)
        {
            int neededTitle = EstimateCdTextPackCount(discTitle, titleTexts);
            int neededArtist = EstimateCdTextPackCount(discArtist, artistTexts);
            int half = maxTextPacks / 2;
            if (neededTitle <= half)
                titleBudget = neededTitle;
            else if (neededArtist <= half)
                titleBudget = Math.Min(neededTitle, maxTextPacks - neededArtist);
            else
                titleBudget = (maxTextPacks + 1) / 2; // 127 titles / >=126 artists so neither starves
        }
        else if (hasTitles)
        {
            titleBudget = maxTextPacks;
        }

        int titlePacks = 0;
        if (hasTitles && titleBudget > 0)
        {
            titlePacks = AppendCdTextBlock(packs, 0x80, discTitle, titleTexts, titleBudget);
        }

        int artistPacks = 0;
        int artistBudget = maxTextPacks - titlePacks;
        if (hasArtists && artistBudget > 0)
        {
            artistPacks = AppendCdTextBlock(packs, 0x81, discArtist, artistTexts, artistBudget);
        }

        if (titlePacks == 0 && artistPacks == 0)
            return [];

        // Build mandatory 3-pack 0x8F Size Information block (36 bytes = 3 x 12-byte payloads)
        int totalPacks = titlePacks + artistPacks + 3;
        var sizeInfo = new byte[36];
        sizeInfo[0] = 0x00; // Character code: ISO 8859-1 (Latin-1)
        sizeInfo[1] = 1;    // First track number
        sizeInfo[2] = (byte)cappedTracks.Count; // Last track number (<= 99)
        sizeInfo[3] = 0x00; // Copyright / Mode2 flags: none
        sizeInfo[4 + 0] = (byte)titlePacks;  // Pack count for 0x80 (Title)
        sizeInfo[4 + 1] = (byte)artistPacks; // Pack count for 0x81 (Performer)
        sizeInfo[4 + 15] = 3;                // Pack count for 0x8F (Size Info)
        sizeInfo[20] = (byte)(totalPacks - 1); // Last sequence number in block 0
        sizeInfo[28] = 0x09; // Language code for block 0: English

        byte seq = (byte)(packs.Count / 18);
        var chunk = new byte[12];
        for (byte pos = 0; pos < 3; pos++)
        {
            Array.Copy(sizeInfo, pos * 12, chunk, 0, 12);
            EmitCdTextPack(packs, 0x8F, pos, seq++, 0x00, chunk);
        }

        return packs.ToArray();
    }

    internal static byte[][] BuildCdTextSubChannels(byte[] cdTextPacks)
    {
        if (cdTextPacks.Length < 18 || cdTextPacks.Length % 18 != 0)
            return [];

        int packCount = cdTextPacks.Length / 18;
        int subChannelCount = (packCount % 4) switch
        {
            0 => packCount / 4,
            2 => packCount / 2,
            _ => packCount
        };

        var frames = new byte[subChannelCount][];
        var raw72 = new byte[72];
        int p = 0;

        for (int s = 0; s < subChannelCount; s++)
        {
            for (int j = 0; j < 4; j++)
            {
                Array.Copy(cdTextPacks, p * 18, raw72, j * 18, 18);
                p = (p + 1) % packCount;
            }

            // Pack 72 bytes (576 bits) into 96 x 6-bit R-W subchannel symbols (P/Q bits 7..6 = 0)
            var frame = new byte[SubChannelSectorSize];
            int src = 0;
            for (int i = 0; i < SubChannelSectorSize; i += 4)
            {
                byte b0 = raw72[src];
                byte b1 = raw72[src + 1];
                byte b2 = raw72[src + 2];
                frame[i] = (byte)((b0 >> 2) & 0x3F);
                frame[i + 1] = (byte)(((b0 << 4) & 0x30) | ((b1 >> 4) & 0x0F));
                frame[i + 2] = (byte)(((b1 << 2) & 0x3C) | ((b2 >> 6) & 0x03));
                frame[i + 3] = (byte)(b2 & 0x3F);
                src += 3;
            }

            frames[s] = frame;
        }

        return frames;
    }

    private static int EstimateCdTextPackCount(string discText, IReadOnlyList<string> trackTexts)
    {
        long totalBytes = Encoding.Latin1.GetByteCount(discText ?? string.Empty) + 1;
        for (int i = 0; i < trackTexts.Count; i++)
        {
            totalBytes += Encoding.Latin1.GetByteCount(trackTexts[i] ?? string.Empty) + 1;
        }
        return (int)((totalBytes + 11) / 12);
    }

    private static int AppendCdTextBlock(
        List<byte> output,
        byte packType,
        string discText,
        IEnumerable<string> trackTexts,
        int maxPacksForBlock)
    {
        if (maxPacksForBlock <= 0)
            return 0;

        var items = new List<string> { discText ?? string.Empty };
        items.AddRange(trackTexts.Select(t => t ?? string.Empty));

        int packsAdded = 0;
        var payload = new byte[12];
        int pIdx = 0;
        byte currentTrack = 0;
        byte charPos = 0;

        for (int t = 0; t < items.Count; t++)
        {
            byte[] ascii = Encoding.Latin1.GetBytes(items[t]);
            // Stop cleanly on a string boundary (previous string already wrote its NUL terminator)
            int packsNeededWithItem = (pIdx + ascii.Length + 1 + 11) / 12;
            if (packsAdded + packsNeededWithItem > maxPacksForBlock)
            {
                int maxChars = (maxPacksForBlock - packsAdded) * 12 - pIdx - 1;
                if (packsAdded == 0 && maxChars > 0)
                {
                    // First non-empty string alone exceeds budget: truncate it so the block still holds a NUL-terminated string
                    ascii = ascii.AsSpan(0, Math.Min(ascii.Length, maxChars)).ToArray();
                }
                else
                {
                    break;
                }
            }

            for (int c = 0; c <= ascii.Length; c++)
            {
                if (pIdx == 0)
                {
                    currentTrack = (byte)t;
                    charPos = (byte)Math.Min(15, c);
                }

                payload[pIdx++] = c < ascii.Length ? ascii[c] : (byte)0;
                if (pIdx == 12)
                {
                    EmitCdTextPack(output, packType, currentTrack, (byte)(output.Count / 18), charPos, payload);
                    packsAdded++;
                    Array.Clear(payload, 0, 12);
                    pIdx = 0;
                }
            }
        }

        if (pIdx > 0 && packsAdded < maxPacksForBlock)
        {
            EmitCdTextPack(output, packType, currentTrack, (byte)(output.Count / 18), charPos, payload);
            packsAdded++;
        }

        return packsAdded;
    }

    private static void EmitCdTextPack(List<byte> output, byte id1, byte id2, byte id3, byte id4, byte[] payload12)
    {
        var pack = new byte[18];
        pack[0] = id1;
        pack[1] = id2;
        pack[2] = id3;
        pack[3] = id4;
        Array.Copy(payload12, 0, pack, 4, 12);
        ushort crc = ComputeCrc16Ccitt(pack, 16);
        pack[16] = (byte)(~(crc >> 8) & 0xFF);
        pack[17] = (byte)(~crc & 0xFF);
        output.AddRange(pack);
    }

    private static ushort ComputeCrc16Ccitt(byte[] data, int length)
    {
        ushort crc = 0;
        for (int i = 0; i < length; i++)
        {
            crc ^= (ushort)(data[i] << 8);
            for (int b = 0; b < 8; b++)
            {
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
            }
        }
        return crc;
    }

    private static void WriteSilenceSectors(SafeFileHandle handle, ref int currentLba, int count, byte[] silenceSector, byte[] buf, CancellationToken ct)
    {
        int maxChunk = buf.Length / AudioSectorSize;
        Array.Clear(buf, 0, buf.Length);
        int rem = count;
        while (rem > 0)
        {
            ct.ThrowIfCancellationRequested();
            int batch = Math.Min(maxChunk, rem);
            WriteAudioSectors10(handle, currentLba, batch, buf, ct);
            currentLba += batch;
            rem -= batch;
        }
    }

    private static void WriteAudioSectors10(SafeFileHandle handle, int lba, int sectorCount, byte[] buffer, CancellationToken ct = default)
    {
        WriteSectors10WithRetry(handle, lba, sectorCount, buffer, sectorCount * AudioSectorSize, "audio", ct);
    }

    private static readonly TimeSpan WriteRetryBudget = TimeSpan.FromSeconds(90);

    private static void WriteSectors10WithRetry(
        SafeFileHandle handle,
        int lba,
        int sectorCount,
        byte[] buffer,
        int transferBytes,
        string label,
        CancellationToken ct)
    {
        uint ulba = unchecked((uint)lba);
        byte[] cdb =
        [
            0x2A, 0x00,
            (byte)(ulba >> 24), (byte)(ulba >> 16), (byte)(ulba >> 8), (byte)(ulba & 0xFF),
            0x00,
            (byte)(sectorCount >> 8), (byte)(sectorCount & 0xFF),
            0x00
        ];

        byte[] tx = buffer.Length == transferBytes
            ? buffer
            : buffer.AsSpan(0, transferBytes).ToArray();

        var sw = Stopwatch.StartNew();
        int attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (SendScsiCommand(handle, cdb, tx, SCSI_IOCTL_DATA_OUT, 60, out byte sk, out byte asc, out byte ascq, out _, out byte scsiStatus, out int win32Error))
                return;

            // Retry while drive is calibrating/busy/buffer-full (02/04/01|04|07|08, BUSY 0x08, TASK SET FULL 0x28)
            if (win32Error == 0 && IsRetryableWriteError(sk, asc, ascq, scsiStatus) && sw.Elapsed < WriteRetryBudget)
            {
                attempt++;
                int delayMs = attempt < 4 ? 250 : 500;
                if (ct.WaitHandle.WaitOne(delayMs))
                    ct.ThrowIfCancellationRequested();
                continue;
            }

            throw new ScsiWriteException(
                $"SCSI WRITE(10) ({label}) failed at LBA {lba} ({FormatScsiFailure(sk, asc, ascq, scsiStatus, win32Error)}).",
                sk, asc, ascq, scsiStatus, win32Error);
        }
    }

    public static bool IsRedBookPcmWav(string filePath, out string? reason) =>
        TryParseRedBookWav(filePath, out _, out _, out reason);

    internal static bool TryParseRedBookWav(
        string wavPath,
        out long dataOffset,
        out long dataLength,
        out string? reason)
    {
        dataOffset = 0;
        dataLength = 0;
        reason = null;

        if (string.IsNullOrWhiteSpace(wavPath) || !File.Exists(wavPath))
        {
            reason = "WAV file does not exist.";
            return false;
        }

        try
        {
            using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: true);

            if (fs.Length < 12)
            {
                reason = $"WAV file is too short ({fs.Length} bytes; minimum 12-byte RIFF/WAVE header).";
                return false;
            }

            string riff = Encoding.ASCII.GetString(br.ReadBytes(4));
            if (riff == "RF64")
            {
                reason = "RF64 WAV format is not supported for Red Book Audio CD burning.";
                return false;
            }
            if (riff != "RIFF")
            {
                reason = $"Invalid WAV header signature '{riff}' (expected 'RIFF').";
                return false;
            }

            br.ReadUInt32(); // file size
            string wave = Encoding.ASCII.GetString(br.ReadBytes(4));
            if (wave != "WAVE")
            {
                reason = $"Invalid WAVE form type '{wave}' (expected 'WAVE').";
                return false;
            }

            bool hasFmt = false;
            bool hasData = false;
            ushort audioFormat = 0;
            ushort channels = 0;
            uint sampleRate = 0;
            ushort bitsPerSample = 0;
            long foundDataOffset = 0;
            long foundDataLength = 0;

            while (fs.Position + 8 <= fs.Length)
            {
                string chunkId = Encoding.ASCII.GetString(br.ReadBytes(4));
                uint chunkSize = br.ReadUInt32();
                long chunkDataStart = fs.Position;
                long remaining = fs.Length - chunkDataStart;

                if (chunkId == "fmt ")
                {
                    if (chunkSize < 16 || remaining < 16)
                    {
                        reason = $"Invalid or truncated WAV 'fmt ' chunk (size={chunkSize}).";
                        return false;
                    }

                    audioFormat = br.ReadUInt16();
                    channels = br.ReadUInt16();
                    sampleRate = br.ReadUInt32();
                    br.ReadUInt32(); // byteRate
                    br.ReadUInt16(); // blockAlign
                    bitsPerSample = br.ReadUInt16();
                    hasFmt = true;
                }
                else if (chunkId == "data")
                {
                    if (!hasData)
                    {
                        foundDataOffset = chunkDataStart;
                        foundDataLength = Math.Min(chunkSize, remaining);
                        hasData = true;
                    }
                }

                long next = chunkDataStart + chunkSize + (chunkSize & 1);
                if (next < chunkDataStart || next > fs.Length)
                    break;
                fs.Seek(next, SeekOrigin.Begin);
            }

            if (!hasFmt)
            {
                reason = "WAV file is missing required 'fmt ' chunk.";
                return false;
            }
            if (audioFormat != 1)
            {
                reason = $"Unsupported WAV audio format {audioFormat} (expected PCM = 1).";
                return false;
            }
            if (channels != 2)
            {
                reason = $"Unsupported WAV channel count {channels} (expected stereo = 2).";
                return false;
            }
            if (sampleRate != 44100)
            {
                reason = $"Unsupported WAV sample rate {sampleRate} Hz (expected 44100 Hz).";
                return false;
            }
            if (bitsPerSample != 16)
            {
                reason = $"Unsupported WAV bit depth {bitsPerSample}-bit (expected 16-bit).";
                return false;
            }
            if (!hasData)
            {
                reason = "WAV file is missing required 'data' chunk.";
                return false;
            }

            dataOffset = foundDataOffset;
            dataLength = foundDataLength;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = $"Unable to read WAV file: {ex.Message}";
            return false;
        }
    }

    public static (long DataOffset, long DataLength) ReadWavPcmBounds(string wavPath)
    {
        if (!TryParseRedBookWav(wavPath, out long dataOffset, out long dataLength, out string? reason))
            throw new InvalidDataException($"Invalid Red Book PCM WAV '{wavPath}': {reason}");

        return (dataOffset, dataLength);
    }

    // =========================================================================
    // Pure-C# MMC-3/5 Audio CD Track-at-Once (TAO) — Supports Multi-Session CD-R!
    // =========================================================================

    public static void BurnAudioTao(
        string driveLetter,
        IReadOnlyList<string> wavPaths,
        bool finalizeDisc,
        bool testBurn,
        int writeSpeedKBps,
        IProgress<BurnProgress>? progress,
        CancellationToken ct)
    {
        ValidateAudioTrackCount(wavPaths.Count, "TAO");
        if (testBurn && wavPaths.Count > 1)
        {
            throw new NotSupportedException(
                "Multi-track test burns are not supported in Track-at-Once (TAO) mode because drives do not advance the Next Writable Address during simulation. Use Disc-at-Once (DAO) for multi-track test burns, or test a single track.");
        }

        var trackBounds = new List<(string Path, long DataOffset, long DataLength, int Sectors)>(wavPaths.Count);
        long totalSectors = 0;
        foreach (var path in wavPaths)
        {
            var (offset, length) = ReadWavPcmBounds(path);
            int sectors = ComputeTrackSectorsChecked(length);
            trackBounds.Add((path, offset, length, sectors));
            checked
            {
                totalSectors += sectors;
            }
        }

        // Account for implicit 150-sector TAO pre-gap per track (Audio Pause Length = 150)
        long totalDiscSectors = checked(totalSectors + (long)wavPaths.Count * StandardPreGapSectors);
        ValidateTotalRedBookSectors(totalDiscSectors, "BurnAudioTao");

        using var handle = OpenDrive(driveLetter, writeAccess: true, requireWrite: true);
        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            throw new IOException($"Could not open drive {driveLetter}: with write access for Audio TAO burning (Win32 error {err} / 0x{err:X}).");
        }

        using var exclusiveScope = AcquireExclusiveDriveAccess(handle, driveLetter);
        SetTrayLock(handle, true);
        try
        {
            // Convert Mode-1 (2048B) KB/s from DriveModel into CD-DA (2352B) KB/s for MMC 0xB6/0xBB;
            // pass (0, 0) when Maximum is requested so SET STREAMING clears prior caps via RDD=1.
            SetReadWriteSpeed(handle, 0, ScaleMode1SpeedToCdDaKBps(writeSpeedKBps));

            // 1. Configure Mode Page 0x05 (Write Parameters) for TAO (WriteType = 0x01)
            ConfigureTaoWriteParameters(handle, finalizeDisc, testBurn);

            const int chunkSectors = 26;
            var writeBuf = new byte[chunkSectors * AudioSectorSize];
            long writtenSectors = 0;
            var sw = Stopwatch.StartNew();

            for (int i = 0; i < trackBounds.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var tb = trackBounds[i];

                // Query Track Number and Next Writable Address (NWA) for the invisible/open track (0xFF)
                var (trackNumber, currentLba) = QueryInvisibleTrackInfo(handle);

                using var fs = new FileStream(tb.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                fs.Seek(tb.DataOffset, SeekOrigin.Begin);

                int remainingTrackSectors = tb.Sectors;
                long remainingPcmBytes = tb.DataLength;

                while (remainingTrackSectors > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int batch = Math.Min(chunkSectors, remainingTrackSectors);
                    int batchBytes = batch * AudioSectorSize;
                    Array.Clear(writeBuf, 0, batchBytes);

                    int toReadFromFile = (int)Math.Min(batchBytes, remainingPcmBytes);
                    int filled = 0;
                    while (filled < toReadFromFile)
                    {
                        int r = fs.Read(writeBuf, filled, toReadFromFile - filled);
                        if (r <= 0) break;
                        filled += r;
                    }
                    remainingPcmBytes -= filled;

                    WriteAudioSectors10(handle, currentLba, batch, writeBuf, ct);
                    currentLba += batch;
                    remainingTrackSectors -= batch;
                    writtenSectors += batch;

                    int pct = (int)Math.Clamp(writtenSectors * 100L / Math.Max(1, totalSectors), 0, 100);
                    TimeSpan eta = writtenSectors > 0 && sw.Elapsed.TotalSeconds > 0.5
                        ? TimeSpan.FromSeconds((totalSectors - writtenSectors) / (writtenSectors / sw.Elapsed.TotalSeconds))
                        : TimeSpan.Zero;

                    progress?.Report(new BurnProgress(
                        BurnPhase.Burning,
                        pct,
                        100,
                        eta,
                        i + 1,
                        trackBounds.Count,
                        $"Burning audio track {i + 1}/{trackBounds.Count} (TAO)... {pct}%"));
                }

                // Flush drive cache and verify completion before closing track
                SynchronizeCacheChecked(handle, $"TAO track {trackNumber}", timeoutSeconds: 120, maxReadyWaitSeconds: 180, ct);

                if (!testBurn)
                {
                    // CLOSE TRACK/SESSION (0x5B), IMMED=1, CloseFunction = 0x01 (Close Track), actual Track Number
                    CloseTrackOrSessionImmed(
                        handle,
                        closeFunction: 0x01,
                        trackNumber: (ushort)trackNumber,
                        onProgress: null,
                        maxWaitSeconds: 180,
                        ct: ct,
                        throwOnFatalSense: true);
                }
            }

            if (!testBurn && finalizeDisc)
            {
                progress?.Report(new BurnProgress(BurnPhase.ClosingSession, 99, 100, Message: "Closing audio session..."));
                // CLOSE TRACK/SESSION (0x5B), IMMED=1, CloseFunction = 0x02 (Close Session)
                CloseTrackOrSessionImmed(
                    handle,
                    closeFunction: 0x02,
                    trackNumber: 0,
                    onProgress: null,
                    maxWaitSeconds: 300,
                    ct: ct,
                    throwOnFatalSense: true);
            }
        }
        finally
        {
            SetTrayLock(handle, false);
        }
    }

    private static void ConfigureTaoWriteParameters(SafeFileHandle handle, bool finalizeDisc, bool testBurn) =>
        ConfigureAudioWriteParameters(handle, isSao: false, finalizeDisc: finalizeDisc, testBurn: testBurn);

    internal static bool TryParseTrackInfoNwa(
        ReadOnlySpan<byte> tiBuf,
        int fallbackTrackNumber,
        bool allowBlankStartLbaFallback,
        out int trackNumber,
        out int nextWritableAddress)
    {
        trackNumber = 0;
        nextWritableAddress = 0;
        if (tiBuf.Length < 34)
            return false;

        int parsedTrack = tiBuf[2] | (tiBuf[32] << 8);
        trackNumber = parsedTrack > 0 ? parsedTrack : fallbackTrackNumber;
        bool isBlankTrack = (tiBuf[6] & 0x40) != 0;
        bool nwaValid = (tiBuf[7] & 0x01) != 0;

        if (nwaValid)
        {
            nextWritableAddress = (int)BinaryPrimitives.ReadUInt32BigEndian(tiBuf.Slice(12, 4));
            return true;
        }

        if (allowBlankStartLbaFallback && isBlankTrack)
        {
            nextWritableAddress = (int)BinaryPrimitives.ReadUInt32BigEndian(tiBuf.Slice(8, 4));
            return true;
        }

        return false;
    }

    private static (int TrackNumber, int NextWritableAddress) QueryInvisibleTrackInfo(SafeFileHandle handle)
    {
        var tiBuf = new byte[36];
        // 1. Try READ TRACK INFORMATION (0x52), Address/Number Type = 1, Track = 0xFF (invisible/open track)
        byte[] tiCdb = [0x52, 0x01, 0x00, 0x00, 0x00, 0xFF, 0x00, 0x00, (byte)tiBuf.Length, 0x00];
        if (SendScsiCommand(handle, tiCdb, tiBuf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _) &&
            TryParseTrackInfoNwa(tiBuf, fallbackTrackNumber: 0, allowBlankStartLbaFallback: true, out int trackNum, out int nwa))
        {
            return (trackNum, nwa);
        }

        // 2. Fallback: query READ DISC INFORMATION (0x51) for lastTrackLastSession and read its Track Information.
        // Never fall back to startLba when NWA is invalid (would point at an already closed/recorded track).
        var discBuf = new byte[34];
        byte[] discCdb = [0x51, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)discBuf.Length, 0x00];
        if (SendScsiCommand(handle, discCdb, discBuf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
        {
            int lastTrack = discBuf[6] | (discBuf[11] << 8);
            if (lastTrack > 0)
            {
                byte[] tiLastCdb = [0x52, 0x01, 0x00, 0x00, (byte)(lastTrack >> 8), (byte)(lastTrack & 0xFF), 0x00, 0x00, (byte)tiBuf.Length, 0x00];
                if (SendScsiCommand(handle, tiLastCdb, tiBuf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _) &&
                    TryParseTrackInfoNwa(tiBuf, fallbackTrackNumber: lastTrack, allowBlankStartLbaFallback: false, out int fbTrackNum, out int fbNwa))
                {
                    return (fbTrackNum, fbNwa);
                }
            }
        }

        throw new IOException("Unable to query a valid Next Writable Address on disc.");
    }

    private static void SynchronizeCacheChecked(
        SafeFileHandle handle,
        string contextLabel,
        uint timeoutSeconds,
        int maxReadyWaitSeconds,
        CancellationToken ct)
    {
        byte[] syncCdb = [0x35, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        if (!SendScsiCommand(handle, syncCdb, null, SCSI_IOCTL_DATA_UNSPECIFIED, timeoutSeconds, out byte sk, out byte asc, out byte ascq, out _, out byte scsiStatus, out int win32Error))
        {
            if (win32Error == 0 && IsRetryableWriteError(sk, asc, ascq, scsiStatus))
            {
                WaitForDriveReadyWithProgress(handle, null, maxWaitSeconds: maxReadyWaitSeconds, ct: ct, throwOnFatalSense: true);
                return;
            }

            throw new IOException($"SYNCHRONIZE CACHE ({contextLabel}) failed ({FormatScsiFailure(sk, asc, ascq, scsiStatus, win32Error)}).");
        }

        WaitForDriveReadyWithProgress(handle, null, maxWaitSeconds: maxReadyWaitSeconds, ct: ct, throwOnFatalSense: true);
    }

    private static void WaitForDriveReady(SafeFileHandle handle, CancellationToken ct) =>
        WaitForDriveReadyWithProgress(handle, null, maxWaitSeconds: 180, ct: ct, throwOnFatalSense: true);

    // =========================================================================
    // DVD-R Incremental Finalization SCSI Helpers (MMC-5)
    // =========================================================================

    public sealed record RawTrackDetails(
        int TrackNumber,
        int SessionNumber,
        bool IsBlank,
        bool IsReservedTrack,
        bool IsDamaged,
        int StartLba,
        int NextWritableAddress,
        bool NextWritableAddressValid,
        int FreeBlocks,
        int TrackSize,
        int LastRecordedAddress,
        bool LastRecordedAddressValid);

    public sealed record RawDiscHeaderInfo(
        ushort CurrentProfile,
        int DiscStatus,
        int LastSessionStatus,
        bool IsErasable,
        int FirstTrack,
        int LastTrackLastSession,
        IReadOnlyList<RawTrackDetails> Tracks);

    public static RawDiscHeaderInfo? QueryRawDiscHeaderInfo(SafeFileHandle handle)
    {
        ushort currentProfile = 0;
        var cfgBuf = new byte[8];
        byte[] cfgCdb = [0x46, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x08, 0x00];
        if (SendScsiCommand(handle, cfgCdb, cfgBuf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
        {
            currentProfile = BinaryPrimitives.ReadUInt16BigEndian(cfgBuf.AsSpan(6, 2));
        }

        var discBuf = new byte[34];
        byte[] discCdb = [0x51, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)discBuf.Length, 0x00];
        if (!SendScsiCommand(handle, discCdb, discBuf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
            return null;

        int discStatus = discBuf[2] & 0x03;
        int lastSessionStatus = (discBuf[2] >> 2) & 0x03;
        bool isErasable = (discBuf[2] & 0x10) != 0;
        int firstTrack = discBuf[3];
        int lastTrack = discBuf[6] | (discBuf[11] << 8);

        var tracks = new List<RawTrackDetails>();
        if (firstTrack > 0 && lastTrack >= firstTrack && lastTrack <= 99)
        {
            for (int t = firstTrack; t <= lastTrack; t++)
            {
                var info = QueryRawTrackDetails(handle, t);
                if (info is not null)
                    tracks.Add(info);
            }
        }

        return new RawDiscHeaderInfo(
            currentProfile,
            discStatus,
            lastSessionStatus,
            isErasable,
            firstTrack,
            lastTrack,
            tracks);
    }

    public static RawTrackDetails? QueryRawTrackDetails(SafeFileHandle handle, int trackNumber)
    {
        var tiBuf = new byte[48];
        byte[] tiCdb = [0x52, 0x01, 0x00, 0x00, (byte)(trackNumber >> 8), (byte)(trackNumber & 0xFF), 0x00, 0x00, (byte)tiBuf.Length, 0x00];
        if (!SendScsiCommand(handle, tiCdb, tiBuf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
            return null;

        int trkNum = tiBuf[2] | (tiBuf[32] << 8);
        int sessNum = tiBuf[3] | (tiBuf[33] << 8);
        bool damage = (tiBuf[5] & 0x20) != 0;
        bool rt = (tiBuf[6] & 0x80) != 0;
        bool blank = (tiBuf[6] & 0x40) != 0;
        bool nwaValid = (tiBuf[7] & 0x01) != 0;
        bool lraValid = (tiBuf[7] & 0x02) != 0;
        int start = (int)BinaryPrimitives.ReadUInt32BigEndian(tiBuf.AsSpan(8, 4));
        int nwa = (int)BinaryPrimitives.ReadUInt32BigEndian(tiBuf.AsSpan(12, 4));
        int free = (int)BinaryPrimitives.ReadUInt32BigEndian(tiBuf.AsSpan(16, 4));
        int size = (int)BinaryPrimitives.ReadUInt32BigEndian(tiBuf.AsSpan(24, 4));
        int lra = (int)BinaryPrimitives.ReadUInt32BigEndian(tiBuf.AsSpan(28, 4));

        return new RawTrackDetails(
            trkNum > 0 ? trkNum : trackNumber,
            sessNum > 0 ? sessNum : 1,
            blank,
            rt,
            damage,
            start,
            nwa,
            nwaValid,
            free,
            size,
            lra,
            lraValid);
    }

    public static byte[]? ReadDataSectors10(SafeFileHandle handle, int startLba, int sectorCount)
    {
        if (sectorCount <= 0) return [];
        var result = new byte[sectorCount * DataSectorSize];
        const int maxBatch = 32;
        var batchBuf = new byte[maxBatch * DataSectorSize];

        int offset = 0;
        while (offset < sectorCount)
        {
            int count = Math.Min(maxBatch, sectorCount - offset);
            int lba = startLba + offset;
            byte[] cdb =
            [
                0x28, 0x00,
                (byte)(lba >> 24), (byte)(lba >> 16), (byte)(lba >> 8), (byte)lba,
                0x00,
                (byte)(count >> 8), (byte)count,
                0x00
            ];

            byte[] target = count == maxBatch ? batchBuf : new byte[count * DataSectorSize];
            if (!SendScsiCommand(handle, cdb, target, SCSI_IOCTL_DATA_IN, 15, out _, out _, out _))
                return null;

            Buffer.BlockCopy(target, 0, result, offset * DataSectorSize, count * DataSectorSize);
            offset += count;
        }

        return result;
    }

    public static void ConfigureDvdIncrementalFinalizeWriteParameters(SafeFileHandle handle)
    {
        var buf = new byte[64];
        byte[] senseCdb = [0x5A, 0x00, 0x05, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)buf.Length, 0x00];
        if (!SendScsiCommand(handle, senseCdb, buf, SCSI_IOCTL_DATA_IN, 15, out byte sk, out byte asc, out byte ascq))
            throw new IOException($"Drive does not support MMC Write Parameters mode page 0x05 (Sense {sk:X2}/{asc:X2}/{ascq:X2}).");

        int blockDescLen = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(6, 2));
        int pageOff = 8 + blockDescLen;
        if (pageOff + 10 > buf.Length || (buf[pageOff] & 0x3F) != 0x05)
            throw new IOException("Invalid Write Parameters mode page returned by optical drive.");

        int pageLen = buf[pageOff + 1] + 2;
        int totalLen = 8 + pageLen;
        var modeSelectBuf = new byte[totalLen];
        Array.Copy(buf, pageOff, modeSelectBuf, 8, pageLen);

        modeSelectBuf[8] &= 0x3F;      // Clear PS bit
        modeSelectBuf[8 + 2] = 0x40;   // BUFE=1, LS_V=0, TestWrite=0, WriteType=0 (Packet/Incremental)
        modeSelectBuf[8 + 3] = 0x04;   // MultiSession=0 (Finalize with Lead-Out), FP=0, Copy=0, TrackMode=4 (Data)
        modeSelectBuf[8 + 4] = 0x08;   // DataBlockType=8 (Mode 1, 2048B)
        modeSelectBuf[8 + 5] = 0x00;   // LinkSize=0 (drive default 16-sector DVD ECC block)
        modeSelectBuf[8 + 8] = 0x00;   // SessionFormat=0

        byte[] selectCdb = [0x55, 0x10, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)(totalLen >> 8), (byte)(totalLen & 0xFF), 0x00];
        if (!SendScsiCommand(handle, selectCdb, modeSelectBuf, SCSI_IOCTL_DATA_OUT, 15, out sk, out asc, out ascq))
            throw new IOException($"Drive rejected DVD-R incremental finalization write parameters (Sense {sk:X2}/{asc:X2}/{ascq:X2}).");
    }

    public static void WriteDataSectors10EccAligned(
        SafeFileHandle handle,
        int startLba,
        byte[] data,
        Action<int, int>? onBatchWritten = null)
    {
        const int eccSectors = 16;
        const int eccBytes = eccSectors * DataSectorSize;
        if (data.Length == 0 || data.Length % eccBytes != 0)
            throw new ArgumentException("DVD-R incremental write buffer must be a non-empty multiple of 16 sectors (32 KiB).", nameof(data));

        int totalSectors = data.Length / DataSectorSize;
        var chunk = new byte[eccBytes];

        for (int offSec = 0; offSec < totalSectors; offSec += eccSectors)
        {
            Buffer.BlockCopy(data, offSec * DataSectorSize, chunk, 0, eccBytes);
            int lba = startLba + offSec;
            byte[] cdb =
            [
                0x2A, 0x00,
                (byte)(lba >> 24), (byte)(lba >> 16), (byte)(lba >> 8), (byte)lba,
                0x00,
                0x00, (byte)eccSectors,
                0x00
            ];

            bool wrote = false;
            byte lastSk = 0, lastAsc = 0, lastAscq = 0;
            for (int attempt = 0; attempt < 40; attempt++)
            {
                if (SendScsiCommand(handle, cdb, chunk, SCSI_IOCTL_DATA_OUT, 60, out lastSk, out lastAsc, out lastAscq))
                {
                    wrote = true;
                    break;
                }

                // 02/04/07 or 02/04/08 = Logical Unit Not Ready, Long Write / Operation in Progress
                if (lastSk == 0x02 && lastAsc == 0x04 && lastAscq is 0x07 or 0x08)
                {
                    Thread.Sleep(400);
                    continue;
                }
                break;
            }

            if (!wrote)
                throw new IOException($"SCSI WRITE(10) failed at LBA {lba} (Sense {lastSk:X2}/{lastAsc:X2}/{lastAscq:X2}).");

            onBatchWritten?.Invoke(offSec + eccSectors, totalSectors);
        }
    }

    public static void SynchronizeCache10(SafeFileHandle handle)
    {
        byte[] syncCdb = [0x35, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        if (!SendScsiCommand(handle, syncCdb, null, SCSI_IOCTL_DATA_UNSPECIFIED, 120, out byte sk, out byte asc, out byte ascq))
        {
            if (sk == 0x02 && asc == 0x04)
                WaitForDriveReadyWithProgress(handle, null, maxWaitSeconds: 180);
            else
                throw new IOException($"SYNCHRONIZE CACHE failed (Sense {sk:X2}/{asc:X2}/{ascq:X2}).");
        }
        WaitForDriveReadyWithProgress(handle, null, maxWaitSeconds: 180);
    }

    public static void CloseTrackOrSessionImmed(
        SafeFileHandle handle,
        byte closeFunction,
        ushort trackNumber,
        Action<double?>? onProgress = null,
        int maxWaitSeconds = 300,
        CancellationToken ct = default,
        bool throwOnFatalSense = false)
    {
        byte[] closeCdb =
        [
            0x5B, 0x01, closeFunction, 0x00,
            (byte)(trackNumber >> 8), (byte)(trackNumber & 0xFF),
            0x00, 0x00, 0x00, 0x00
        ];
        if (!SendScsiCommand(handle, closeCdb, null, SCSI_IOCTL_DATA_UNSPECIFIED, 60, out byte sk, out byte asc, out byte ascq, out _, out byte scsiStatus, out int win32Error))
            throw new IOException($"CLOSE TRACK/SESSION (func=0x{closeFunction:X2}, track={trackNumber}) failed ({FormatScsiFailure(sk, asc, ascq, scsiStatus, win32Error)}).");

        WaitForDriveReadyWithProgress(handle, onProgress, maxWaitSeconds, ct, throwOnFatalSense);
    }

    public static void WaitForDriveReadyWithProgress(
        SafeFileHandle handle,
        Action<double?>? onProgress,
        int maxWaitSeconds = 300,
        CancellationToken ct = default,
        bool throwOnFatalSense = false)
    {
        byte[] turCdb = [0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        var sw = Stopwatch.StartNew();

        while (sw.Elapsed.TotalSeconds < maxWaitSeconds)
        {
            ct.ThrowIfCancellationRequested();
            if (SendScsiCommand(handle, turCdb, null, SCSI_IOCTL_DATA_UNSPECIFIED, 15, out byte sk, out byte asc, out byte ascq, out byte[] sense, out byte scsiStatus, out int win32Error))
                return;

            if (win32Error == 0 && IsInProgressSense(sk, asc, ascq))
            {
                double? pct = null;
                if (sense.Length >= 18 && (sense[0] & 0x7F) is 0x70 or 0x71 && (sense[15] & 0x80) != 0)
                {
                    ushort raw = BinaryPrimitives.ReadUInt16BigEndian(sense.AsSpan(16, 2));
                    pct = raw * 100.0 / 65536.0;
                }
                onProgress?.Invoke(pct);
                if (ct.WaitHandle.WaitOne(1000))
                    ct.ThrowIfCancellationRequested();
                continue;
            }

            if (win32Error == 0 && sk == 0x06) // Unit Attention (media/mode changed)
            {
                if (ct.WaitHandle.WaitOne(300))
                    ct.ThrowIfCancellationRequested();
                continue;
            }

            if (win32Error == 0 && scsiStatus is 0x08 or 0x28) // BUSY / TASK SET FULL
            {
                if (ct.WaitHandle.WaitOne(500))
                    ct.ThrowIfCancellationRequested();
                continue;
            }

            if (throwOnFatalSense)
            {
                throw new IOException(
                    $"Optical drive reported an error while finalizing ({FormatScsiFailure(sk, asc, ascq, scsiStatus, win32Error)}).");
            }

            if (ct.WaitHandle.WaitOne(500))
                ct.ThrowIfCancellationRequested();
        }

        throw new TimeoutException($"Timed out after {maxWaitSeconds}s waiting for optical drive to finish closing/finalizing.");
    }

    // =========================================================================
    // Media Identification (ATIP / ADIP / DVD-R Pre-pit / Blu-ray DI)
    // =========================================================================

    public static DiscMediaIdInfo? QueryDiscMediaId(string driveLetter, OpticalDiscType discType)
    {
        if (string.IsNullOrWhiteSpace(driveLetter) || discType == OpticalDiscType.None)
            return null;

        try
        {
            using var handle = OpenDrive(driveLetter, writeAccess: true);
            if (handle.IsInvalid)
                return null;

            return discType switch
            {
                OpticalDiscType.CdR or OpticalDiscType.CdRw or OpticalDiscType.CdRom =>
                    TryQueryCdAtip(handle),

                OpticalDiscType.DvdPlusR or OpticalDiscType.DvdPlusRw or OpticalDiscType.DvdPlusRDl =>
                    TryQueryDvdPlusAdip(handle) ?? TryQueryDvdMinusPrePit(handle),

                OpticalDiscType.DvdR or OpticalDiscType.DvdRw or OpticalDiscType.DvdRDl or OpticalDiscType.DvdRom =>
                    TryQueryDvdMinusPrePit(handle) ?? TryQueryDvdPlusAdip(handle),

                OpticalDiscType.BdR or OpticalDiscType.BdRDl or OpticalDiscType.BdRe or OpticalDiscType.BdRom =>
                    TryQueryBdDiscInfo(handle),

                OpticalDiscType.HdDvdRom =>
                    null,

                _ => TryQueryDvdPlusAdip(handle)
                    ?? TryQueryDvdMinusPrePit(handle)
                    ?? TryQueryBdDiscInfo(handle)
                    ?? TryQueryCdAtip(handle)
            };
        }
        catch
        {
            return null;
        }
    }

    private static DiscMediaIdInfo? TryQueryCdAtip(SafeFileHandle handle)
    {
        var buf = new byte[64];
        // READ TOC/PMA/ATIP (0x43): MSF=1 (bit 1), Format=0x04 (ATIP)
        byte[] cdb = [0x43, 0x02, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)buf.Length, 0x00];
        if (!SendScsiCommand(handle, cdb, buf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
            return null;

        return DiscMediaIdParser.ParseCdAtip(buf);
    }

    private static DiscMediaIdInfo? TryQueryDvdPlusAdip(SafeFileHandle handle)
    {
        var buf = new byte[260];
        // READ DISC STRUCTURE (0xAD): MediaType=0x00 (DVD), Format=0x11 (Physical format / ADIP)
        byte[] cdb = [0xAD, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x11, (byte)(buf.Length >> 8), (byte)(buf.Length & 0xFF), 0x00, 0x00];
        if (!SendScsiCommand(handle, cdb, buf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
            return null;

        return DiscMediaIdParser.ParseDvdPlusAdip(buf);
    }

    private static DiscMediaIdInfo? TryQueryDvdMinusPrePit(SafeFileHandle handle)
    {
        var buf = new byte[128];
        // READ DISC STRUCTURE (0xAD): MediaType=0x00 (DVD), Format=0x0E (Pre-recorded info in Lead-in)
        byte[] cdb = [0xAD, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x0E, (byte)(buf.Length >> 8), (byte)(buf.Length & 0xFF), 0x00, 0x00];
        if (!SendScsiCommand(handle, cdb, buf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
            return null;

        return DiscMediaIdParser.ParseDvdMinusPrePit(buf);
    }

    private static DiscMediaIdInfo? TryQueryBdDiscInfo(SafeFileHandle handle)
    {
        var buf = new byte[256];
        // READ DISC STRUCTURE (0xAD): MediaType=0x01 (BD), Format=0x00 (Disc Information)
        byte[] cdb = [0xAD, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, (byte)(buf.Length >> 8), (byte)(buf.Length & 0xFF), 0x00, 0x00];
        if (!SendScsiCommand(handle, cdb, buf, SCSI_IOCTL_DATA_IN, 10, out _, out _, out _))
            return null;

        return DiscMediaIdParser.ParseBdDiscInfo(buf);
    }
}
