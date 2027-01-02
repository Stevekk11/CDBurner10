using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Iso;
using CDBurner10.Core.Telemetry;

namespace CDBurner10.Tests;

public sealed class IsoEditorTests
{
    private const int SectorSize = 2048;

    [Fact]
    public void Open_SyntheticIso9660Joliet_ParsesUnicodeNestedFoldersHiddenAndStripsVersion()
    {
        using var tmp = new TempDirectory();
        var fileBytes = Encoding.UTF8.GetBytes("Ahoj světe — Joliet payload!");
        var isoPath = BuildSyntheticJolietIso(tmp.Path, "synthetic_joliet.iso", fileBytes);

        using var handle = IsoImageReader.Open(isoPath);
        Assert.True(handle.VolumeInfo.HasIso9660);
        Assert.True(handle.VolumeInfo.HasJoliet);
        Assert.False(handle.VolumeInfo.IsUdfOnly);
        Assert.Equal("Příliš", handle.VolumeInfo.VolumeLabel);

        var sub = handle.RootFolder.FindFolder("Složka");
        Assert.NotNull(sub);
        var file = sub!.FindFile("poznámka.txt");
        Assert.NotNull(file);
        Assert.True(file!.IsHidden);
        Assert.Equal(fileBytes.Length, file.FileSizeBytes);

        using var s = file.OpenRead();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        Assert.Equal(fileBytes, ms.ToArray());
    }

    [Fact]
    public void Open_CyclicDirectoryLba_DoesNotStackOverflow()
    {
        using var tmp = new TempDirectory();
        var iso = new byte[22 * SectorSize];

        // PVD at sector 16 pointing root dir to sector 18
        WritePvd(iso, 16, "CYCLE_TEST", rootLba: 18, rootLen: SectorSize);
        WriteTerminator(iso, 17);

        // Root dir at sector 18 contains a subdirectory "LOOP" pointing right back to sector 18
        int p = 18 * SectorSize;
        p += WriteDirRecord(iso, p, 18, SectorSize, 0x02, [0x00], isJoliet: false);
        p += WriteDirRecord(iso, p, 18, SectorSize, 0x02, [0x01], isJoliet: false);
        WriteDirRecord(iso, p, 18, SectorSize, 0x02, Encoding.ASCII.GetBytes("LOOP"), isJoliet: false);

        var isoPath = tmp.CreateFile("cyclic.iso", iso);
        using var handle = IsoImageReader.Open(isoPath);

        Assert.NotNull(handle.RootFolder.FindFolder("LOOP"));
    }

    [Fact]
    public async Task Open_MultiEntryElToritoCatalog_ParsesAllEntriesAndExtractsBootImage()
    {
        using var tmp = new TempDirectory();
        var iso = new byte[24 * SectorSize];
        var biosBoot = new byte[2048];
        var uefiBoot = new byte[2048];
        for (int i = 0; i < biosBoot.Length; i++) biosBoot[i] = (byte)((i * 7 + 3) & 0xFF);
        for (int i = 0; i < uefiBoot.Length; i++) uefiBoot[i] = (byte)((i * 11 + 5) & 0xFF);

        // Sector 16: PVD, Sector 17: Boot Record, Sector 18: Terminator
        WritePvd(iso, 16, "DUALBOOT", rootLba: 19, rootLen: SectorSize);
        WriteElToritoBootRecord(iso, 17, catalogLba: 20);
        WriteTerminator(iso, 18);

        // Sector 19: Empty root dir
        int rp = 19 * SectorSize;
        rp += WriteDirRecord(iso, rp, 19, SectorSize, 0x02, [0x00], isJoliet: false);
        WriteDirRecord(iso, rp, 19, SectorSize, 0x02, [0x01], isJoliet: false);

        // Sector 20: Boot Catalog (Validation + BIOS default + Section Header 0x91 UEFI + UEFI entry)
        int cp = 20 * SectorSize;
        iso[cp + 0] = 0x01; // Validation Entry
        iso[cp + 1] = 0x00; // 80x86 BIOS
        iso[cp + 30] = 0x55;
        iso[cp + 31] = 0xAA;

        cp += 32; // Initial / Default Entry (BIOS, No Emulation, 4 virtual 512B sectors = 2048B)
        iso[cp + 0] = 0x88; // Bootable
        iso[cp + 1] = 0x00; // No Emulation
        BinaryPrimitives.WriteUInt16LittleEndian(iso.AsSpan(cp + 2, 2), 0x07C0);
        BinaryPrimitives.WriteUInt16LittleEndian(iso.AsSpan(cp + 6, 2), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(iso.AsSpan(cp + 8, 4), 21);

        cp += 32; // Final Section Header (UEFI platform 0xEF, 1 entry)
        iso[cp + 0] = 0x91;
        iso[cp + 1] = 0xEF;
        BinaryPrimitives.WriteUInt16LittleEndian(iso.AsSpan(cp + 2, 2), 1);

        cp += 32; // UEFI Entry
        iso[cp + 0] = 0x88;
        iso[cp + 1] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(iso.AsSpan(cp + 6, 2), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(iso.AsSpan(cp + 8, 4), 22);

        biosBoot.CopyTo(iso, 21 * SectorSize);
        uefiBoot.CopyTo(iso, 22 * SectorSize);

        var isoPath = tmp.CreateFile("dualboot.iso", iso);
        using var handle = IsoImageReader.Open(isoPath);

        Assert.True(handle.VolumeInfo.HasElTorito);
        Assert.NotNull(handle.VolumeInfo.BootCatalog);
        Assert.True(handle.VolumeInfo.BootCatalog!.HasMultipleBootEntries);
        Assert.Equal(2, handle.VolumeInfo.BootCatalog.Entries.Count);
        Assert.Equal(0xEF, handle.VolumeInfo.BootCatalog.Entries[1].PlatformId);

        var extractedBios = Path.Combine(tmp.Path, "bios.img");
        var extractedUefi = Path.Combine(tmp.Path, "uefi.img");
        await IsoImageReader.ExtractBootImageAsync(handle, handle.VolumeInfo.BootCatalog.Entries[0], extractedBios);
        await IsoImageReader.ExtractBootImageAsync(handle, handle.VolumeInfo.BootCatalog.Entries[1], extractedUefi);

        Assert.Equal(biosBoot, await File.ReadAllBytesAsync(extractedBios));
        Assert.Equal(uefiBoot, await File.ReadAllBytesAsync(extractedUefi));
    }

    [Fact]
    public void SharedExtentAndManagedIStream_ReadSeekStat_MultiExtentAccurate()
    {
        var raw = Encoding.ASCII.GetBytes("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ");
        using var backing = new MemoryStream(raw);
        var sync = new object();

        // Concatenate "2345" (4B) + "XYZ" (3B) => "2345XYZ" (7B)
        using var slice = new SharedExtentReadStream(
            backing,
            sync,
            [new IsoFileExtent(2, 4), new IsoFileExtent(33, 3)]);
        using var iStream = new ManagedReadOnlyIStream(slice, "concat.bin");

        iStream.Stat(out var stat, 0);
        Assert.Equal(7, stat.cbSize);
        Assert.Equal("concat.bin", stat.pwcsName);

        var buf = new byte[10];
        var readPtr = Marshal.AllocHGlobal(sizeof(int));
        var posPtr = Marshal.AllocHGlobal(sizeof(long));
        try
        {
            iStream.Read(buf, buf.Length, readPtr);
            Assert.Equal(7, Marshal.ReadInt32(readPtr));
            Assert.Equal("2345XYZ", Encoding.ASCII.GetString(buf, 0, 7));

            iStream.Seek(-3, 2, posPtr); // End - 3 => pos 4
            Assert.Equal(4, Marshal.ReadInt64(posPtr));
            iStream.Read(buf, 3, readPtr);
            Assert.Equal(3, Marshal.ReadInt32(readPtr));
            Assert.Equal("XYZ", Encoding.ASCII.GetString(buf, 0, 3));
        }
        finally
        {
            Marshal.FreeHGlobal(readPtr);
            Marshal.FreeHGlobal(posPtr);
        }
    }

    [Fact]
    public void SessionValidation_RejectsInvalidNamesAndDuplicates()
    {
        using var session = new IsoEditorSession();
        var folder = session.CreateFolder(session.RootFolder, "Docs");
        Assert.True(session.IsDirty);
        Assert.Throws<ArgumentException>(() => session.CreateFolder(session.RootFolder, "bad/name"));
        Assert.Throws<ArgumentException>(() => session.CreateFolder(session.RootFolder, ".."));
        Assert.Throws<InvalidOperationException>(() => session.CreateFolder(session.RootFolder, "docs"));
        Assert.Throws<InvalidOperationException>(() => session.RenameItem(session.RootFolder, "nope"));
        Assert.Throws<ArgumentException>(() => session.RenameItem(folder, "a;1"));
    }

    [Fact]
    public void RenameVolumeLabel_ValidatesTrimsAndTracksDirtyState()
    {
        using var session = new IsoEditorSession();
        Assert.False(session.IsDirty);
        Assert.Equal("NewISO", session.Burner.VolumeName);

        // No-op when unchanged (does not mark dirty)
        Assert.False(session.RenameVolumeLabel("  NewISO  "));
        Assert.False(session.IsDirty);

        // Rejects empty and invalid characters
        Assert.Throws<ArgumentException>(() => session.RenameVolumeLabel(""));
        Assert.Throws<ArgumentException>(() => session.RenameVolumeLabel("   "));
        Assert.Throws<ArgumentException>(() => session.RenameVolumeLabel("BAD/LABEL"));
        Assert.Throws<ArgumentException>(() => session.RenameVolumeLabel("BAD:LABEL"));
        Assert.Throws<ArgumentException>(() => session.RenameVolumeLabel("BAD;1"));
        Assert.False(session.IsDirty);

        // Valid rename updates Burner.VolumeName and RootFolder.Name and marks dirty
        Assert.True(session.RenameVolumeLabel("  MY_ARCHIVE_2027  "));
        Assert.True(session.IsDirty);
        Assert.Equal("MY_ARCHIVE_2027", session.Burner.VolumeName);
        Assert.Equal("MY_ARCHIVE_2027", session.RootFolder.Name);
    }

    [Fact]
    public async Task SaveAsync_WhenInPlaceMoveFailsDueToLock_ResumesHandleWithoutObjectDisposedException()
    {
        using var tmp = new TempDirectory();
        var fileA = tmp.CreateFile("hello.txt", Encoding.UTF8.GetBytes("Hello locked ISO!"));
        var origIso = Path.Combine(tmp.Path, "locked.iso");
        var fallbackIso = Path.Combine(tmp.Path, "fallback.iso");

        var burner = new GenericDataBurner { VolumeName = "ORIG_LABEL" };
        burner.SetFileSystemType(DataFileSystem.IsoJoliet);
        burner.AddFile(fileA);
        await burner.SaveIsoAsync(origIso);

        using var session = new IsoEditorSession();
        await session.OpenAsync(origIso);
        Assert.True(session.RenameVolumeLabel("RENAMED_LABEL"));

        // Hold an external handle on origIso that blocks File.Move(..., overwrite: true)
        using (new FileStream(origIso, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => session.SaveAsync(origIso));
            Assert.True(ex is IOException or UnauthorizedAccessException, $"Unexpected exception type: {ex.GetType().FullName}");
        }

        Assert.False(File.Exists(origIso + ".cdb10.tmp"));

        // Handle must still be alive: extracting and saving to a new path must NOT throw ObjectDisposedException
        var existing = session.RootFolder.FindFile("hello.txt");
        Assert.NotNull(existing);
        var extractedPath = Path.Combine(tmp.Path, "out.txt");
        await session.ExtractFileAsync(existing!, extractedPath);
        Assert.Equal("Hello locked ISO!", await File.ReadAllTextAsync(extractedPath));

        await session.SaveAsync(fallbackIso);
        Assert.False(session.IsDirty);

        using var verify = IsoImageReader.Open(fallbackIso);
        Assert.Equal("RENAMED_LABEL", verify.VolumeInfo.VolumeLabel);
        Assert.NotNull(verify.RootFolder.FindFile("hello.txt"));
    }

    [Fact]
    public async Task RoundTrip_Imapi2Iso9660_EditSaveAsAndInPlaceSave_PreservesExactBytes()
    {
        using var tmp = new TempDirectory();
        var fileA = tmp.CreateFile("alpha.txt", Encoding.UTF8.GetBytes("Alpha content 123"));
        var fileB = tmp.CreateFile("beta.txt", Encoding.UTF8.GetBytes("Beta content 456"));
        var fileC = tmp.CreateFile("gamma.txt", Encoding.UTF8.GetBytes("Gamma added later!"));
        var origIso = Path.Combine(tmp.Path, "orig.iso");
        var savedAsIso = Path.Combine(tmp.Path, "saved_as.iso");

        // Build original ISO using existing GenericDataBurner / IMAPI2FS
        var burner = new GenericDataBurner { VolumeName = "ROUNDTRIP" };
        burner.SetFileSystemType(DataFileSystem.IsoJoliet);
        burner.AddFile(fileA);
        burner.AddFile(fileB, "\\sub");
        await burner.SaveIsoAsync(origIso);

        // Open, edit (rename alpha, remove beta, create folder, add gamma), Save As
        using (var session = new IsoEditorSession())
        {
            await session.OpenAsync(origIso);
            Assert.False(session.IsDirty);
            Assert.Equal(2, session.Burner.FileCount);

            var alpha = session.RootFolder.FindFile("alpha.txt");
            Assert.NotNull(alpha);
            session.RenameItem(alpha!, "alpha_renamed.txt");

            var beta = session.FindItemByVirtualPath("\\sub\\beta.txt");
            Assert.NotNull(beta);
            session.RemoveItems([beta!]);

            var extra = session.CreateFolder(session.RootFolder, "extra");
            session.AddFile(fileC, extra);

            await session.SaveAsync(savedAsIso);
            Assert.False(session.IsDirty);
            Assert.Equal(Path.GetFullPath(savedAsIso), session.SourceIsoPath);
        }

        // Re-open Save As result, verify, add label change, and save IN-PLACE
        using (var session = new IsoEditorSession())
        {
            await session.OpenAsync(savedAsIso);
            Assert.NotNull(session.RootFolder.FindFile("alpha_renamed.txt"));
            Assert.Null(session.FindItemByVirtualPath("\\sub\\beta.txt"));
            var gamma = session.FindItemByVirtualPath("\\extra\\gamma.txt") as VirtualFile;
            Assert.NotNull(gamma);

            var extracted = Path.Combine(tmp.Path, "gamma_out.txt");
            await session.ExtractFileAsync(gamma!, extracted);
            Assert.Equal("Gamma added later!", await File.ReadAllTextAsync(extracted));

            session.Burner.VolumeName = "INPLACE_OK";
            session.MarkDirty();
            await session.SaveAsync(savedAsIso);
            Assert.False(File.Exists(savedAsIso + ".cdb10.tmp"));
        }

        // Final verification after in-place swap
        using (var verify = IsoImageReader.Open(savedAsIso))
        {
            Assert.Equal("INPLACE_OK", verify.VolumeInfo.VolumeLabel);
            Assert.NotNull(verify.RootFolder.FindFile("alpha_renamed.txt"));
            Assert.NotNull(verify.RootFolder.FindFolder("extra")?.FindFile("gamma.txt"));
        }
    }

    [Fact]
    public async Task RoundTrip_UdfOnlyIso_OpensEditsAndSavesInPlaceViaDiscUtilsUdf()
    {
        using var tmp = new TempDirectory();
        var hello = tmp.CreateFile("udf_hello.txt", Encoding.UTF8.GetBytes("UDF payload přes DiscUtils!"));
        var added = tmp.CreateFile("udf_added.txt", Encoding.UTF8.GetBytes("Added into UDF ISO"));
        var isoPath = Path.Combine(tmp.Path, "udf_only.iso");

        // Build pure UDF 1.02 ISO using IMAPI2FS
        var burner = new GenericDataBurner { VolumeName = "UDFTEST" };
        burner.SetFileSystemType(DataFileSystem.Udf);
        burner.UdfVersion = UdfVersion.V1_02;
        burner.AddFile(hello);
        await burner.SaveIsoAsync(isoPath);

        using (var session = new IsoEditorSession())
        {
            await session.OpenAsync(isoPath);
            Assert.True(session.VolumeInfo!.HasUdf);
            Assert.True(session.IsUdfOnly);
            var existing = session.RootFolder.FindFile("udf_hello.txt");
            Assert.NotNull(existing);

            var extracted = Path.Combine(tmp.Path, "udf_extracted.txt");
            await session.ExtractFileAsync(existing!, extracted);
            Assert.Equal("UDF payload přes DiscUtils!", await File.ReadAllTextAsync(extracted));

            session.AddFile(added);
            await session.SaveAsync(isoPath);
        }

        using (var verify = IsoImageReader.Open(isoPath))
        {
            Assert.True(verify.VolumeInfo.HasUdf);
            Assert.NotNull(verify.RootFolder.FindFile("udf_hello.txt"));
            Assert.NotNull(verify.RootFolder.FindFile("udf_added.txt"));
        }
    }

    [Fact]
    public void TelemetryMappers_MapsEditIsoToSnakeCase()
    {
        Assert.Equal("edit_iso", TelemetryMappers.ToSnakeCase(TelemetryOperation.EditIso));
    }

    private static string BuildSyntheticJolietIso(string dir, string fileName, byte[] fileBytes)
    {
        var iso = new byte[22 * SectorSize];

        // Sector 16: PVD, Sector 17: Joliet SVD, Sector 18: Terminator
        WritePvd(iso, 16, "PRILIS", rootLba: 19, rootLen: SectorSize);
        WriteJolietSvd(iso, 17, "Příliš", rootLba: 20, rootLen: SectorSize);
        WriteTerminator(iso, 18);

        // Sector 19: minimal ISO9660 root dir
        int p19 = 19 * SectorSize;
        p19 += WriteDirRecord(iso, p19, 19, SectorSize, 0x02, [0x00], isJoliet: false);
        WriteDirRecord(iso, p19, 19, SectorSize, 0x02, [0x01], isJoliet: false);

        // Sector 20: Joliet root dir containing folder "Složka" -> sector 21
        int p20 = 20 * SectorSize;
        p20 += WriteDirRecord(iso, p20, 20, SectorSize, 0x02, [0x00], isJoliet: true);
        p20 += WriteDirRecord(iso, p20, 20, SectorSize, 0x02, [0x01], isJoliet: true);
        WriteDirRecord(iso, p20, 21, SectorSize, 0x02, Encoding.BigEndianUnicode.GetBytes("Složka"), isJoliet: true);

        // Wait — file goes in sector 21, dir goes in sector 22, so resize cleanly:
        var full = new byte[23 * SectorSize];
        iso.CopyTo(full, 0);

        // Rewrite Joliet folder record to point to sector 21 (subdir) and put file at sector 22
        int p21 = 21 * SectorSize;
        p21 += WriteDirRecord(full, p21, 21, SectorSize, 0x02, [0x00], isJoliet: true);
        p21 += WriteDirRecord(full, p21, 20, SectorSize, 0x02, [0x01], isJoliet: true);
        // Hidden flag 0x01 + version suffix ";1"
        WriteDirRecord(full, p21, 22, (uint)fileBytes.Length, 0x01, Encoding.BigEndianUnicode.GetBytes("poznámka.txt;1"), isJoliet: true);

        fileBytes.CopyTo(full, 22 * SectorSize);
        return Path.Combine(dir, fileName) is var p ? WriteBytes(p, full) : p;
    }

    private static string WriteBytes(string path, byte[] bytes)
    {
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void WritePvd(byte[] iso, int sector, string label, uint rootLba, uint rootLen)
    {
        int off = sector * SectorSize;
        iso[off + 0] = 1;
        Encoding.ASCII.GetBytes("CD001").CopyTo(iso, off + 1);
        iso[off + 6] = 1;
        WritePaddedAscii(iso, off + 40, 32, label);
        BinaryPrimitives.WriteUInt32LittleEndian(iso.AsSpan(off + 80, 4), (uint)(iso.Length / SectorSize));
        BinaryPrimitives.WriteUInt16LittleEndian(iso.AsSpan(off + 128, 2), SectorSize);
        WriteDirRecord(iso, off + 156, rootLba, rootLen, 0x02, [0x00], isJoliet: false);
    }

    private static void WriteJolietSvd(byte[] iso, int sector, string label, uint rootLba, uint rootLen)
    {
        int off = sector * SectorSize;
        iso[off + 0] = 2;
        Encoding.ASCII.GetBytes("CD001").CopyTo(iso, off + 1);
        iso[off + 6] = 1;
        WritePaddedUcs2Be(iso, off + 40, 32, label);
        iso[off + 88] = 0x25;
        iso[off + 89] = 0x2F;
        iso[off + 90] = 0x45; // Joliet Level 3
        BinaryPrimitives.WriteUInt32LittleEndian(iso.AsSpan(off + 80, 4), (uint)(iso.Length / SectorSize));
        BinaryPrimitives.WriteUInt16LittleEndian(iso.AsSpan(off + 128, 2), SectorSize);
        WriteDirRecord(iso, off + 156, rootLba, rootLen, 0x02, [0x00], isJoliet: true);
    }

    private static void WriteElToritoBootRecord(byte[] iso, int sector, uint catalogLba)
    {
        int off = sector * SectorSize;
        iso[off + 0] = 0;
        Encoding.ASCII.GetBytes("CD001").CopyTo(iso, off + 1);
        iso[off + 6] = 1;
        Encoding.ASCII.GetBytes("EL TORITO SPECIFICATION").CopyTo(iso, off + 7);
        BinaryPrimitives.WriteUInt32LittleEndian(iso.AsSpan(off + 71, 4), catalogLba);
    }

    private static void WriteTerminator(byte[] iso, int sector)
    {
        int off = sector * SectorSize;
        iso[off + 0] = 0xFF;
        Encoding.ASCII.GetBytes("CD001").CopyTo(iso, off + 1);
        iso[off + 6] = 1;
    }

    private static int WriteDirRecord(byte[] iso, int off, uint lba, uint len, byte flags, byte[] nameBytes, bool isJoliet)
    {
        int recLen = 33 + nameBytes.Length + ((nameBytes.Length & 1) == 0 ? 1 : 0);
        iso[off + 0] = (byte)recLen;
        BinaryPrimitives.WriteUInt32LittleEndian(iso.AsSpan(off + 2, 4), lba);
        BinaryPrimitives.WriteUInt32BigEndian(iso.AsSpan(off + 6, 4), lba);
        BinaryPrimitives.WriteUInt32LittleEndian(iso.AsSpan(off + 10, 4), len);
        BinaryPrimitives.WriteUInt32BigEndian(iso.AsSpan(off + 14, 4), len);
        iso[off + 18] = 126; // 2026
        iso[off + 19] = 12;
        iso[off + 20] = 27;
        iso[off + 25] = flags;
        iso[off + 32] = (byte)nameBytes.Length;
        nameBytes.CopyTo(iso, off + 33);
        return recLen;
    }

    private static void WritePaddedAscii(byte[] iso, int off, int len, string text)
    {
        for (int i = 0; i < len; i++) iso[off + i] = (byte)' ';
        var bytes = Encoding.ASCII.GetBytes(text);
        bytes.AsSpan(0, Math.Min(bytes.Length, len)).CopyTo(iso.AsSpan(off, len));
    }

    private static void WritePaddedUcs2Be(byte[] iso, int off, int len, string text)
    {
        var bytes = Encoding.BigEndianUnicode.GetBytes(text);
        bytes.AsSpan(0, Math.Min(bytes.Length, len)).CopyTo(iso.AsSpan(off, len));
    }
}
